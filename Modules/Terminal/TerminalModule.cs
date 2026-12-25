using System.Text.Json;
using Lokn.Core;

namespace Lokn.Modules.Terminal;

/// <summary>Contributes terminal panels that run any shell or console program in a Windows pseudoconsole, and lets other modules open one for a command.</summary>
public sealed class TerminalModule : ILoknModule, ITerminalLauncher
{
	/// <summary>Defines the command line new terminals run; blank picks the first installed of PowerShell, Windows PowerShell and Command Prompt, or elsewhere
	/// the login shell.</summary>
	internal static readonly Setting<string> Shell = new(
		"terminal.shell",
		"Shell",
		OperatingSystem.IsWindows() ? "The command new terminals run, such as pwsh or wsl. Blank picks one."
			: OperatingSystem.IsMacOS() ? "The command new terminals run, such as zsh -l or fish -l. Blank starts your login shell, as Terminal does."
			: "The command new terminals run, such as bash or zsh. Blank uses your login shell.",
		defaultValue: "",
		category: "Terminal" );

	/// <summary>Defines the language an agent's command runs in when it names none: PowerShell on Windows, Bash elsewhere, where it is always installed.</summary>
	private static readonly string DefaultSnippetShell = OperatingSystem.IsWindows() ? "powershell" : "bash";

	/// <summary>Defines the languages an agent's command may name, the default first; the Command Prompt exists only on Windows.</summary>
	private static readonly string SnippetShells = OperatingSystem.IsWindows() ? """["powershell", "bash", "cmd"]""" : """["bash", "powershell"]""";

	/// <summary>Defines the ways of opening a console window outside Loom that agents should not use, in the system's own terms.</summary>
	private static readonly string ConsoleWindows = OperatingSystem.IsWindows() ? "start, Start-Process, cmd /c start, wt, a new PowerShell window"
		: OperatingSystem.IsMacOS() ? "open -a Terminal, osascript, a new Terminal window" : "x-terminal-emulator, a new terminal window";

	/// <summary>Defines the terminal text size.</summary>
	internal static readonly Setting<int> FontSize = new(
		"terminal.font-size",
		"Font size",
		"Text size in terminals.",
		defaultValue: 13,
		category: "Terminal",
		isValid: value => value is >= 8 and <= 32 ) { Unit = "px", Minimum = 8, Maximum = 32 };

	/// <summary>Defines how many scrolled-off lines each terminal keeps.</summary>
	internal static readonly Setting<int> Scrollback = new(
		"terminal.scrollback",
		"Scrollback",
		"Lines kept above the screen.",
		defaultValue: 10000,
		category: "Terminal",
		isValid: value => value is >= 0 and <= 100000 ) { Unit = "lines", Step = 1000, Minimum = 0, Maximum = 100000 };

	/// <summary>Stores the application after startup, where launched terminals open.</summary>
	private LoknApplication? _app;

	/// <summary>Gets the open terminal panels, oldest first, which an agent's next launch may reuse.</summary>
	internal List<TerminalContent> Terminals { get; } = [];

	/// <summary>Gets the feature's stable module identifier.</summary>
	public string Id => "terminal";

	/// <summary>Gets the feature's display name.</summary>
	public string Title => "Terminal";

