using System.Diagnostics;
using System.Runtime.Versioning;
using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Notifications;

/// <summary>Defines the settings the Notifications module owns.</summary>
internal static class NotificationSettings
{
	/// <summary>Defines whether a soft chime plays when a panel starts waiting for the user out of sight, or a notification arrives.</summary>
	internal static readonly Setting<bool> Sound = new(
		"notifications.sound",
		"Chime",
		"Play a soft sound when a chat finishes or asks you something.",
		defaultValue: true,
		category: "Alerts" );

	/// <summary>Defines whether a Windows or macOS notification appears when a panel starts waiting while Lokn is in the background.</summary>
	internal static readonly Setting<bool> Desktop = new(
		"notifications.desktop",
		OperatingSystem.IsMacOS() ? "macOS notifications" : "Windows notifications",
		OperatingSystem.IsMacOS() ? "Show a macOS notification when Loom is in the background." : "Show a Windows notification when Lokn is in the background.",
		defaultValue: true,
		category: "Alerts" )
	{
		// macOS can turn Loom's notifications off itself, or give a build outside Loom.app none; the row says so.
		Note = OperatingSystem.IsMacOS() ? app => app.GetModule<NotificationsModule>().BuildDesktopNote() : null,
	};
}

/// <summary>Records panels that wait for the user in the feed, chimes, and shows Windows or macOS notifications while Lokn is in the background.</summary>
/// <remarks>
/// A request the user cannot see goes into the feed, a soft chime plays, and while Lokn is in the background a silent Windows or macOS notification
/// appears; the shell opens the clicked notification. Acknowledging the request marks its feed entries read and removes its notification. Notifications
/// posted straight to the feed, such as GitHub updates, chime once per burst. macOS asks the user to allow Loom's notifications the first time Loom has
/// one to show, or when the user turns them on in Settings.
/// </remarks>
internal sealed class NotificationAlerts
{
	/// <summary>Defines how long after a chime further feed posts stay silent, so a burst of updates chimes once.</summary>
	private static readonly TimeSpan ChimeQuiet = TimeSpan.FromSeconds( 2 );

	/// <summary>Stores the module context, whose dispatcher reports failures from worker threads.</summary>
	private readonly ModuleContext _context;

	/// <summary>Stores the application whose panels are watched.</summary>
	private readonly LoknApplication _app;

	/// <summary>Tracks panels whose Windows or macOS notification may still be in the notification center.</summary>
	private readonly HashSet<Guid> _notified = [];

	/// <summary>Tracks whether macOS desktop notifications were configured by the shell.</summary>
	private readonly bool _hasMacNotifications;

	/// <summary>Tracks whether macOS last denied notification permission.</summary>
	private readonly State<bool> _permissionDenied = new( false );

	/// <summary>Reports whether macOS is asking the user to allow Loom's notifications, so the question is asked once at a time.</summary>
	private bool _isAsking;

	/// <summary>Stores the Desktop setting as last read, so turning it on can be told apart from other setting changes.</summary>
	private bool _isDesktop;

	/// <summary>Chains native notification work on worker threads so it runs in order and off the UI thread.</summary>
	private Task _work = Task.CompletedTask;

	/// <summary>Reports whether a failure was already shown, so a broken setup is reported once.</summary>
	private bool _hasReportedFailure;

	/// <summary>Stores when the last chime for a feed post played.</summary>
	private DateTimeOffset _lastChime;

	/// <summary>Starts watching panel requests and the feed, and registers for Windows notifications or reads macOS's permission when they are on.</summary>
	internal NotificationAlerts( ModuleContext context )
	{
		_context = context;
		_app = context.App;
		var app = _app;
		app.Panels.AttentionRequested += UpdateRequested;
		app.Panels.AttentionCleared += UpdateCleared;
		app.Notifications.Posted += UpdatePosted;
		// Windows may ignore notifications for a shortcut it has only just indexed, so register well before the first one. A bare instance registers
		// nothing and shows no Windows notification, since the shortcut and protocol belong to the user's own Loom.
		if ( OperatingSystem.IsWindows() && app.ApplicationId.Length > 0 && NotificationIdentity.CanInstall && app.Settings.Get( NotificationSettings.Desktop ) )
			UpdateRegistration();
		if ( OperatingSystem.IsMacOS() && app.HasDesktopNotifications && Application.CanShowNotifications )
		{
			_hasMacNotifications = true;
			_isDesktop = app.Settings.Get( NotificationSettings.Desktop );
			app.Settings.Changed += UpdateSettings;
		}
	}

