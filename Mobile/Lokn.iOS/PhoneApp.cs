using Foundation;
using Lokn.Core;
using Lokn.Modules.Conversations;
using Lokn.Modules.Editor;
using Lokn.Modules.Files;
using Lokn.Modules.Git;
using Lokn.Modules.Markdown;
using Lokn.Modules.Omp;
using Lokn.Modules.Projects;
using Lokn.Modules.Remote;
using Lokn.Modules.Terminal;
using Lokn.Modules.Workspaces;

namespace Lokn.iOS;

/// <summary>Starts Loom in the app's process as the desktop's Program does, without the docking shell: a compact, client-only application that shows
/// the chats of the computers it paired with, its data in the app's Application Support folder, and the modules the phone carries, loaded from a
/// fixed list in dependency order, since iOS loads no code at run time.</summary>
internal static class PhoneApp
{
	/// <summary>Creates the application over the app's own data folder, before anything reads a path.</summary>
	/// <returns>The application, with no module loaded yet.</returns>
	internal static LoknApplication Create()
	{
		var support = NSFileManager.DefaultManager.GetUrls( NSSearchPathDirectory.ApplicationSupportDirectory, NSSearchPathDomain.User )[0].Path
			?? throw new InvalidOperationException( "iOS gave the app no Application Support folder." );
		LoknPaths.UseDataRoot( Path.Combine( support, "Lokn" ) );
		return new LoknApplication( SettingsService.DefaultPath, PanelWorkspace.DefaultLayoutPath, NotificationFeed.DefaultPath, BrowserTabs.DefaultPath )
		{
			IsCompact = true,
			IsClientOnly = true,
			// The chats that run on the paired computers show in a Live Activity.
			LiveActivity = new IosLiveActivity(),
		};
	}

	/// <summary>Connects the application to its window, loads the theme and the modules, restores the panels the phone left open, then reports the
	/// app started.</summary>
	/// <param name="app">The application.</param>
	/// <param name="window">The window the phone shell draws in.</param>
	internal static void Start( LoknApplication app, Goo.Window window )
	{
		app.BindDispatcher( window.Post );
		app.BindWindow( window );
		app.Commands.BindDispatcher( operation => window.InvokeAsync( operation ) );
		app.Tools.BindDispatcher( operation => window.InvokeAsync( operation ) );
		// A view that fails to build shows its error mark; the failure itself reaches the error notice and the console, as on the desktop.
		CellFaults.Faulted += ( view, error ) =>
		{
			Console.Error.WriteLine( $"FAULT {view.Name}: {error}" );
			app.ReportError( view.Name, error );
		};
		ILoknModule[] modules =
		[
			new PhoneShellModule(),
			new ThemeModule(),
			new MarkdownModule(),
			new OmpModule(),
			new WorkspacesModule(),
			new ProjectsModule(),
			new GitModule(),
			new TerminalModule(),
			new FilesModule(),
			new EditorModule(),
			new ConversationsModule(),
			new RemoteModule(),
		];
		foreach ( var module in modules )
		{
			if ( !app.Load( module ) )
				Console.Error.WriteLine( $"Loom could not load {module.Id}: {app.LastError}" );
		}

		app.RestoreWorkspace();
		app.MarkStarted();
	}
}
