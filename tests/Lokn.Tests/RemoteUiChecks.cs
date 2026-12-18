using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Goo;
using Goo.Embedding;
using Lokn.Core;
using Theme = Lokn.Core.Theme;
using Lokn.Modules.Conversations;
using Lokn.Modules.Omp;
using Lokn.Modules.Projects;
using Lokn.Modules.Remote;
using Lokn.Modules.Workspaces;
using Lokn.Relay;

namespace Lokn.Tests;

/// <summary>Checks the Remote module's surfaces in native Goo windows: Remote access in the local and daemon roles and with a paired host, pairing with
/// its QR code and the Allow control right away switch, the pairing confirm dialog, the devices list, Add host and Remove, and the Window stream panel
/// with frames of a real window, through an in-process gateway and relay.</summary>
/// <remarks>
/// Every application keeps its settings and stores in memory and its files in a temporary folder. The daemon-role windows reach the in-process gateway
/// over in-memory connections, never this PC's daemon, and nothing presses Stop daemon, which would stop the user's. Add host dials the in-process
/// relay on loopback. Streams capture the checks' own window, and no input is sent to a stream. Input focuses its target first and every step waits on
/// the state it changes (<see cref="UiInput"/>), so a window that lost the system focus, as the daemon's does while the paired PC's window shows, still
/// takes it.
/// </remarks>
internal static class RemoteUiChecks
{
	/// <summary>Defines the title of the checks' windows, which the Window stream panel lists.</summary>
	private const string WindowTitle = "Lokn remote access checks";

	/// <summary>Defines the frame count used to settle layout and accessibility updates.</summary>
	private const int SettleFrames = 16;

	/// <summary>Defines how long one step may take; the daemon's status in Remote access refreshes every five seconds.</summary>
	private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds( 30 );

	/// <summary>Runs the local role and stream checks, then the daemon, paired host and devices checks against one gateway, failing when a view faulted.</summary>
	internal static void Run()
	{
		var faults = new List<string>();
		void Record( Type view, Exception error ) => faults.Add( $"{view.Name}: {error.Message}" );
		CellFaults.Faulted += Record;
		var folder = Path.Combine( Path.GetTempPath(), "lokn-remote-ui-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			CheckLocalRole( folder );
			CoreChecks.Check( faults.Count == 0, "No view faulted in the local role: " + string.Join( "; ", faults ) );
			CheckHostRoles( folder );
			CoreChecks.Check( faults.Count == 0, "No view faulted in the daemon and paired host roles: " + string.Join( "; ", faults ) );
		}
		finally
		{
			CellFaults.Faulted -= Record;
		}

		TryDelete( folder );
		Console.WriteLine( "PASS native Remote access: Serve over Off and the empty PCs part in the local role, no pairing while Off; the daemon role's status bar entry, the relay mode with its relay status, Pair to control's code, Pair to watch's QR code withdrawn by Done, by closing Settings and by closing Loom, and devices with Revoke; the pairing confirm dialog's Allow control and View only; Add a PC's refused links, pairing through a relay with the link the daemon's window shows, as view only, control granted, and Remove; the Window stream panel's window list and frames of a real window, in process and over the relay; no faulted views." );
	}

