using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Goo;
using Lokn.Core;

namespace Lokn;

/// <summary>Runs work on the daemon's main thread on macOS, where AppKit, and so Goo's windows and status items, must live; the daemon's own loop runs
/// on another thread there (<see cref="HostRunner"/>).</summary>
[SupportedOSPlatform( "macos" )]
internal static class HostMainThread
{
	/// <summary>Stores the actions waiting for the main thread; adding completes once the daemon shut down.</summary>
	private static readonly BlockingCollection<Action> Queue = new();

	/// <summary>Queues an action for the main thread.</summary>
	/// <returns>False once the daemon shut down and the main thread runs nothing more.</returns>
	internal static bool Post( Action action )
	{
		try
		{
			Queue.Add( action );
			return true;
		}
		catch ( InvalidOperationException )
		{
			return false;
		}
	}

	/// <summary>Runs queued actions on the calling thread, the process's main thread, until <see cref="Complete"/>.</summary>
	/// <param name="log">Writes a failed action to the daemon's log.</param>
	internal static void Run( Action<string> log )
	{
		foreach ( var action in Queue.GetConsumingEnumerable() )
		{
			try
			{
				action();
			}
			catch ( Exception error )
			{
				log( $"ERROR main thread: {error}" );
			}
		}
	}

	/// <summary>Ends <see cref="Run"/> once the actions queued so far ran.</summary>
	internal static void Complete() => Queue.CompleteAdding();
}