	/// <summary>Stops watching.</summary>
	internal void Stop()
	{
		_app.Panels.AttentionRequested -= UpdateRequested;
		_app.Panels.AttentionCleared -= UpdateCleared;
		_app.Notifications.Posted -= UpdatePosted;
		if ( !_hasMacNotifications )
			return;

		_app.Settings.Changed -= UpdateSettings;
	}

	/// <summary>Builds the Settings row's note about macOS notifications: why macOS shows none, with the way to change that; null when they work.</summary>
	internal Blob? BuildDesktopNote()
	{
		var theme = Theme.Current;
		if ( !OperatingSystem.IsMacOS() || !_app.Settings.Get( NotificationSettings.Desktop ) )
			return null;
		if ( _hasMacNotifications && !_permissionDenied.Value )
			return null;

		var text = new Text
		{
			Content = _hasMacNotifications
				? "macOS has notifications for Loom turned off."
				: "macOS shows notifications only for Loom.app, not for a bare instance or a build run from its folder.",
			Color = theme.Accent,
			FontSize = theme.FontSize - 1,
		};
		if ( !_hasMacNotifications )
			return text;

		var button = theme.BuildButton( "Open System Settings", () => OpenSystemSettings( _app.ApplicationId ) );
		button.AccessibilityName = "Open Loom's notification settings in System Settings";
		return new Row { AlignItems = AlignItems.Center, FlexWrap = FlexWrap.Wrap, Gap = theme.Spacing, Children = [text, button] };
	}

	/// <summary>Records, chimes and, in the background, notifies for a panel that started waiting out of the user's sight.</summary>
	/// <remarks>While Lokn has focus, a panel the current workspace shows is in sight already: its outline marks the request, so nothing is posted.</remarks>
	private void UpdateRequested( PanelInfo panel, PanelAttention attention )
	{
		var isFocused = _app.Window?.IsFocused ?? false;
		if ( isFocused && _app.Panels.IsShown( panel.Id ) )
			return;

		_app.Notifications.Post( new( attention.Title, attention.Message )
		{
			PanelId = panel.Id,
			Source = panel.TypeId,
			Tone = attention.Tone,
			Project = attention.Project,
			Details = attention.Details,
		} );
		if ( _app.Settings.Get( NotificationSettings.Sound ) )
			AttentionChime.Play();
		if ( !isFocused && _app.ApplicationId.Length > 0 && OperatingSystem.IsWindows() && _app.Settings.Get( NotificationSettings.Desktop ) && NotificationIdentity.CanInstall )
			UpdateNotification( panel.Id, attention );
		else if ( !isFocused && _hasMacNotifications && OperatingSystem.IsMacOS() && _app.Settings.Get( NotificationSettings.Desktop ) )
			UpdateMacNotification( panel.Id, attention );
	}

	/// <summary>Chimes for a notification posted straight to the feed; panel requests already chimed when they were recorded.</summary>
	private void UpdatePosted( LoknNotification notification )
	{
		var now = DateTimeOffset.Now;
		if ( notification.PanelId is not null || now - _lastChime < ChimeQuiet || !_app.Settings.Get( NotificationSettings.Sound ) )
			return;

		_lastChime = now;
		AttentionChime.Play();
	}

	/// <summary>Shows a silent notification for a waiting panel; the chime is the only sound.</summary>
	[SupportedOSPlatform( "windows" )]
	private void UpdateNotification( Guid panelId, PanelAttention attention )
	{
		var tag = panelId.ToString( "N" );
		var content = WindowsToast.BuildContent( NotificationIdentity.Scheme, tag, attention.Title, attention.Message, tag );
		_notified.Add( panelId );
		UpdateRegistration();
		var identifier = _app.ApplicationId;
		Enqueue( () => WindowsToast.Show( identifier, tag, content ), isReported: true );
	}