	/// <summary>Checks Remote access in the <c>local</c> role, then the Window stream panel over <see cref="LocalStreamSource"/>: its list and a frame of this window.</summary>
	private static void CheckLocalRole( string folder )
	{
		var app = BuildApp();
		var module = new RemoteModule( new RemoteHooks { DataFolder = Path.Combine( folder, "local" ), Role = RemoteModule.LocalRole } );
		var screen = new Screen( app, [], () => CoreChecks.Check( app.Load( module ) && module.Daemon is null && module.Gateway is null && module.Links.Count == 0,
			"The Remote module loads in the local role without a link." ) );
		UiTestLoop.Run( screen.Window, ui =>
		{
			screen.Pump();
			ui.OnUi( () => module.OpenAccess( app, AccessContent.AddHostRequest ) );
			screen.PumpUntil( () => screen.HasButton( "Off, selected" ), "Remote access opens in Settings, in the local role, serving over nothing." );
			CoreChecks.Check( ui.OnUi( () => screen.HasText( "PCs you connect to" ) && screen.Has( AccessibilityRole.TextInput, "Add a PC" )
				&& screen.Find( node => node.Role == AccessibilityRole.Button && node.Name == "Add" ) is { Disabled: true } && !screen.HasButton( "Pair to control\u2026" )
				&& screen.HasButton( "Anywhere: a link (Tailscale Funnel)" ) ),
				"In the local role Remote access offers every way to serve, no pairing while Off, and an empty PCs part whose Add waits for a link." );
			CoreChecks.Check( ui.OnUi( () => screen.Find( node => node.Role == AccessibilityRole.Button && node.Name?.StartsWith( "Daemon: ", StringComparison.Ordinal ) == true ) ) is null,
				"The local role shows no connection in the status bar." );

			ui.OnUi( () => app.Panels.Open( $"remote.{StreamPanel.Id}" ) );
			screen.PumpUntil( () => screen.HasButton( "Stream " + WindowTitle ), "The Window stream panel lists this PC's windows, this check's among them." );
			CoreChecks.Check( ui.OnUi( () => screen.HasText( "Stream a window" ) && screen.HasButton( "Refresh" ) ), "The window list has its heading and Refresh." );
			screen.ClickButton( "Stream " + WindowTitle, () => screen.HasText( " fps · " ),
				"A frame of this window arrives from the local stream source and the toolbar shows its size, frame rate and latency.", retry: false );
			// The stream's toolbar marks a view-only stream " · view only"; Remote access, still open beside it, mentions view only in its Hosts help.
			CoreChecks.Check( ui.OnUi( () => screen.Find( node => node.Name == "Stream of " + WindowTitle ) is { Bounds: { Width: > 0, Height: > 0 } } && !screen.HasText( " · view only" ) ),
				"The frame surface is named for the streamed window, and a local stream is not view only." );
			screen.ClickButton( "Windows", () => screen.HasButton( "Stream " + WindowTitle ), "Windows stops the stream and lists the windows again.", retry: false );
			CoreChecks.Check( app.LastError is null, $"The local role's panels report no failure ({app.LastError})." );
		} );
	}

	/// <summary>Runs a host with its gateway and an in-process relay, and checks the daemon role, the paired host role and the devices list against them.</summary>
	private static void CheckHostRoles( string folder )
	{
		var relay = RelayApp.Build( ["http://127.0.0.1:0"], ["--Logging:LogLevel:Default=None"] );
		relay.StartAsync().GetAwaiter().GetResult();
		var relayUrl = relay.Urls.Single();
		var hostQueue = new List<Action>();
		var host = new LoknApplication { IsHost = true };
		host.BindDispatcher( action =>
		{
			lock ( hostQueue )
				hostQueue.Add( action );
			return true;
		} );
		try
		{
			LoadOmp( host );
			var hostStore = new ConversationStore( new ProjectStore() );
			var hostRemote = new RemoteModule( new RemoteHooks { DataFolder = Path.Combine( folder, "host" ) } );
			CoreChecks.Check( ProjectChecks.LoadProjects( host, hostStore ) && host.Load( new WorkspacesModule( Path.Combine( folder, "workspaces.json" ) ) )
				&& host.Load( new ConversationsModule( hostStore, ConversationsModule.BuildChat ) ) && host.Load( hostRemote ) && hostRemote.Gateway is not null,
				"The host loads its stores and starts the gateway." );
			var gateway = hostRemote.Gateway!;

			// The daemon's window keeps showing its link while the paired PC pastes it, as a link works only while it is shown.
			var (daemonApp, daemonModule, daemon) = OpenDaemonClient( Path.Combine( folder, "daemon" ), hostQueue, gateway );
			string deviceId = "";
			UiTestLoop.Run( daemon.Window, _ =>
			{
				daemon.Pump();
				var (withdrawn, live) = CheckDaemonRole( daemonApp, daemonModule, daemon, gateway, relayUrl );
				deviceId = CheckRemoteRole( Path.Combine( folder, "remote" ), hostQueue, gateway, relayUrl, withdrawn, live );
				CloseShowingLink( daemon, gateway );
			} );
			CheckDevices( Path.Combine( folder, "daemon-again" ), hostQueue, gateway, deviceId );
			CoreChecks.Check( host.LastError is null, $"The host reports no failure ({host.LastError})." );
		}
		finally
		{
			host.Shutdown();
			using var now = new CancellationTokenSource( TimeSpan.FromMilliseconds( 500 ) );
			try
			{
				relay.StopAsync( now.Token ).GetAwaiter().GetResult();
			}
			catch ( OperationCanceledException )
			{
				// The relay's sockets were aborted.
			}
			relay.DisposeAsync().AsTask().GetAwaiter().GetResult();
		}
	}

