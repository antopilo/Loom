using System.Reflection;
using System.Text.Json;
using Goo;
using Goo.Embedding;
using Lokn.Core;
using Theme = Lokn.Core.Theme;
using Lokn.Modules;

namespace Lokn.Tests;

/// <summary>Exercises the real Goo window, retained docking views, input routing, and palette.</summary>
internal static class NativeChecks
{
	/// <summary>Defines the native test client width in logical pixels.</summary>
	private const int WindowWidth = 1200;

	/// <summary>Defines the native test client height in logical pixels.</summary>
	private const int WindowHeight = 800;

	/// <summary>Defines the test pump frame count per stable UI action.</summary>
	private const int SettleFrames = 16;

	/// <summary>Runs UI integration checks on the calling thread's native Goo window.</summary>
	internal static void Run( string[] args )
	{
		var app = new LoknApplication();
		app.Load( new ShellModule() );
		app.Load( new WelcomeModule() );
		var state = new RetainedState();
		var commandThread = 0;
		var continuationThread = 0;
		app.Load( new FixtureModule( "native", builder => builder.Panel( "editor", "Fixture", _ => new RetainedContent( state ) )
			.Panel( "broken-render", "Broken renderer", _ => new BrokenContent() )
			.Panel( "broken-factory", "Broken factory", _ => throw new InvalidOperationException( "factory failed" ) )
			.CommandAsync( "async", "Async UI command", async context =>
			{
				commandThread = Environment.CurrentManagedThreadId;
				await Task.Delay( 20, context.Lifetime );
				continuationThread = Environment.CurrentManagedThreadId;
				context.App.Panels.Open( "welcome.home" );
			}, new( Key.U, KeyModifiers.Primary ) ) ) );
		var panel = app.Panels.Open( "native.editor" );
		var shell = new ShellView( app ) { AppliesNativeWindowHooks = false };
		var semantics = new SemanticAdapter();
		var window = new Window
		{
			Title = "Lokn integration checks",
			Size = new( WindowWidth, WindowHeight ),
			Decorated = false,
			Backdrop = WindowBackdrop.Mica,
			Background = Theme.Current.Canvas,
			Foreground = Theme.Current.Text,
			Root = shell,
		};
		AccessibilityHost.SetAdapter( window, semantics );
		app.BindDispatcher( action => Application.Post( action ) );
		app.Commands.BindDispatcher( operation => Application.InvokeAsync( operation ) );
		var startupPosts = 0;
		app.Load( new FixtureModule( "startup-post", _ => { }, context => context.Post( () => startupPosts++ ) ) );
		UiTestLoop.Run( window, ui =>
		{
			Pump( window );
			if ( !args.Contains( "--settings-only" ) )
				CheckTitlebarActions( window, shell, app, semantics );
			CoreChecks.Check( startupPosts == 1, "Module startup work posted before Open reaches the UI thread." );
			CoreChecks.Check( ui.OnUi( () => state.MountCount == 1 && state.Input.IsMounted ), "Feature Cell mounts once." );
			ui.OnUi( () =>
			{
				state.Input.Focus();
				PlatformInput.For( window ).CommitText( "retained through docking" );
			} );
			PumpUntil( window, semantics, () => state.Text.Value == "retained through docking", "Native text input reaches the feature." );

			if ( args.Contains( "--settings-only" ) )
			{
				var preview = ui.OnUi( () => app.Panels.Open( "welcome.home" ) );
				Pump( window );
				CheckPanelCapture( window, app, preview );
				var settingsCaptureIndex = Array.IndexOf( args, "--capture" );
				var settingsCapture = settingsCaptureIndex >= 0 && settingsCaptureIndex + 1 < args.Length ? args[settingsCaptureIndex + 1] : null;
				SettingsUiChecks.Run( window, shell, app, state, semantics, preview, settingsCapture );
				return;
			}

			var right = ui.OnUi( () =>
			{
				var paneId = app.Panels.SplitActive( SplitAxis.Horizontal );
				app.Panels.Move( panel, paneId );
				return paneId;
			} );
			Pump( window );
			CoreChecks.Check( ui.OnUi( () => state.MountCount == 1 && state.UnmountCount == 0 ), "Reparent-free docking retains nested Cell identity." );
			CoreChecks.Check( ui.OnUi( () => state.Text.Value == "retained through docking" && state.Input.IsMounted ), "Docking retains editor state and handles." );
			var other = ui.OnUi( () => app.Panels.Open( "welcome.home" ) );
			Pump( window );
			ui.OnUi( () => app.Panels.Activate( panel ) );
			Pump( window );
			CoreChecks.Check( state.MountCount == 1, "All open panels remain visible and mounted." );

			var workspaceHandle = (ElementHandle)typeof( ShellView )
				.GetField( "_workspaceHandle", BindingFlags.Instance | BindingFlags.NonPublic )!
				.GetValue( shell )!;
			var (workspace, split) = ui.OnUi( () => (workspaceHandle.BorderBox, (DockSplit)app.Panels.Root) );
			var geometry = DockGeometry.Build( ui.OnUi( () => app.Panels.Root ), new( workspace.Width, workspace.Height ) );
			var divider = geometry.Dividers[split.Id];
			var dividerX = workspace.X + divider.X + divider.Width / 2;
			var dividerY = workspace.Y + divider.Y + divider.Height / 2;
			// A drag targets no focusable node, so the window first takes native input again if it lost the system focus.
			ui.OnUi( () => UiInput.Activate( window ) );
			PointerPress( window, dividerX, dividerY );
			PointerMove( window, dividerX + 80, dividerY );
			PointerRelease( window, dividerX + 80, dividerY );
			PumpUntil( window, semantics, () => ((DockSplit)app.Panels.Root).Ratio > split.Ratio, "Pointer-captured divider drag updates the native workspace." );

			geometry = DockGeometry.Build( ui.OnUi( () => app.Panels.Root ), new( workspace.Width, workspace.Height ) );
			var source = geometry.Panes[right];
			var targetPane = ui.OnUi( () => app.Panels.Panes.First( pane => pane.Id != right ) );
			var target = geometry.Panes[targetPane.Id];
			var sourceGrip = DockGeometry.ComputeGrip( source );
			var sourceX = workspace.X + sourceGrip.X + sourceGrip.Width / 2;
			var sourceY = workspace.Y + sourceGrip.Y + sourceGrip.Height / 2;
			var targetX = workspace.X + target.X + target.Width / 2;
			var targetY = workspace.Y + target.Y + 24;
			ui.OnUi( () => UiInput.Activate( window ) );
			PointerPress( window, sourceX, sourceY );
			PointerMove( window, sourceX + 20, sourceY + 20 );
			Pump( window );
			PointerMove( window, targetX, targetY );
			Pump( window );
			PointerRelease( window, targetX, targetY );
			PumpUntil( window, semantics, () => app.Panels.Panes.Count == 3, "Native pane-grip drag docks at a target panel edge." );
			CoreChecks.Check( state.MountCount == 1, "Pointer docking preserves the nested feature Cell." );

			geometry = DockGeometry.Build( ui.OnUi( () => app.Panels.Root ), new( workspace.Width, workspace.Height ) );
			var (swapSourceId, swapTarget) = ui.OnUi( () =>
			{
				var activeId = app.Panels.ActivePaneId;
				return (activeId, app.Panels.Panes.First( pane => pane.Id != activeId && pane.PanelId is not null ));
			} );
			var swapSourceBounds = DockGeometry.ComputeGrip( geometry.Panes[swapSourceId] );
			var swapTargetBounds = geometry.Panes[swapTarget.Id];
			var swapSourceX = workspace.X + swapSourceBounds.X + swapSourceBounds.Width / 2;
			var swapSourceY = workspace.Y + swapSourceBounds.Y + swapSourceBounds.Height / 2;
			var swapTargetX = workspace.X + swapTargetBounds.X + swapTargetBounds.Width / 2;
			var swapTargetY = workspace.Y + swapTargetBounds.Y + swapTargetBounds.Height / 2;
			ui.OnUi( () => UiInput.Activate( window ) );
			PointerPress( window, swapSourceX, swapSourceY );
			PointerMove( window, swapSourceX + 20, swapSourceY + 20 );
			Pump( window );
			PointerMove( window, swapTargetX, swapTargetY );
			Pump( window );
			PointerRelease( window, swapTargetX, swapTargetY );
			PumpUntil( window, semantics, () => app.Panels.Panes.Single( pane => pane.Id == swapTarget.Id ).PanelId == panel, "Native center drop swaps the dragged pane into its target." );
			ui.OnUi( () =>
			{
				CoreChecks.Check( app.Panels.Panes.Single( pane => pane.Id == swapSourceId ).PanelId == swapTarget.PanelId, "Native center drop preserves the displaced pane." );
				CoreChecks.Check( state.MountCount == 1 && state.Text.Value == "retained through docking", "Swapping retains feature Cells and editor state." );
				CoreChecks.CheckInvariants( app.Panels );
			} );

			geometry = DockGeometry.Build( ui.OnUi( () => app.Panels.Root ), new( workspace.Width, workspace.Height ) );
			var menuPaneId = ui.OnUi( () => app.Panels.Panes.First( pane => pane.Id != app.Panels.ActivePaneId ).Id );
			var grip = DockGeometry.ComputeGrip( geometry.Panes[menuPaneId] );
			var gripX = workspace.X + grip.X + grip.Width / 2;
			var gripY = workspace.Y + grip.Y + grip.Height / 2;
			var menuField = typeof( ShellView ).GetField( "_menuPaneId", BindingFlags.Instance | BindingFlags.NonPublic )!;
			ui.OnUi( () => UiInput.Activate( window ) );
			PointerMove( window, gripX, gripY );
			Pump( window );
			PointerPress( window, gripX, gripY );
			PointerRelease( window, gripX, gripY );
			PumpUntil( window, semantics, () => (Guid?)menuField.GetValue( shell ) == menuPaneId && app.Panels.ActivePaneId == menuPaneId,
				"Clicking a pane grip activates the pane and opens its actions menu." );
			// Goo dismisses a native popup only on real OS input (Window.Host.gs configureHost: a native pointer press calls DismissChildMenus with
			// OutsideInteraction, a native Escape calls popup.Dismiss with Escape); PlatformInput bypasses both, so this check cannot exercise dismissal and
			// closes the menu in code, through the shell's own close.
			ui.OnUi( () => typeof( ShellView ).GetMethod( "ReleasePaneMenu", BindingFlags.Instance | BindingFlags.NonPublic )!.Invoke( shell, null ) );
			PumpUntil( window, semantics, () => menuField.GetValue( shell ) is null, "The pane actions menu closes." );
			ui.OnUi( () => CoreChecks.CheckInvariants( app.Panels ) );

			// Agent tools arrive on a transport thread, as Omp's host_tool_call frames do.
			var toolCall = Task.Run( () => app.Tools.InvokeAsync( "shell_focus_panel", System.Text.Json.JsonDocument.Parse( $$"""{ "panel": "{{panel}}" }""" ).RootElement, null, CancellationToken.None ) );
			while ( !toolCall.IsCompleted )
				Pump( window );
			CoreChecks.Check( toolCall.Result is { IsError: false } && ui.OnUi( () => app.Panels.ActivePanelId ) == panel, $"An agent tool called from another thread runs on the UI thread ({toolCall.Result.Text})." );

			CheckPanelCapture( window, app, panel );

			Shortcut( window, Key.P, (KeyModifiers.Primary | KeyModifiers.Shift) );
			PumpUntil( window, semantics, () => app.NativeSurfacesOccluded, "The command palette hides native child surfaces while it is open." );
			ui.OnUi( () => PlatformInput.For( window ).CommitText( "Open Welcome" ) );
			Pump( window );
			var count = ui.OnUi( () => app.Panels.Panels.Count );
			// The palette's search entry has the focus; the Enter goes to it as typed.
			ui.OnUi( () =>
			{
				PlatformInput.For( window ).KeyPress( Key.Enter, KeyModifiers.None );
				PlatformInput.For( window ).KeyRelease( Key.Enter );
			} );
			PumpUntil( window, semantics, () => app.Panels.Panels.Count == count + 1, "Global palette shortcut, search input, and Enter execute a registered command." );
			CoreChecks.Check( !app.NativeSurfacesOccluded, "Closing the command palette restores native child surfaces." );

			var asyncPanelCount = ui.OnUi( () => app.Panels.Panels.Count );
			Shortcut( window, Key.U, KeyModifiers.Primary );
			PumpUntil( window, semantics, () => app.Panels.Panels.Count == asyncPanelCount + 1, "Async commands can safely open panels after awaiting." );
			CoreChecks.Check( commandThread != 0 && commandThread == continuationThread, "Async global commands resume on the native UI thread." );

			var brokenRender = ui.OnUi( () => app.Panels.Open( "native.broken-render" ) );
			Pump( window );
			CoreChecks.Check( ui.OnUi( () => window.IsOpen ), "A feature renderer failure stays inside its panel." );
			var brokenFactory = ui.OnUi( () =>
			{
				app.Panels.Close( brokenRender );
				return app.Panels.Open( "native.broken-factory" );
			} );
			Pump( window );
			CoreChecks.Check( ui.OnUi( () => app.LastError!.Contains( "factory failed" ) && window.IsOpen ), "A feature factory failure leaves the shell responsive." );
			ui.OnUi( () =>
			{
				app.Panels.Close( brokenFactory );
				app.ClearError();
			} );
			SettingsUiChecks.Run( window, shell, app, state, semantics, other );
			ui.OnUi( () => app.Unload( "native" ) );
			Pump( window );
			CoreChecks.Check( state.UnmountCount == 1, "Module unload unmounts its nested feature exactly once." );
			CoreChecks.Check( ui.OnUi( () => app.Panels.Panels.Any( item => item.Id == other ) ), "Module unload preserves unrelated native panels." );
			// Modules are turned on and off on the Settings panel's Modules tab.
			var manager = ui.OnUi( () => app.Panels.Open( "shell.settings" ) );
			Pump( window );
			ui.OnUi( () => app.Unload( "welcome" ) );
			Pump( window );
			CoreChecks.Check( ui.OnUi( () => app.Panels.Panels.Single().Id == manager ), "Optional feature removal leaves the essential shell and its Settings panel running." );
			ui.OnUi( () => app.Enable( "welcome" ) );
			Pump( window );

			if ( Array.IndexOf( args, "--capture" ) is var captureIndex && captureIndex >= 0 && captureIndex + 1 < args.Length )
			{
				ui.OnUi( () =>
				{
					var pane = app.Panels.SplitActive( SplitAxis.Horizontal );
					app.Panels.Move( manager, pane );
				} );
				Pump( window );
				BuildCapture( window, args[captureIndex + 1], "workspace" );
				var preferences = ui.OnUi( () => app.Panels.Open( "shell.settings" ) );
				Pump( window );
				ui.OnUi( () =>
				{
					var previewGeometry = DockGeometry.Build( app.Panels.Root, new( workspaceHandle.BorderBox.Width, workspaceHandle.BorderBox.Height ) );
					var previewPane = app.Panels.Panes.MaxBy( item => previewGeometry.Panes[item.Id].Width )!;
					app.Panels.Move( preferences, previewPane.Id );
				} );
				Pump( window );
				BuildCapture( window, args[captureIndex + 1], "settings" );
				ui.OnUi( () => app.Panels.Close( preferences ) );
				Pump( window );
				var (tipX, tipY) = ui.OnUi( () => ComputeTitlebarAction( semantics, "Toggle sidebar" ) );
				ui.OnUi( () => UiInput.Activate( window ) );
				PointerMove( window, tipX, tipY );
				Pump( window );
				BuildCapture( window, args[captureIndex + 1], "titlebar-tooltip" );
				PointerMove( window, ui.OnUi( () => window.Size.Width / 2 ), TitleBar.BarHeight );
				Pump( window );
				Shortcut( window, Key.K, KeyModifiers.Primary );
				PumpUntil( window, semantics, () => app.NativeSurfacesOccluded, "Ctrl+K opens the command palette for its capture." );
				BuildCapture( window, args[captureIndex + 1], "palette" );
			}
		} );
		CoreChecks.Check( !window.IsOpen && app.Modules.Count == 0, "Window shutdown stops every module." );
		Console.WriteLine( "PASS native rendering, retained Cell state, pane swaps, pointer resizing, pointer docking, palette routing, module unload, and shutdown." );
	}