/// <summary>Shows the daemon's icon in the macOS menu bar, with its status in the tooltip and a coloured dot, and the same menu as on Windows: Open Loom,
/// the status lines, Remote access, Start at login and Stop daemon (docs/remote.md, Roles).</summary>
/// <remarks>
/// A status item belongs to a Goo window on the main thread, so this opens a hidden one there that never shows, and runs Goo's loop on it until disposed;
/// the daemon starts as a menu bar app, without a Dock icon. The daemon's loop hands each new status to <see cref="Update"/>; the menu's actions go back
/// to the daemon through <see cref="HostTrayActions"/>. When macOS closes the window itself, as when the user logs out, the daemon stops. One per process.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal sealed class HostMenuBar : IDisposable
{
	/// <summary>Defines the icon's size in pixels: the menu bar's 18 points on a Retina display.</summary>
	private const int IconSize = 36;

	/// <summary>Defines how long disposing waits for the window to close, in milliseconds.</summary>
	private const int CloseTimeoutMilliseconds = 3000;

	/// <summary>Defines how long after a click a second one opens nothing more, in milliseconds, so a double-click opens Loom once.</summary>
	private const long OpenPauseMilliseconds = 1000;

	/// <summary>Defines the prefix of the menu's information lines' identifiers, which do nothing.</summary>
	private const string LinePrefix = "line-";

	/// <summary>Stores what the icon asks of the daemon.</summary>
	private readonly HostTrayActions _actions;

	/// <summary>Stores the icon's stable identity.</summary>
	private readonly string _id;

	/// <summary>Guards <see cref="_status"/>, <see cref="_window"/> and <see cref="_isClosed"/> between the daemon's loop and the main thread.</summary>
	private readonly Lock _gate = new();

	/// <summary>Set once the window closed, or never opened.</summary>
	private readonly ManualResetEventSlim _closed = new();

	/// <summary>Stores the latest status, or null when nothing is published.</summary>
	private HostStatus? _status;

	/// <summary>Stores the hidden window once open, null before and after.</summary>
	private Window? _window;

	/// <summary>Set once disposing asked the window to close.</summary>
	private bool _isClosed;

	/// <summary>Stores the status item while it shows; on the main thread.</summary>
	private TrayIcon? _icon;

	/// <summary>Stores Loom's icon as premultiplied RGBA, decoded once; on the main thread.</summary>
	private (byte[] Pixels, int Width, int Height)? _base;

	/// <summary>Stores the state the icon's pixels show and the pixels; on the main thread.</summary>
	private (HostState State, byte[] Rgba)? _pixels;

	/// <summary>Stores the menu last shown, whose items the menu's commands act on; on the main thread.</summary>
	private IReadOnlyList<HostTrayItem> _items = [];

	/// <summary>Stores when a click last opened Loom, in <see cref="Environment.TickCount64"/> milliseconds; on the main thread.</summary>
	private long _lastOpen = long.MinValue / 2;

	/// <summary>Stores whether a failed add was logged, so an icon the menu bar keeps refusing is logged once; on the main thread.</summary>
	private bool _isAddFailureLogged;

	/// <summary>Stores macOS's notification service, or null where Loom has no app identity; on the main thread.</summary>
	private NotificationService? _notifications;

	/// <summary>Stores the state last applied, so the notification shows once per change to needs you; on the main thread.</summary>
	private HostState? _lastState;

	/// <summary>Holds the devices whose pairing was announced or seen while Loom was connected, so each is announced at most once; on the main thread.</summary>
	private readonly HashSet<string> _shownPairings = new( StringComparer.Ordinal );

	/// <summary>Stores the application identity Goo opens AppKit and notifications with.</summary>
	private readonly string _applicationId;

	/// <summary>Queues the hidden window and its loop on the main thread; the icon shows once <see cref="Update"/> hands it a status that asks for it.</summary>
	/// <param name="actions">What the icon asks of the daemon.</param>
	/// <param name="id">The icon's identity, distinct for each daemon that may run at once, such as a bare one beside the user's.</param>
	/// <param name="applicationId">Loom's application identity, a bare folder's own for a bare daemon.</param>
	internal HostMenuBar( HostTrayActions actions, string id, string applicationId )
	{
		_actions = actions;
		_id = id;
		_applicationId = applicationId;
		if ( !HostMainThread.Post( Run ) )
			_closed.Set();
	}

	/// <summary>Hands the icon a new status; null or one with <see cref="HostStatus.IsTrayShown"/> off removes the icon. Any thread may call it.</summary>
	/// <param name="status">The daemon's status, or null.</param>
	internal void Update( HostStatus? status )
	{
		Window? window;
		lock ( _gate )
		{
			_status = status;
			window = _window;
		}
		window?.Post( Apply );
	}

	/// <summary>Removes the icon, closes the window and waits a while for the main thread to leave Goo's loop.</summary>
	public void Dispose()
	{
		Window? window;
		lock ( _gate )
		{
			_isClosed = true;
			window = _window;
		}
		window?.Post( () =>
		{
			Remove();
			window.RequestClose();
		} );
		if ( !_closed.Wait( CloseTimeoutMilliseconds ) )
			_actions.Log( "TRAY the menu bar's window did not close in time" );
	}

	/// <summary>Opens the hidden window on the main thread and runs Goo's loop until it closes; a close the daemon did not ask for stops the daemon.</summary>
	private void Run()
	{
		Window window;
		try
		{
			lock ( _gate )
			{
				if ( _isClosed )
					return;
			}
			// SDL reads this when it starts AppKit: it then leaves the app's kind alone instead of making it a regular app with a menu of its own.
			_ = SetEnvironment( "SDL_MAC_BACKGROUND_APP", "1", 1 );
			Application.Configure( "Loom", typeof( HostMenuBar ).Assembly.GetName().Version?.ToString( 3 ) ?? "1.0.0", _applicationId );
			// macOS asks for the notification service before the first window opens; it needs Loom.app's identity, which a bare build run from its
			// folder lacks.
			Application.Activated += FollowActivation;
			var notifications = Notifications.Open( new NotificationOptions() );
			_notifications = notifications.Service;
			if ( _notifications is null )
				_actions.Log( $"TRAY notifications are unavailable: {notifications.Status} {notifications.Error}".TrimEnd() );
			window = new Window
			{
				Title = "Loom daemon",
				InitiallyVisible = false,
				Decorated = false,
				Size = new LayoutSize( 1, 1 ),
			};
			window.Open();
			// An executable inside Loom.app starts as a regular app with a Dock icon, which the window's process needs. The daemon runs the same
			// executable, so it gave Loom a second Dock icon; an accessory app has none and keeps its menu bar icon.
			MakeAccessoryApp();
		}
		catch ( Exception error ) when ( error is GraphicsUnavailableException or InvalidOperationException or PlatformNotSupportedException )
		{
			_actions.Log( $"TRAY no window: the icon does not show: {error.Message}" );
			_closed.Set();
			return;
		}

		bool isClosed;
		lock ( _gate )
		{
			_window = window;
			isClosed = _isClosed;
		}
		if ( isClosed )
			window.RequestClose();
		else
			Apply();

		try
		{
			Application.Run( window );
		}
		finally
		{
			lock ( _gate )
			{
				_window = null;
				isClosed = _isClosed;
			}
			_icon = null;
			_closed.Set();
		}
		if ( !isClosed )
		{
			_actions.Log( "TRAY macOS closed the menu bar's window" );
			_actions.Stop();
		}
	}

	/// <summary>Shows the latest status: adds, changes or removes the icon; on the main thread.</summary>
	private void Apply()
	{
		HostStatus? status;
		Window? window;
		lock ( _gate )
		{
			status = _status;
			window = _window;
		}
		var previous = _lastState;
		_lastState = status?.State;
		if ( window is null )
			return;

		if ( status is not { IsTrayShown: true } )
		{
			Remove();
			return;
		}

		_items = HostTrayMenu.Build( status, status.CanStartAtLogin && _actions.IsStartAtLogin() );
		var options = new TrayOptions
		{
			Id = _id,
			Width = IconSize,
			Height = IconSize,
			Rgba = DrawIcon( status.State ),
			Tooltip = HostTrayMenu.BuildTip( status ),
			Menu = [.. _items.Select( BuildItem )],
		};
		if ( _icon is { } icon )
		{
			if ( icon.Update( options ) is not (TrayStatus.Registered or TrayStatus.NoHost) and var updated )
				_actions.Log( $"TRAY the icon could not be changed: {updated}" );
		}
		else if ( !Add( window, options ) )
			return;

		if ( status.State == HostState.NeedsYou && previous != HostState.NeedsYou )
			Notify( HostTrayMenu.BalloonTitle, HostTrayMenu.BuildBalloon( status ), "" );
		if ( HostTrayMenu.ShouldShowPairing( status, _shownPairings ) )
			Notify( status.PairingBalloonTitle, status.PairingBalloon, HostTrayMenu.RemoteAccessLink );
	}

	/// <summary>Adds the icon to the menu bar; on the main thread.</summary>
	/// <returns>Whether the icon is there, or registers once the menu bar is.</returns>
	private bool Add( Window window, TrayOptions options )
	{
		var result = TrayIcon.Create( window, options );
		if ( result.Icon is not { } created )
		{
			if ( !_isAddFailureLogged )
				_actions.Log( $"TRAY the icon could not be added: {result.Status} {result.Error}".TrimEnd() );
			_isAddFailureLogged = true;
			return false;
		}

		_icon = created;
		_isAddFailureLogged = false;
		created.CommandActivated += RunCommand;
		created.Activated += OpenFromClick;
		created.StatusChanged += status => _actions.Log( $"TRAY status {status}" );
		// NoHost keeps a live icon that registers once the menu bar is there, as Windows adds its icon when the taskbar starts.
		_actions.Log( $"TRAY status {result.Status}" );
		_actions.Log( "TRAY added" );
		return true;
	}

	/// <summary>Shows a notification, such as that a chat waits for the user, which opens Loom on a link when clicked; the first one asks macOS for
	/// permission when the user has not chosen yet, and macOS holds them back in Focus. On the main thread.</summary>
	/// <param name="title">The title.</param>
	/// <param name="text">The text.</param>
	/// <param name="link">The link a click opens Loom on, or empty for Loom as it is.</param>
	private void Notify( string title, string text, string link )
	{
		if ( _notifications is not { } service )
			return;

		var message = new NotificationMessage { Id = "loom-daemon", Title = title, Body = text, Payload = link };
		_ = ShowAsync( service, message );
	}

	/// <summary>Submits a notification, asking for permission once when macOS needs it first, and logs why one was not shown.</summary>
	private async Task ShowAsync( NotificationService service, NotificationMessage message )
	{
		try
		{
			var result = await service.ShowAsync( message ).ConfigureAwait( false );
			if ( result.Status == NotificationStatus.PermissionRequired
				&& (await service.RequestPermissionAsync().ConfigureAwait( false )).Permission == NotificationPermission.Granted )
				result = await service.ShowAsync( message ).ConfigureAwait( false );
			if ( result.Status is not (NotificationStatus.Accepted or NotificationStatus.Success) )
				_actions.Log( $"TRAY the notification did not show: {result.Status} {result.Error}".TrimEnd() );
		}
		catch ( Exception error ) when ( error is InvalidOperationException or ObjectDisposedException )
		{
			_actions.Log( $"TRAY the notification did not show: {error.Message}" );
		}
	}

	/// <summary>Follows what macOS hands the daemon, since it runs as Loom.app too: a click on one of its notifications, or a <c>loom://</c> link, opens
	/// Loom, which follows the link. On the main thread.</summary>
	private void FollowActivation( ApplicationActivation activation )
	{
		if ( activation.Kind == ApplicationActivationKind.Notification )
			_actions.Open( activation.Payload == HostTrayMenu.RemoteAccessLink ? HostTrayMenu.RemoteAccessLink : null );
		else if ( activation is { Kind: ApplicationActivationKind.OpenUri, Target: { } target } )
			_actions.Open( target.OriginalString );
	}

	/// <summary>Removes the icon when it shows; on the main thread.</summary>
	private void Remove()
	{
		if ( _icon is not { } icon )
			return;

		_icon = null;
		icon.Dispose();
		_actions.Log( "TRAY removed" );
	}

	/// <summary>Turns one item of the menu model into a native menu row; information lines get identifiers that do nothing.</summary>
	private static NativeMenuItem BuildItem( HostTrayItem item, int index ) => item.IsSeparator
		? new NativeMenuItem { Separator = true }
		: new NativeMenuItem
		{
			Id = item.Command == HostTrayCommand.None ? LinePrefix + index.ToString( CultureInfo.InvariantCulture ) : item.Command.ToString(),
			Text = item.Text,
			Enabled = item.IsEnabled,
			Checked = item.IsChecked,
		};

	/// <summary>Runs the menu item the user chose; on the main thread.</summary>
	private void RunCommand( string id )
	{
		if ( !Enum.TryParse<HostTrayCommand>( id, out var command ) )
			return;

		switch ( command )
		{
			case HostTrayCommand.Open:
				_actions.Open( null );
				break;
			case HostTrayCommand.RemoteAccess:
				_actions.Open( HostTrayMenu.RemoteAccessLink );
				break;
			case HostTrayCommand.StartAtLogin:
				_actions.SetStartAtLogin( !_items.Any( item => item is { Command: HostTrayCommand.StartAtLogin, IsChecked: true } ) );
				break;
			case HostTrayCommand.Stop:
				_actions.Log( "TRAY stop" );
				_actions.Stop();
				break;
		}
	}

	/// <summary>Opens Loom on a click of the icon that its menu did not take, once per double-click.</summary>
	private void OpenFromClick()
	{
		var now = Environment.TickCount64;
		if ( now - _lastOpen < OpenPauseMilliseconds )
			return;
		_lastOpen = now;
		_actions.Open( null );
	}

	/// <summary>Draws the icon for a state: Loom's icon with the state's dot, as on Windows; drawn again only when the state changes.</summary>
	private byte[] DrawIcon( HostState state )
	{
		if ( _pixels is { } drawn && drawn.State == state )
			return drawn.Rgba;

		var (pixels, width, height) = _base ??= ReadBase();
		var rgba = HostTrayIcon.ComposeRgba( pixels, width, height, IconSize, state );
		_pixels = (state, rgba);
		return rgba;
	}

	/// <summary>Decodes Loom's icon, the PNG the executable embeds, to premultiplied RGBA.</summary>
	private static (byte[] Pixels, int Width, int Height) ReadBase()
	{
		using var stream = typeof( HostMenuBar ).Assembly.GetManifestResourceStream( "Loom.png" ) ?? throw new InvalidOperationException( "The embedded icon is missing." );
		using var image = ImageSource.LoadThumbnail( stream, IconSize * 4, IconSize * 4 );
		var pixels = new byte[image.Width * image.Height * 4];
		image.CopyPixels( pixels );
		return (pixels, image.Width, image.Height);
	}

	/// <summary>Defines <c>NSApplicationActivationPolicyAccessory</c>: an app without a Dock icon or menus of its own that still shows menu bar icons.</summary>
	private const long AccessoryPolicy = 1;

	/// <summary>Takes the daemon out of the Dock: sets AppKit's application, which SDL created when the window opened, to an accessory app.</summary>
	private void MakeAccessoryApp()
	{
		var application = SendPointer( GetClass( "NSApplication" ), RegisterSelector( "sharedApplication" ) );
		if ( application == 0 || SendBool( application, RegisterSelector( "setActivationPolicy:" ), AccessoryPolicy ) == 0 )
			_actions.Log( "TRAY macOS refused to take the daemon out of the Dock" );
	}

	/// <summary>Finds an Objective-C class by name.</summary>
	[DllImport( "/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass" )]
	private static extern nint GetClass( [MarshalAs( UnmanagedType.LPUTF8Str )] string name );

	/// <summary>Finds or registers an Objective-C selector by name.</summary>
	[DllImport( "/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName" )]
	private static extern nint RegisterSelector( [MarshalAs( UnmanagedType.LPUTF8Str )] string name );

	/// <summary>Sends a message without arguments that returns an object.</summary>
	[DllImport( "/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend" )]
	private static extern nint SendPointer( nint receiver, nint selector );

	/// <summary>Sends a message with one integer argument that returns a <c>BOOL</c>.</summary>
	[DllImport( "/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend" )]
	private static extern byte SendBool( nint receiver, nint selector, long value );

	/// <summary>Sets a variable in the process's native environment, where SDL reads its hints; .NET keeps its own copy and never changes this one.</summary>
	[DllImport( "libc", EntryPoint = "setenv", SetLastError = true )]
	private static extern int SetEnvironment( [MarshalAs( UnmanagedType.LPUTF8Str )] string name, [MarshalAs( UnmanagedType.LPUTF8Str )] string value, int overwrite );
}