	/// <summary>Checks Remote access in the <c>daemon</c> role: the status bar entry, the daemon's status, the stop confirmation, the relay mode, and pairing
	/// with its QR code, withdrawn by Done and by closing Remote access.</summary>
	/// <returns>The link withdrawn with Done and the live link shown last.</returns>
	private static (string Withdrawn, string Live) CheckDaemonRole( LoknApplication app, RemoteModule module, Screen screen, HostGateway gateway, string relayUrl )
	{
		var client = module.Daemon!;
		screen.PumpUntil( () => client.Status == ClientState.Connected, "The daemon-role client connects to the gateway." );
		bool IsAccessOpen() => app.Panels.Panels.Any( panel => panel.TypeId == "shell.settings" );
		screen.ClickUntil( node => node.Role == AccessibilityRole.Button && node.Name?.StartsWith( $"Daemon: {Environment.MachineName}. ", StringComparison.Ordinal ) == true,
			"the status bar's daemon connection", IsAccessOpen, "The status bar's daemon connection opens Remote access in Settings." );
		screen.PumpUntil( () => screen.HasButton( "Off, selected" ), "Remote access opens serving over nothing." );
		CoreChecks.Check( !UiTestLoop.Invoke( () => screen.HasButton( "Pair to control\u2026" ) ), "While Off, Remote access offers no pairing." );

		// Choosing a mode sends admin.network once the daemon answers; this check sends it with a free port and the in-process relay.
		var port = FindFreePort();
		var network = Frame.Create( "admin.network" );
		network["network"] = "relay";
		network["port"] = port;
		network["relayUrl"] = relayUrl;
		var applied = client.RequestAsync( network, CancellationToken.None );
		screen.PumpUntil( () => applied.IsCompleted, "The daemon answers admin.network." );
		CoreChecks.Check( gateway.Network is { Mode: "relay" } mode && mode.Port == port && mode.RelayUrl == relayUrl, "The gateway runs the relay mode with the port and relay." );
		screen.PumpUntil( () => screen.HasButton( "Through a relay, selected" ) && screen.HasText( "Relay: Connected to the relay at 127.0.0.1:" ),
			"The refreshed status marks the relay and shows the gateway connected to it." );

		screen.ClickButton( "Pair to control\u2026", () => ReadLink( screen ) is not null && screen.HasText( "The device gets control of this PC" ),
			"Pair to control shows a code and says the device gets control." );
		CoreChecks.Check( gateway.LiveOffer is { Control: true }, "The daemon's live offer grants control." );
		screen.ClickButton( "Done", () => screen.HasButton( "Pair to control\u2026" ) && gateway.LiveOffer is null, "Done withdraws the control offer." );

		screen.ClickButton( "Pair to watch\u2026", () => ReadLink( screen ) is not null && screen.Find( IsQrCode ) is not null, "Pair to watch shows a QR code and a link." );
		var withdrawn = UiTestLoop.Invoke( () => ReadLink( screen ) )!;
		CoreChecks.Check( UiTestLoop.Invoke( () => screen.Find( IsQrCode ) ) is { Bounds: { Width: >= 100 } bounds } && Math.Abs( bounds.Width - bounds.Height ) < 1, "The QR code is square and large enough to scan." );
		CoreChecks.Check( PairingLink.TryParse( withdrawn ) is { } link && link.HostId == gateway.Keys.HostId && link.Relay == relayUrl
			&& link.Addrs.SequenceEqual( HostGateway.ReadLanAddresses().Select( address => $"{address}:{port}" ) ),
			"The pairing link names the host, its LAN addresses for a Loom PC on the same network, and the relay." );
		CoreChecks.Check( UiTestLoop.Invoke( () => screen.HasText( "expires in " ) ) && gateway.LiveOffer is { Control: false }, "The offer shows its countdown and is live on the daemon to watch." );
		screen.ClickButton( "Done", () => screen.Find( IsQrCode ) is null && screen.HasButton( "Pair to watch\u2026" ) && gateway.LiveOffer is null,
			"Done hides the code and withdraws the offer on the daemon." );

		// A link works only while it is shown: closing Settings withdraws the one Remote access shows.
		screen.ClickButton( "Pair to watch\u2026", () => ReadLink( screen ) is { } shown && shown != withdrawn && gateway.LiveOffer is not null, "A new code shows a new link, live on the daemon." );
		UiTestLoop.Invoke( () => app.Panels.Close( app.Panels.Panels.Single( panel => panel.TypeId == "shell.settings" ).Id ) );
		screen.PumpUntil( () => gateway.LiveOffer is null && !IsAccessOpen(), "Closing Settings withdraws the link Remote access showed on the daemon." );
		UiTestLoop.Invoke( () => module.OpenAccess( app ) );
		screen.PumpUntil( () => screen.HasButton( "Pair to watch\u2026" ), "Remote access opens again in the daemon role." );
		screen.ClickButton( "Pair to watch\u2026", () => ReadLink( screen ) is { } next && next != withdrawn && gateway.LiveOffer is not null, "A new code shows another new link." );
		var live = UiTestLoop.Invoke( () => ReadLink( screen ) )!;
		CoreChecks.Check( app.LastError is null, $"The daemon role reports no failure ({app.LastError})." );
		return (withdrawn, live);
	}