	/// <summary>Checks the titlebar's icons, found by their accessible names, the split shortcuts, and reclaimed toolbar space.</summary>
	private static void CheckTitlebarActions( Window window, ShellView shell, LoknApplication app, SemanticAdapter semantics )
	{
		var (active, paneCount, handle, isSidebarShown) = UiTestLoop.Invoke( () =>
		(
			app.Panels.ActivePanelId,
			app.Panels.Panes.Count,
			(ElementHandle)typeof( ShellView )
				.GetField( "_workspaceHandle", BindingFlags.Instance | BindingFlags.NonPublic )!
				.GetValue( shell )!,
			app.Settings.Get( ShellSettings.ShowSidebar )
		) );
		// The shown sidebar's top row is the titlebar, so the workspace reaches the window's top; with the sidebar hidden the bar spans the window.
		CoreChecks.Check( UiTestLoop.Invoke( () => handle.BorderBox.Y ) == (isSidebarShown ? 0 : TitleBar.BarHeight), "The workspace starts right below the titlebar, or at the top while the sidebar holds it." );


		ClickTitlebarAction( window, semantics, "Toggle sidebar" );
		PumpUntil( window, semantics, () => app.Settings.Get( ShellSettings.ShowSidebar ) != isSidebarShown, "The titlebar sidebar icon shows or hides the sidebar." );
		if ( !UiTestLoop.Invoke( () => app.Settings.Get( ShellSettings.ShowSidebar ) ) )
			CheckSidebarPeek( window, shell, semantics );
		ClickTitlebarAction( window, semantics, "Toggle sidebar" );
		PumpUntil( window, semantics, () => app.Settings.Get( ShellSettings.ShowSidebar ) == isSidebarShown, "The titlebar sidebar icon toggles back." );

		ClickTitlebarAction( window, semantics, "Loom menu" );
		UiInput.Click( window, () => semantics.Tree?.Root is { } root
			? Flatten( root ).SingleOrDefault( node => node.Role == AccessibilityRole.MenuItem && node.Name == "Settings" )
			: null, () => Pump( window ), "The Loom menu's Settings" );
		PumpUntil( window, semantics, () => app.Popups.Top?.TypeId == "shell.settings",
			"The Loom menu's Settings opens the Settings window." );
		UiTestLoop.Invoke( () => app.Popups.Close( app.Popups.Top! ) );
		Pump( window );

		Shortcut( window, Key.BackSlash, KeyModifiers.Primary );
		PumpUntil( window, semantics, () => app.Panels.Panes.Count == paneCount + 1, "The split-right shortcut creates a pane." );
		UiTestLoop.Invoke( () => app.Panels.CloseActive() );
		Pump( window );
		Shortcut( window, Key.BackSlash, (KeyModifiers.Primary | KeyModifiers.Shift) );
		PumpUntil( window, semantics, () => app.Panels.Panes.Count == paneCount + 1, "The split-down shortcut creates a pane." );
		UiTestLoop.Invoke( () => app.Panels.CloseActive() );
		Pump( window );
		if ( active is { } panel )
			UiTestLoop.Invoke( () => app.Panels.Activate( panel ) );

		PointerMove( window, UiTestLoop.Invoke( () => window.Size.Width / 2 ), TitleBar.BarHeight );
		Pump( window );
		CoreChecks.Check( UiTestLoop.Invoke( () => window.State ) == WindowState.Normal, "Workspace titlebar icons leave native window state unchanged." );
	}