	/// <summary>Registers the settings, the terminal panel, the launcher, the terminal a new task can start with, the agents' tool that opens one, the
	/// route that opens one in a folder, and one command per installed shell.</summary>
	public void Register( ModuleBuilder builder )
	{
		builder
			.Service<ITerminalLauncher>( this )
			.Setting( Shell )
			.Setting( FontSize )
			.Setting( Scrollback )
			.Panel( "shell", "Terminal", context => new TerminalContent( context, this ), "\uE756", onHost: true )
			// Notifications from a terminal panel show its icon; without the Notifications module this is unused.
			.Contribute( NotificationKind.Point, new NotificationKind( "terminal", "\uE756" ) )
			.Contribute( TaskStarter.Point, new TaskStarter( "Terminal", "\uE756", 10, app => app.Panels.Open( "terminal.shell" ) ) )
			.Tool( "open",
				$"Opens a terminal panel in Loom beside your conversation, where the user sees it and can type, optionally running a command that keeps running there: a dev server, a watcher, an interactive program, or a shell for the user. A terminal you opened before that has nothing running, its command done and nothing typed in it, is reused instead of opening another. Use it instead of starting a console window ({ConsoleWindows}). For a command whose output you need, use your own shell tool; you cannot read this panel's output.",
				$$"""
				{
					"type": "object",
					"properties": {
						"command": { "type": "string", "description": "Commands to run in the terminal, which stays open after them. Omit for a plain shell." },
						"shell": { "type": "string", "enum": {{SnippetShells}}, "description": "The language of the command; defaults to {{DefaultSnippetShell}}. Without a command the panel runs the user's Terminal shell setting." },
						"cwd": { "type": "string", "description": "An absolute folder on this PC to start in; defaults to the conversation's project folder." }
					},
					"additionalProperties": false
				}
				""",
				OpenForAgent )
			// lokn://terminal/open?cwd=%2Ftmp opens the host's shell in a folder of the host of the panel the link came from, such as the file tree's.
			.Route( "open", request => Open( request.App, request.Query( "cwd" ), request.SourcePanelId ) );

		foreach ( var profile in ShellProfile.Detect() )
		{
			var id = "new-" + profile.Name.ToLowerInvariant().Replace( ' ', '-' );
			builder.Command( id, $"Terminal: new {profile.Name}", context => context.App.Panels.Open( "terminal.shell", input: profile ) );
		}
	}

	/// <summary>Keeps the application so launched terminals can open.</summary>
	public void Start( ModuleContext context ) => _app = context.App;

	/// <summary>Opens a terminal panel running a command line on this PC, such as Omp's sign-in, whichever host is current.</summary>
	/// <remarks>A device that only shows paired hosts (<see cref="LoknApplication.IsClientOnly"/>) runs nothing of its own, so it reports that instead.</remarks>
	public void Run( string title, string commandLine )
	{
		var app = _app ?? throw new InvalidOperationException( "The Terminal module has not started." );
		if ( app.IsClientOnly )
		{
			app.ReportError( "Terminal", new InvalidOperationException( $"{title} runs on a computer: open Loom there to run it." ) );
			return;
		}

		app.Panels.Open( "terminal.shell", input: new ShellProfile( title, commandLine ), hostId: LoknHost.LocalId );
	}

	/// <summary>Reports whether the language names a shell family that runs here. On Windows every family does, since Bash snippets fall back to PowerShell;
	/// elsewhere Bash always does, PowerShell when it is installed, and the Command Prompt never. A device that only shows paired hosts runs none.</summary>
	public bool CanRunSnippet( string language ) => _app is not { IsClientOnly: true } && ShellSnippet.FindKind( language ) is { } kind
		&& (OperatingSystem.IsWindows() || kind == ShellKind.Bash || (kind == ShellKind.PowerShell && ShellProfile.FindPowerShell() is not null));

	/// <summary>Opens a terminal on this PC beside the active panel that runs the snippet and stays open.</summary>
	/// <remarks>The snippet's script and shell paths are this PC's, so it runs here whichever host is current, as <see cref="Run"/> does; a device that
	/// only shows paired hosts offers no snippet to run (<see cref="CanRunSnippet"/>).</remarks>
	public void RunSnippet( string code, string language )
	{
		var app = _app ?? throw new InvalidOperationException( "The Terminal module has not started." );
		if ( !app.IsClientOnly && ShellSnippet.Build( code, language ) is { } profile )
			app.Panels.Open( "terminal.shell", input: profile, hostId: LoknHost.LocalId );
		else
			app.ReportError( "Terminal", new InvalidOperationException( $"No installed shell runs {language} code." ) );
	}