	/// <summary>Shows a new link in the daemon's window and closes the window, which shuts its Loom down: the daemon withdraws the link.</summary>
	private static void CloseShowingLink( Screen daemon, HostGateway gateway )
	{
		// The daemon's window lost the system focus to the paired PC's while it waited; its clicks still land.
		daemon.PumpUntil( () => daemon.Find( IsQrCode ) is null, "The daemon's window hides its code once a device used its link." );
		daemon.ClickButton( "Pair to watch\u2026", () => ReadLink( daemon ) is not null && gateway.LiveOffer is not null, "The daemon's window, back after the paired PC's, shows a new link." );
		daemon.Close();
	}

	/// <summary>Checks the hosts part in the <c>local</c> role: Add a PC refuses a pasted text that is no link and a withdrawn link, pairs through the
	/// relay as view only and shows the host at once; the Window stream on that host is refused to a view-only device and works over the relay once
	/// control is granted; and Remove forgets the host.</summary>
	/// <returns>The paired device's id.</returns>
	private static string CheckRemoteRole( string dataFolder, List<Action> hostQueue, HostGateway gateway, string relayUrl, string withdrawn, string live )
	{
		var app = BuildApp();
		var module = new RemoteModule( new RemoteHooks { DataFolder = dataFolder, Role = RemoteModule.LocalRole } );
		var screen = new Screen( app, hostQueue, () => CoreChecks.Check( app.Load( module ) && module.Links.Count == 0, "The Remote module starts in the local role with no paired host." ) );
		screen.Open();
		UiTestLoop.Invoke( () => module.OpenAccess( app, AccessContent.AddHostRequest ) );
		var access = UiTestLoop.Invoke( () => app.Panels.Panels.Single( panel => panel.TypeId == "shell.settings" ).Id );
		screen.PumpUntil( () => screen.HasText( "PCs you connect to" ), "Remote access opens with its hosts part." );
		CoreChecks.Check( UiTestLoop.Invoke( () => !screen.HasButton( "Remove\u2026" ) && screen.Has( AccessibilityRole.TextInput, "Add a PC" )
			&& screen.Find( node => node.Role == AccessibilityRole.Button && node.Name == "Add" ) is { Disabled: true } ),
			"Before pairing, Remote access shows no paired host and the Add a PC field with Add disabled until a link is pasted." );

		screen.Type( "Add a PC", "not a pairing link" );
		screen.ClickButton( "Add", () => screen.HasText( "That is not a Loom pairing link." ), "Text that holds no pairing link is refused with the reason." );
		screen.Type( "Add a PC", withdrawn );
		screen.ClickButton( "Add", () => screen.HasText( "The pairing link is wrong, used or expired." ), "The host refuses, through the relay, a link withdrawn with Done." );
		CoreChecks.Check( gateway.Devices.Devices.Count == 0 && PairedHosts.Read( dataFolder ).Count == 0 && module.Links.Count == 0, "A refused link pairs no device and adds no host." );
		screen.Type( "Add a PC", live );
		screen.ClickButton( "Add", () => module.Links is [{ Status: ClientState.Connected }] && screen.HasText( "Paired with " ),
			"The live link, still shown by the daemon's window, pairs through the relay and the host connects at once." );
		var client = module.Links.Single();
		var device = gateway.Devices.Devices.Single();
		CoreChecks.Check( device.Name == Environment.MachineName && device.Scopes.SequenceEqual( DeviceScopes.Paired ) && !client.Scopes.Contains( DeviceScopes.Control )
			&& PairedHosts.Read( dataFolder ).Single().HostId == gateway.Keys.HostId && app.Hosts.Find( gateway.Keys.HostId ) is not null,
			"The paired PC is stored under its name with view only, and the host is saved and registered." );
		screen.PumpUntil( () => screen.HasText( "via relay" ) && screen.HasButton( "Remove\u2026" ), "Remote access shows the host's connection through the relay and Remove." );
		CoreChecks.Check( UiTestLoop.Invoke( () => screen.Find( node => node.Role == AccessibilityRole.Button && node.Name?.StartsWith( "Daemon: ", StringComparison.Ordinal ) == true ) ) is null,
			"The status bar shows no daemon entry for a paired host; the sidebar's host switcher lists it." );

		var stream = UiTestLoop.Invoke( () => app.Panels.Open( $"remote.{StreamPanel.Id}", hostId: client.Host.Id ) );
		screen.PumpUntil( () => screen.HasText( "Could not list windows" ), "A view-only device's Window stream panel says it cannot list the host's windows." );
		CoreChecks.Check( !UiTestLoop.Invoke( () => screen.HasButton( "Stream " + WindowTitle ) ), "A view-only device sees none of the host's windows." );

		// Loom on the host's PC grants control as its Allow control switch does; the device reconnects with it.
		var (adminHost, adminEnd) = MemoryConnection.CreatePair();
		_ = gateway.RunConnectionAsync( adminHost, HostGateway.LocalDevice, HostGateway.LocalName, DeviceScopes.Controlling );
		var admin = new RpcPeer( adminEnd );
		admin.Start();
		var grant = Frame.Create( "admin.scopes" );
		grant["deviceId"] = device.DeviceId;
		grant["control"] = true;
		var granted = admin.RequestAsync( grant, CancellationToken.None );
		screen.PumpUntil( () => granted.IsCompleted, "The daemon answers admin.scopes." );
		CoreChecks.Check( granted.IsCompletedSuccessfully, $"The daemon grants control ({granted.Exception?.GetBaseException().Message})." );
		admin.DisposeAsync().AsTask().GetAwaiter().GetResult();
		screen.PumpUntil( () => client.Status == ClientState.Connected && client.Scopes.Contains( DeviceScopes.Control ), "Granting control reconnects the device with it." );
		UiTestLoop.Invoke( () => app.Panels.Activate( access ) );
		screen.PumpUntil( () => screen.HasText( "via relay" ), "Remote access still shows the host's connection through the relay." );

		UiTestLoop.Invoke( () => app.Panels.Activate( stream ) );
		screen.ClickButton( "Refresh", () => screen.HasButton( "Stream " + WindowTitle ), "With control, the Window stream panel lists the host's windows over the relay.", retry: false );
		screen.ClickButton( "Stream " + WindowTitle, () => screen.HasText( " fps · " ), "A frame of the host's window arrives over the relay.", retry: false );
		CoreChecks.Check( !UiTestLoop.Invoke( () => screen.HasText( " · view only" ) ), "A controlling device's stream is not view only." );
		screen.ClickButton( "Windows", () => screen.HasButton( "Stream " + WindowTitle ), "Windows ends the stream over the relay.", retry: false );
		CoreChecks.Check( app.LastError is null, $"The paired host reports no failure ({app.LastError})." );

		UiTestLoop.Invoke( () => app.Panels.Activate( access ) );
		screen.ClickButton( "Remove\u2026", () => screen.HasText( "keeps this device until you revoke it there." ) && screen.HasButton( "Remove" ),
			"Remove asks first and says the host keeps this device." );
		screen.ClickButton( "Remove", () => !screen.HasButton( "Remove\u2026" ) && module.Links.Count == 0, "Remove forgets the host in this Loom." );
		CoreChecks.Check( PairedHosts.Read( dataFolder ).Count == 0 && app.Hosts.Find( gateway.Keys.HostId ) is null && app.Panels.Sessions.All( session => session.Info.Id != stream )
			&& gateway.Devices.Find( device.DeviceId ) is not null, "Removing the host drops its entry and its panels, and the host keeps the device." );
		screen.Close();
		return device.DeviceId;
	}