	/// <summary>Captures one mounted panel through the shell tool and checks that it saves an image without opening another panel.</summary>
	private static void CheckPanelCapture( Window window, LoknApplication app, Guid panel )
	{
		var panelCount = app.Panels.Panels.Count;
		var captureCall = Task.Run( () => app.Tools.InvokeAsync( "shell_capture_panel", JsonDocument.Parse( $$"""{ "panel": "{{panel}}" }""" ).RootElement, null, CancellationToken.None ) );
		while ( !captureCall.IsCompleted )
			Pump( window );
		var captureResult = captureCall.Result;
		CoreChecks.Check( !captureResult.IsError, $"The shell captures a mounted panel ({captureResult.Text})." );
		var capture = JsonDocument.Parse( captureResult.Text ).RootElement;
		var capturePath = capture.GetProperty( "path" ).GetString()!;
		try
		{
			using var image = ImageSource.FromBytes( File.ReadAllBytes( capturePath ) );
			CoreChecks.Check( image.Width > 0 && image.Height > 0 && capture.GetProperty( "streamOpened" ).ValueKind == JsonValueKind.False
				&& app.Panels.Panels.Count == panelCount, "A shell panel capture saves a readable image without opening another panel." );
		}
		finally
		{
			File.Delete( capturePath );
		}
	}