	/// <summary>Opens a terminal running the host's shell in a folder, beside the panel the link came from and on its host, else on the current host,
	/// and brings it forward.</summary>
	/// <param name="app">The application.</param>
	/// <param name="directory">The folder to start in, a full path on that host; the panel falls back to its usual folders when it is null or missing.</param>
	/// <param name="sourcePanelId">The panel the link came from, or null.</param>
	private static void Open( LoknApplication app, string? directory, Guid? sourcePanelId )
	{
		var launch = new TerminalLaunch( null, directory, null, HasCommand: false );
		var id = sourcePanelId is { } source ? app.Panels.OpenBeside( "terminal.shell", source, launch ) : app.Panels.Open( "terminal.shell", input: launch );
		app.Panels.Activate( id );
	}

	/// <summary>Runs an agent's launch on this PC: in a terminal its conversation opened before that is free, else in a new one beside its conversation
	/// when a panel of this window shows it.</summary>
	/// <remarks>The daemon has no window to show panels in, so a chat it runs gets an error rather than a terminal nobody sees.</remarks>
	private AgentToolResult OpenForAgent( AgentToolContext context, JsonElement arguments )
	{
		var app = context.App;
		if ( app.IsHost )
			return AgentToolResult.Error( "Terminal panels need a Loom window, and this chat runs in the background service. Use your own shell tool." );

		var command = ReadString( arguments, "command" );
		var shell = ReadString( arguments, "shell" ) ?? DefaultSnippetShell;
		ShellProfile profile;
		if ( command is null )
			profile = ShellProfile.Resolve( app.Settings.Get( Shell ) );
		else if ( ShellSnippet.Build( command, shell ) is { } snippet )
			profile = snippet;
		else
			return AgentToolResult.Error( $"No installed shell runs {shell} commands." );

		var panels = app.Panels;
		Guid? owner = context.Caller is { } caller && panels.ResolvePanelId( caller ) is var callerId && panels.Panels.Any( panel => panel.Id == callerId ) ? callerId : null;
		var launch = new TerminalLaunch( profile, ReadString( arguments, "cwd" ), owner, command is not null );
		var what = command is null ? $"a {profile.Name} shell" : $"\"{profile.Name}\"";
		if ( owner is { } chat && FindFree( panels, chat ) is { } free )
		{
			free.Relaunch( launch );
			return new( $"Reused terminal panel {free.PanelId.ToString( "N" )[..8]}, which had nothing running, for {what}. The user sees it; its output does not come back to you." );
		}

		var opened = owner is { } beside
			? panels.OpenBeside( "terminal.shell", beside, launch, LoknHost.LocalId )
			: panels.Open( "terminal.shell", null, launch, LoknHost.LocalId );
		return new( $"Opened terminal panel {opened.ToString( "N" )[..8]} running {what}{( owner is null ? "" : " beside your conversation" )}. The user sees it; its output does not come back to you." );
	}

	/// <summary>Finds the newest free terminal a conversation opened that is on screen, or waits to appear beside it.</summary>
	/// <remarks>A terminal hidden otherwise, such as by a workspace switch, is left alone: the new launch would run where nobody sees it.</remarks>
	private TerminalContent? FindFree( PanelWorkspace panels, Guid chat ) =>
		Terminals.LastOrDefault( terminal => terminal.IsFree && terminal.Owner is { } owner && panels.ResolvePanelId( owner ) == chat
			&& (panels.IsShown( terminal.PanelId ) || panels.GetWaitingBeside( terminal.PanelId ) == chat) );

	/// <summary>Reads a non-blank string argument, or null.</summary>
	private static string? ReadString( JsonElement arguments, string name ) =>
		arguments.TryGetProperty( name, out var value ) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace( text ) ? text : null;
}