	/// <summary>Checks the devices list in the <c>daemon</c> role: the paired PC, which has control, and Remove; then the pairing confirm dialog for devices
	/// that pair with view only, answered Allow control and View only.</summary>
	private static void CheckDevices( string dataFolder, List<Action> hostQueue, HostGateway gateway, string deviceId )
	{
		var (app, module, screen) = OpenDaemonClient( dataFolder, hostQueue, gateway );
		UiTestLoop.Run( screen.Window, ui =>
		{
			screen.Pump();
			screen.PumpUntil( () => gateway.LiveOffer is null, "Closing Loom while it showed a link withdrew it on the daemon." );
			screen.PumpUntil( () => module.Daemon!.Status == ClientState.Connected, "The daemon-role client connects again." );
			ui.OnUi( () => module.OpenAccess( app ) );
			var name = Environment.MachineName;
			screen.PumpUntil( () => screen.HasButton( "Revoke " + name ), "The devices list shows the paired PC with Revoke." );
			screen.ClickButton( "Revoke " + name, () => screen.HasText( $"{name} is signed out." ) && !screen.HasButton( "Revoke " + name ), "Revoke signs the device out and drops it from the list." );
			CoreChecks.Check( gateway.Devices.Find( deviceId ) is null && app.LastError is null, $"The daemon forgets the removed device and the daemon role reports no failure ({app.LastError})." );

			string PairDevice( string name )
			{
				using var keys = RemoteKeys.Create();
				var offer = gateway.CreateOffer( ["127.0.0.1:9"], null );
				var id = Guid.NewGuid().ToString( "N" );
				var (hostEnd, deviceEnd) = MemoryConnection.CreatePair();
				_ = SecureChannel.AcceptAsync( hostEnd, gateway.Keys, gateway.Devices, gateway.Offers, CancellationToken.None );
				var pairing = SecureChannel.PairAsync( deviceEnd, keys, id, name, offer.Link, CancellationToken.None );
				screen.PumpUntil( () => pairing.IsCompleted, $"{name} pairs." );
				CoreChecks.Check( pairing.IsCompletedSuccessfully, $"{name} pairs ({pairing.Exception?.GetBaseException().Message})." );
				return id;
			}

			string DescribePairing() =>
				$"waiting on the daemon: {string.Join( ", ", gateway.Pending.Select( pending => pending.Name ) )}; asked in this Loom: "
				+ string.Join( ", ", module.Prompts?.Pending.Select( pending => pending.Name ) ?? [] );

			var tablet = PairDevice( "Tablet" );
			screen.PumpUntil( () => screen.Has( AccessibilityRole.Dialog, "Allow Tablet to control this PC?" ) && screen.HasButton( "Allow control" ) && screen.HasButton( "View only" ),
				"A device that pairs with view only opens the confirm dialog with Allow control and View only.", DescribePairing );
			// The dialog is modal, so Remote access's list behind it is out of the accessibility tree until it closes; the list reads the same pending devices.
			CoreChecks.Check( module.Prompts?.Pending is [{ Name: "Tablet" }] && app.Notifications.Items.Any( item => item.Title == "Tablet paired with this PC" ),
				$"The device waits for an answer, and a notification asks too (notifications: {string.Join( " | ", app.Notifications.Items.Select( item => item.Title ) )})." );
			screen.ClickButton( "Allow control", () => !screen.Has( AccessibilityRole.Dialog, "Allow Tablet to control this PC?" ) && !screen.HasText( "Waiting for your answer" ),
				"Allow control closes the dialog and the device stops waiting.", detail: DescribePairing );
			CoreChecks.Check( gateway.Devices.Find( tablet )?.Scopes.Contains( DeviceScopes.Control ) == true && gateway.Pending.Count == 0, "Allow control grants the device control on the daemon." );
			var watch = PairDevice( "Watch" );
			screen.PumpUntil( () => screen.Has( AccessibilityRole.Dialog, "Allow Watch to control this PC?" ), "The next view-only pairing asks again.", DescribePairing );
			screen.ClickButton( "View only", () => !screen.Has( AccessibilityRole.Dialog, "Allow Watch to control this PC?" ) && gateway.Pending.Count == 0,
				"View only closes the dialog and the device stops waiting.", detail: DescribePairing );
			CoreChecks.Check( gateway.Devices.Find( watch )?.Scopes.SequenceEqual( DeviceScopes.Paired ) == true && app.LastError is null,
				$"View only keeps the device view-only, and the daemon role reports no failure ({app.LastError})." );
		} );
	}