	/// <summary>Finds the center of the titlebar button with the accessible name, in layout coordinates.</summary>
	private static (double X, double Y) ComputeTitlebarAction( SemanticAdapter semantics, string name )
	{
		var node = Flatten( semantics.Tree!.Root! ).Single( node => node.Role == AccessibilityRole.Button && node.Name == name && node.Bounds.Y < TitleBar.BarHeight );
		var bounds = node.VisibleBounds ?? node.Bounds;
		return (bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
	}

	/// <summary>Clicks a titlebar icon, found by its accessible name, through native pointer input after focusing it in code (<see cref="UiInput"/>).</summary>
	private static void ClickTitlebarAction( Window window, SemanticAdapter semantics, string name ) =>
		UiInput.Click( window, () => semantics.Tree?.Root is { } root
			? Flatten( root ).SingleOrDefault( node => node.Role == AccessibilityRole.Button && node.Name == name && node.Bounds.Y < TitleBar.BarHeight )
			: null, () => Pump( window ), $"The titlebar's {name} icon" );

	/// <summary>Presses and releases a window shortcut through native input, after letting the window take native input again if it lost the system focus.</summary>
	private static void Shortcut( Window window, Key key, KeyModifiers modifiers )
	{
		UiTestLoop.Invoke( () =>
		{
			UiInput.Activate( window );
			PlatformInput.For( window ).KeyPress( key, modifiers );
			PlatformInput.For( window ).KeyRelease( key );
		} );
	}

	/// <summary>Pumps until the state an action changes holds, failing with what was expected and what shows after 20 seconds.</summary>
	private static void PumpUntil( Window window, SemanticAdapter semantics, Func<bool> predicate, string what )
	{
		var timer = System.Diagnostics.Stopwatch.StartNew();
		while ( !UiTestLoop.Invoke( predicate ) )
		{
			if ( timer.Elapsed > TimeSpan.FromSeconds( 20 ) )
			{
				var shown = UiTestLoop.Invoke( () => semantics.Tree?.Root is { } root
					? string.Join( " | ", Flatten( root ).Select( node => node.Name ).Where( name => name is { Length: > 0 } ).Distinct() )
					: "no accessibility tree" );
				CoreChecks.Check( false, $"{what} (timed out; focused: {UiTestLoop.Invoke( () => window.IsFocused )}; showing: {shown[..Math.Min( shown.Length, 3000 )]})" );
			}
			Pump( window );
		}
		Pump( window );
	}

	/// <summary>Checks the hidden sidebar's peek: resting at the window's left edge floats it out over the workspace, and leaving it sends it back.</summary>
	private static void CheckSidebarPeek( Window window, ShellView shell, SemanticAdapter semantics )
	{
		var peeking = typeof( ShellView ).GetField( "_isPeeking", BindingFlags.Instance | BindingFlags.NonPublic )!;
		bool IsPeeking() => (bool)peeking.GetValue( shell )!;
		bool IsFloating() => semantics.Tree?.Root is { } root
			&& Flatten( root ).Any( node => node.Name == "Sidebar" && node.Bounds.X > 0 && node.Bounds.Y > TitleBar.BarHeight );
		var (width, height) = UiTestLoop.Invoke( () => (window.Size.Width, window.Size.Height) );
		var middle = height / 2;
		PointerMove( window, width / 2, middle );
		Pump( window );
		PointerMove( window, 2, middle );
		PumpUntil( window, semantics, () => IsPeeking() && IsFloating(), "Resting the pointer at the window's left edge floats the hidden sidebar out over the workspace." );
		PointerMove( window, 40, middle );
		Pump( window );
		CoreChecks.Check( UiTestLoop.Invoke( IsPeeking ), "Moving from the edge onto the floating sidebar keeps it out." );
		PointerMove( window, width - 40, middle );
		PumpUntil( window, semantics, () => !IsPeeking() && !IsFloating(), "Leaving the floating sidebar sends it back." );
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

	/// <summary>Processes a bounded sequence of real native frames.</summary>
	private static void Pump( Window window ) => UiTestLoop.PumpFrames( window, SettleFrames );

	/// <summary>Presses the primary mouse button in window layout coordinates.</summary>
	private static void PointerPress( Window window, double x, double y ) =>
		UiTestLoop.Invoke( () => PlatformInput.For( window ).PointerPress( 1, PointerDevice.Mouse, x * window.UiScale, y * window.UiScale, PointerButton.Primary, KeyModifiers.None, 0.0f ) );

	/// <summary>Moves the mouse in window layout coordinates.</summary>
	private static void PointerMove( Window window, double x, double y ) =>
		UiTestLoop.Invoke( () => PlatformInput.For( window ).PointerMove( 1, PointerDevice.Mouse, x * window.UiScale, y * window.UiScale, KeyModifiers.None, 0.0f ) );

	/// <summary>Releases the primary mouse button in window layout coordinates.</summary>
	private static void PointerRelease( Window window, double x, double y ) =>
		UiTestLoop.Invoke( () => PlatformInput.For( window ).PointerRelease( 1, PointerDevice.Mouse, x * window.UiScale, y * window.UiScale, PointerButton.Primary, KeyModifiers.None, 0.0f ) );

	/// <summary>Exports a completed native render for optional visual QA.</summary>
	internal static void BuildCapture( Window window, string directory, string name )
	{
		var capture = UiTestLoop.Invoke( () => window.CaptureAsync() ).GetAwaiter().GetResult();
		CoreChecks.Check( capture is not null, "Native render capture completes." );
		Directory.CreateDirectory( directory );
		File.WriteAllBytes( Path.Combine( directory, $"{name}.rgba" ), capture!.Pixels );
		File.WriteAllText( Path.Combine( directory, $"{name}.json" ), JsonSerializer.Serialize( new
		{
			capture.Width,
			capture.Height
		} ) );
	}
}

/// <summary>Owns native fixture state independently of its view mount.</summary>
internal sealed class RetainedState
{
	/// <summary>Retains the fixture input handle.</summary>
	internal ElementHandle Input { get; } = new();

	/// <summary>Retains fixture text across layout changes.</summary>
	internal State<string> Text { get; } = new( "" );

	/// <summary>Counts native feature mounts.</summary>
	internal int MountCount
	{
		get; set;
	}

	/// <summary>Counts native feature unmounts.</summary>
	internal int UnmountCount
	{
		get; set;
	}
}

/// <summary>Builds a nested feature Cell to test genuine retained Goo identity.</summary>
internal sealed class RetainedContent( RetainedState state ) : PanelContent
{
	/// <summary>Builds a nested mounted view under the stable panel surface.</summary>
	public override Blob Build() => Cell.Mount<RetainedView>( () => new( state ), "editor" );
}

/// <summary>Exposes an editable nested feature view with measurable native mount lifetime.</summary>
internal sealed class RetainedView( RetainedState state ) : Cell
{
	/// <summary>Builds the retained native text entry.</summary>
	protected override Blob Build()
	{
		return new TextEntry
		{
			Handle = state.Input,
			Value = state.Text.Value,
			Height = 40,
			OnChange = value => state.Text.Value = value,
		};
	}

	/// <summary>Records the native feature mount.</summary>
	protected override void Mounted() => state.MountCount++;

	/// <summary>Records the native feature unmount.</summary>
	protected override void Unmounting() => state.UnmountCount++;
}

/// <summary>Provides a failing root renderer to verify panel-local error containment.</summary>
internal sealed class BrokenContent : PanelContent
{
	/// <summary>Throws a feature error during root rendering.</summary>
	public override Blob Build() => throw new InvalidOperationException( "renderer failed" );
}
