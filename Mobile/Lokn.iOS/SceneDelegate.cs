using Foundation;
using Lokn.Core;
using UIKit;

namespace Lokn.iOS;

/// <summary>Opens the app's window on its scene: one Goo view across the screen, drawing Loom's phone shell.</summary>
[Register( "SceneDelegate" )]
public sealed class SceneDelegate : UIResponder, IUIWindowSceneDelegate
{
	/// <summary>Holds the Goo view once the scene connected.</summary>
	private GooView? _view;

	/// <summary>Gets or sets the scene's window; UIKit reads it through the <c>window</c> selector.</summary>
	[Export( "window" )]
	public UIWindow? Window { get; set; }

	/// <summary>Holds the application once the scene connected.</summary>
	private LoknApplication? _app;

	/// <summary>Starts Loom and shows it once the scene connects.</summary>
	/// <param name="scene">The connecting scene.</param>
	/// <param name="session">Its session.</param>
	/// <param name="connectionOptions">Its connection options.</param>
	[Export( "scene:willConnectToSession:options:" )]
	public void WillConnect( UIScene scene, UISceneSession session, UISceneConnectionOptions connectionOptions )
	{
		if ( scene is not UIWindowScene windowScene )
			return;

		var app = _app = PhoneApp.Create();
		var shell = new PhoneShellView( app );
		var window = new Goo.Window
		{
			// Goo names an untitled window after its process, which iOS cannot read.
			Title = "Loom",
			Background = Theme.Current.Canvas,
			Foreground = Theme.Current.Text,
			Root = shell,
		};
		var view = _view = new GooView( window );
		view.MetricsChanged += shell.UpdateMetrics;
		view.KeyboardOverlapChanged += shell.UpdateKeyboard;
		PhoneApp.Start( app, window );
		// From here on a panel a module shows slides in, such as one a launch link opens below.
		shell.FollowPanels();
		var controller = new UIViewController();
		// The stage slides the Goo view as panels are pushed and popped; the shell asks it to.
		var stage = new PhoneStage( view );
		controller.View = stage;
		shell.Stage = stage;
		Window = new UIWindow( windowScene ) { RootViewController = controller };
		Window.MakeKeyAndVisible();
		OpenLinks( connectionOptions.UrlContexts );
		// LOKN_OPEN, as scripts/ios.ps1 -Open sets it, follows a Loom link at launch as if the user had opened it.
		if ( Environment.GetEnvironmentVariable( "LOKN_OPEN" ) is { Length: > 0 } open && Uri.TryCreate( open, UriKind.Absolute, out var openUri ) )
			app.OpenLink( openUri );
	}

	/// <summary>Follows the <c>loom://</c> links iOS hands the running app, such as a pairing code the Camera app scanned.</summary>
	/// <param name="scene">The scene.</param>
	/// <param name="urlContexts">The links.</param>
	[Export( "scene:openURLContexts:" )]
	public void OpenUrlContexts( UIScene scene, NSSet<UIOpenUrlContext> urlContexts ) => OpenLinks( urlContexts );

	/// <summary>Follows links as Loom does: a pairing link pairs with its host.</summary>
	private void OpenLinks( NSSet<UIOpenUrlContext>? contexts )
	{
		if ( _app is not { } app || contexts is null )
			return;

		foreach ( var context in contexts )
		{
			if ( context.Url.AbsoluteString is { } link && Uri.TryCreate( link, UriKind.Absolute, out var uri ) )
				app.OpenLink( uri );
		}
	}

	/// <summary>Closes the Goo window as the scene goes away, which shuts Loom down with its shell.</summary>
	/// <param name="scene">The scene.</param>
	[Export( "sceneDidDisconnect:" )]
	public void DidDisconnect( UIScene scene ) => _view?.Close();

	/// <summary>Saves the open panels and stops drawing while the app is in the background, where iOS forbids GPU work and may end the app without
	/// warning.</summary>
	/// <param name="scene">The scene.</param>
	[Export( "sceneDidEnterBackground:" )]
	public void DidEnterBackground( UIScene scene )
	{
		_app?.Panels.SaveLayout( PanelWorkspace.DefaultLayoutPath );
		GooView.SuspendAll();
	}

	/// <summary>Draws again as the app comes back.</summary>
	/// <param name="scene">The scene.</param>
	[Export( "sceneWillEnterForeground:" )]
	public void WillEnterForeground( UIScene scene ) => GooView.ResumeAll();
}