	/// <summary>Opens a window over a <c>daemon</c>-role application whose dialer hands the gateway the other end of an in-memory pair as Loom on this PC.</summary>
	private static (LoknApplication App, RemoteModule Module, Screen Screen) OpenDaemonClient( string dataFolder, List<Action> hostQueue, HostGateway gateway )
	{
		var app = BuildApp();
		var module = new RemoteModule( new RemoteHooks
		{
			DataFolder = dataFolder,
			Role = RemoteModule.DaemonRole,
			Dial = ( hostId, cancellationToken ) =>
			{
				var (hostEnd, clientEnd) = MemoryConnection.CreatePair();
				_ = gateway.RunConnectionAsync( hostEnd, HostGateway.LocalDevice, HostGateway.LocalName, DeviceScopes.Controlling );
				return Task.FromResult( new ClientCarrier( clientEnd, DeviceScopes.Controlling, "pipe" ) );
			},
		} );
		// The daemon's window stays open beside the paired PC's, whose Window stream lists both; its own title keeps the paired PC's window the one to stream.
		var screen = new Screen( app, hostQueue, () =>
		{
			CoreChecks.Check( app.Load( module ) && module.Daemon is not null, "The Remote module links with the daemon in the daemon role." );
			app.Settings.Set( RemoteModule.Role, SettingsScope.Global, RemoteModule.DaemonRole );
		}, WindowTitle + " (daemon)" );
		return (app, module, screen);
	}