	/// <summary>Shows a silent macOS notification for a waiting panel.</summary>
	[SupportedOSPlatform( "macos" )]
	private void UpdateMacNotification( Guid panelId, PanelAttention attention )
	{
		var tag = panelId.ToString( "N" );
		var message = new Notification { Id = tag, Title = attention.Title, Body = attention.Message, Payload = tag, Silent = true };
		_notified.Add( panelId );
		Observe( Application.ShowNotificationAsync( message ), accepted =>
		{
			if ( !accepted )
			{
				UpdateAsking( () =>
				{
					if ( _notified.Contains( panelId ) && _app.Window?.IsFocused != true )
						UpdateMacNotification( panelId, attention );
				} );
			}
			else if ( !_notified.Contains( panelId ) )
				_ = Application.RemoveNotificationAsync( tag );
		} );
	}

	/// <summary>Asks the user to allow Loom's notifications, unless macOS is asking already, and runs an action once they are allowed.</summary>
	[SupportedOSPlatform( "macos" )]
	private void UpdateAsking( Action? allowed )
	{
		if ( _isAsking )
			return;

		_isAsking = true;
		Observe( Application.RequestNotificationPermissionAsync(), granted =>
		{
			_isAsking = false;
			_permissionDenied.Value = !granted;
			if ( granted )
				allowed?.Invoke();
		} );
	}

	/// <summary>Asks to allow macOS notifications when the user turns them on in Settings.</summary>
	private void UpdateSettings()
	{
		var isDesktop = _app.Settings.Get( NotificationSettings.Desktop );
		var isTurnedOn = isDesktop && !_isDesktop;
		_isDesktop = isDesktop;
		if ( isTurnedOn && _hasMacNotifications && OperatingSystem.IsMacOS() )
			UpdateAsking( null );
	}

	/// <summary>Runs a handler on the UI thread with the result of a macOS notification call.</summary>
	private void Observe( Task<bool> task, Action<bool> handle ) => task.ContinueWith( done => _context.Post( () =>
	{
		if ( done.Exception is { } error )
			ReportFailure( error.GetBaseException() );
		else
			handle( done.Result );
	} ), TaskScheduler.Default );

	/// <summary>Opens Loom's page of System Settings › Notifications.</summary>
	private static void OpenSystemSettings( string identifier ) =>
		Process.Start( new ProcessStartInfo( $"x-apple.systempreferences:com.apple.Notifications-Settings.extension?id={Uri.EscapeDataString( identifier )}" )
		{
			UseShellExecute = true,
		} )?.Dispose();

	/// <summary>Marks the feed entries of a panel the user acknowledged read, and removes its Windows or macOS notification.</summary>
	private void UpdateCleared( Guid panelId )
	{
		_app.Notifications.MarkPanelRead( panelId );
		if ( !_notified.Remove( panelId ) )
			return;

		if ( OperatingSystem.IsWindows() )
			UpdateRemoval( panelId.ToString( "N" ) );
		else if ( _hasMacNotifications && OperatingSystem.IsMacOS() )
			Observe( Application.RemoveNotificationAsync( panelId.ToString( "N" ) ), _ => { } );
	}

	/// <summary>Removes a notification from the notification center.</summary>
	[SupportedOSPlatform( "windows" )]
	private void UpdateRemoval( string tag )
	{
		var identifier = _app.ApplicationId;
		// A notification the user already clicked or dismissed is gone, which Windows may report as a failure.
		Enqueue( () => WindowsToast.Remove( identifier, tag ), isReported: false );
	}

	/// <summary>Registers the shortcut and protocol Windows requires, which is a no-op once they match this executable.</summary>
	[SupportedOSPlatform( "windows" )]
	private void UpdateRegistration()
	{
		var identifier = _app.ApplicationId;
		Enqueue( () => NotificationIdentity.Install( identifier ), isReported: true );
	}

	/// <summary>Runs native notification work after the work queued before it.</summary>
	private void Enqueue( Action action, bool isReported )
	{
		_work = _work.ContinueWith( _ =>
		{
			try
			{
				action();
			}
			catch ( Exception error ) when ( isReported )
			{
				_context.Post( () => ReportFailure( error ) );
			}
			catch
			{
				// Unreported work is best-effort cleanup.
			}
		}, TaskScheduler.Default );
	}

	/// <summary>Shows the first notification failure in the shell notice.</summary>
	private void ReportFailure( Exception error )
	{
		if ( _hasReportedFailure )
			return;

		_hasReportedFailure = true;
		_app.ReportError( "Notifications", error );
	}
}