	/// <summary>Creates an application with settings and stores in memory: the shell, Omp with the fixture, Projects and Conversations.</summary>
	private static LoknApplication BuildApp()
	{
		var app = new LoknApplication();
		CoreChecks.Check( app.Load( new ShellModule() ), "The shell loads." );
		LoadOmp( app );
		var store = new ConversationStore( new ProjectStore() );
		CoreChecks.Check( ProjectChecks.LoadProjects( app, store ) && app.Load( new ConversationsModule( store, ConversationsModule.BuildChat ) ), "Projects and Conversations load." );
		return app;
	}

	/// <summary>Loads Omp with the fixture (this executable) as its executable, so no real agent starts.</summary>
	private static void LoadOmp( LoknApplication app )
	{
		CoreChecks.Check( app.Load( new OmpModule() ), "Omp loads." );
		app.Settings.Set( OmpModule.Executable, SettingsScope.Global, Path.Combine( AppContext.BaseDirectory, "Lokn.Tests.exe" ) );
	}

	/// <summary>Determines whether a semantic node is the pairing QR code.</summary>
	private static bool IsQrCode( AccessibilityNode node ) => node.Name == "Pairing QR code";

	/// <summary>Reads the native pairing link Remote access shows, or null when none shows.</summary>
	private static string? ReadLink( Screen screen ) => screen.Nodes
		.SelectMany( node => (string?[])[node.Name, node.Value] )
		.FirstOrDefault( text => text?.StartsWith( PairingLink.UriPrefix, StringComparison.Ordinal ) == true );

	/// <summary>Finds a loopback port no listener uses.</summary>
	private static int FindFreePort()
	{
		var listener = new TcpListener( IPAddress.Loopback, 0 );
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}

	/// <summary>Enumerates a semantic subtree.</summary>
	private static IEnumerable<AccessibilityNode> Flatten( AccessibilityNode node )
	{
		yield return node;
		foreach ( var child in node.Children )
		{
			foreach ( var descendant in Flatten( child ) )
				yield return descendant;
		}
	}

	/// <summary>Deletes a temporary folder, leaving it when a file is still in use.</summary>
	private static void TryDelete( string folder )
	{
		try
		{
			Directory.Delete( folder, recursive: true );
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException )
		{
		}
	}

	/// <summary>One native window over an application, which also runs the host's queued work between frames.</summary>
	private sealed class Screen
	{
		/// <summary>Defines how long a click may take to show its result before it counts as not pressed and is pressed again.</summary>
		private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds( 2 );

		/// <summary>Defines how many times a click that showed no result is pressed.</summary>
		private const int MaxPresses = 3;

		/// <summary>Stores the host application's queued work, run on this thread as its UI thread.</summary>
		private readonly List<Action> _host;

		/// <summary>Stores the window's accessibility tree.</summary>
		private readonly SemanticAdapter _semantics = new();

		/// <summary>Creates the window over the application and binds the application's dispatcher to it, then runs <paramref name="load"/> so modules it
		/// starts post to the window.</summary>
		/// <param name="app">The application the window shows.</param>
		/// <param name="host">The host application's queue, or an empty one.</param>
		/// <param name="load">Loads the modules that need the dispatcher at startup.</param>
		/// <param name="title">The window's title.</param>
		public Screen( LoknApplication app, List<Action> host, Action load, string title = WindowTitle )
		{
			_host = host;
			Window = new Window
			{
				Title = title,
				Size = new( 1200, 800 ),
				Decorated = false,
				Backdrop = WindowBackdrop.Mica,
				Background = Theme.Current.Canvas,
				Foreground = Theme.Current.Text,
				Root = new ShellView( app ) { AppliesNativeWindowHooks = false },
			};
			AccessibilityHost.SetAdapter( Window, _semantics );
			app.BindDispatcher( action => Application.Post( action ) );
			app.Commands.BindDispatcher( operation => Application.InvokeAsync( operation ) );
			load();
		}

		/// <summary>Opens this window on the active UI thread and settles its initial frames.</summary>
		public void Open()
		{
			UiTestLoop.Invoke( Window.Open );
			Pump();
		}

		/// <summary>Gets the native window.</summary>
		public Window Window
		{
			get;
		}

		/// <summary>Gets the semantic nodes in source order.</summary>
		public IEnumerable<AccessibilityNode> Nodes => Flatten( _semantics.Tree!.Root! );

		/// <summary>Finds the first node that matches, or null.</summary>
		public AccessibilityNode? Find( Func<AccessibilityNode, bool> match ) => Nodes.FirstOrDefault( match );

		/// <summary>Determines whether a node has the role and exact name.</summary>
		public bool Has( AccessibilityRole role, string name ) => Nodes.Any( node => node.Role == role && node.Name == name );

		/// <summary>Determines whether a button has the exact name.</summary>
		public bool HasButton( string name ) => Has( AccessibilityRole.Button, name );

		/// <summary>Determines whether a node's name or value contains a fragment.</summary>
		public bool HasText( string fragment ) =>
			Nodes.Any( node => (node.Name?.Contains( fragment, StringComparison.Ordinal ) ?? false) || (node.Value?.Contains( fragment, StringComparison.Ordinal ) ?? false) );

		/// <summary>Clicks the one button with the exact name and waits until the state the click changes holds.</summary>
		/// <param name="name">The button's name.</param>
		/// <param name="done">Whether the click took effect.</param>
		/// <param name="what">What the click does, for failures.</param>
		/// <param name="retry">Whether a press that showed nothing is made again; false for a button whose effect takes long and would start twice.</param>
		/// <param name="detail">Describes the state behind a failure, or null.</param>
		public void ClickButton( string name, Func<bool> done, string what, bool retry = true, Func<string>? detail = null ) =>
			ClickUntil( node => node.Role == AccessibilityRole.Button && node.Name == name, name, done, what, retry, detail );

		/// <summary>Clicks the one matching node (<see cref="UiInput.Click"/>) and waits until the state the click changes holds. A press that did not take,
		/// as the node still shows unchanged and enabled after <see cref="RetryAfter"/>, is made again; a node the click changed, hid or disabled, such as a
		/// switch whose name says its new state or a button busy with its request, is never pressed twice.</summary>
		/// <param name="match">Selects the node.</param>
		/// <param name="target">Names the node in failures.</param>
		/// <param name="done">Whether the click took effect.</param>
		/// <param name="what">What the click does, for failures.</param>
		/// <param name="retry">Whether a press that showed nothing is made again.</param>
		/// <param name="detail">Describes the state behind a failure, or null.</param>
		public void ClickUntil( Func<AccessibilityNode, bool> match, string target, Func<bool> done, string what, bool retry = true, Func<string>? detail = null )
		{
			for ( var press = 1; ; press++ )
			{
				UiInput.Click( Window, () => Nodes.SingleOrDefault( match ), Pump, target );
				var clock = Stopwatch.StartNew();
				while ( retry && !UiTestLoop.Invoke( done ) && clock.Elapsed < RetryAfter )
					Pump();
				if ( !retry || UiTestLoop.Invoke( done ) || press == MaxPresses || UiTestLoop.Invoke( () => Nodes.Count( match ) != 1 || Nodes.First( match ).Disabled ) )
					break;
			}
			PumpUntil( done, what, detail );
		}

		/// <summary>Replaces the text of the one text entry with the exact name through native keyboard input, focusing it first (<see cref="UiInput.Type"/>).</summary>
		public void Type( string name, string text ) =>
			UiInput.Type( Window, () => Nodes.SingleOrDefault( node => node.Role == AccessibilityRole.TextInput && node.Name == name ), Pump, name + " entry", text );

		/// <summary>Pumps until a condition holds, failing with what was expected, the state behind it and what shows after <see cref="StepTimeout"/>.</summary>
		public void PumpUntil( Func<bool> condition, string what, Func<string>? detail = null )
		{
			var clock = Stopwatch.StartNew();
			while ( !UiTestLoop.Invoke( condition ) )
			{
				if ( clock.Elapsed > StepTimeout )
				{
					var (shown, info) = UiTestLoop.Invoke( () => (string.Join( " | ", Nodes.Where( node => node.Name is { Length: > 0 } ).Select( node => node.Disabled ? node.Name + " (disabled)" : node.Name ).Distinct() ), detail?.Invoke() ?? "no detail") );
					CoreChecks.Check( false, $"{what} (timed out; {info}; showing: {shown[..Math.Min( shown.Length, 3000 )]})" );
				}
				Pump();
			}
			Pump();
		}

		/// <summary>Settles layout and accessibility delivery, running the host's work between frames.</summary>
		public void Pump()
		{
			for ( var index = 0; index < SettleFrames; index++ )
			{
				Action[] actions;
				lock ( _host )
				{
					actions = [.. _host];
					_host.Clear();
				}
				if ( actions.Length > 0 )
					UiTestLoop.Invoke( () =>
					{
						foreach ( var action in actions )
							action();
					} );
				UiTestLoop.PumpFrames( Window, 1 );
				Thread.Sleep( 10 );
			}
		}

		/// <summary>Closes the window, which shuts its application down.</summary>
		public void Close()
		{
			UiTestLoop.Invoke( Window.RequestClose );
			Pump();
		}
	}
}
