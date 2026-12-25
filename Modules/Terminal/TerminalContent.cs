using System.ComponentModel;
using System.Text.Json;
using Goo;
using Lokn.Core;

namespace Lokn.Modules.Terminal;

/// <summary>Runs one shell in a pseudoconsole and shows it as an interactive terminal grid.</summary>
internal sealed partial class TerminalContent : PanelContent
{
	/// <summary>Defines the grid size used until the panel is measured.</summary>
	private const int InitialColumns = 80;

	/// <summary>Defines the grid height used until the panel is measured.</summary>
	private const int InitialRows = 24;

	/// <summary>Stores the panel's guarded dispatch and lifetime.</summary>
	private readonly PanelContext _context;

	/// <summary>Stores the module, whose list of open terminals this one is in while open.</summary>
	private readonly TerminalModule _module;

	/// <summary>Stores the shell this panel runs; an agent's later launch can replace it.</summary>
	private ShellProfile _profile;

	/// <summary>Stores the variables the shell gets on top of the host's, which programs choose 24-bit color and terminal-specific behavior from.</summary>
	private static readonly Dictionary<string, string> ShellVariables = new()
	{
		["COLORTERM"] = "truecolor",
		["TERM_PROGRAM"] = "Lokn",
	};

	/// <summary>Stores the folders the shell may start in, best first: the restored one, then the working folder such as the open project's, when it is on
	/// the panel's host.</summary>
	private string[] _directories;

	/// <summary>Stores the directory the shell starts in: the first of <see cref="_directories"/> that exists, else This PC's user folder, or null for a
	/// paired host's own default.</summary>
	private string? _directory;

	/// <summary>Stores the terminal state the shell's output drives.</summary>
	private readonly TerminalEmulator _terminal;

	/// <summary>Collects output from the reader thread until the UI thread applies it.</summary>
	private readonly System.Text.StringBuilder _pending = new();

	/// <summary>Counts changes to the terminal so the grid rebuilds; the grid reads it.</summary>
	private readonly State<int> _version = new( 0 );

	/// <summary>Stores the running shell, or null before it starts and after it exits.</summary>
	private IWorkspacePty? _session;

	/// <summary>Tracks whether applying output is already queued on the UI thread.</summary>
	private bool _isFlushQueued;

	/// <summary>Tracks whether starting the shell is queued or done for the current run.</summary>
	private bool _isStarted;

	/// <summary>Tracks whether the shell ended and Enter restarts it.</summary>
	private bool _hasExited;

	/// <summary>Counts shell runs, so output and the exit of a shell an agent's launch replaced are dropped.</summary>
	/// <remarks>Read and changed under the <see cref="_pending"/> lock, since output arrives on the reader thread.</remarks>
	private int _run;

	/// <summary>Tracks whether a run starts idle: a plain shell an agent opened, not a command or a shell the user opened.</summary>
	private bool _startsIdle;

	/// <summary>Tracks whether the shell waits at its prompt with nothing typed since: from the start of an idle run, or once the shell marked a
	/// prompt (OSC 133;A); typing makes it busy.</summary>
	private bool _isIdle;

	/// <summary>Gets the panel's identifier.</summary>
	internal Guid PanelId => _context.Id;

	/// <summary>Gets the conversation panel whose agent opened this terminal, or null for one the user opened.</summary>
	internal Guid? Owner
	{
		get;
	}

	/// <summary>Reports whether the terminal is free for its agent's next launch: its program ended, or its shell waits at its prompt with nothing
	/// typed.</summary>
	internal bool IsFree => _hasExited || _isIdle;

	/// <summary>Creates the panel for an explicit shell, a restored one, or the configured default, in the folder an agent asked for, else its restored
	/// folder, else the working folder such as the open project's, else the host user's home folder (<see cref="LoknHost.Home"/>).</summary>
	/// <remarks>A paired host gets nothing of This PC's own: no shell path detected here (<see cref="ShellProfile.ForHost"/>), no shell of another system
	/// (<see cref="Open"/>) and no folder of this disk.</remarks>
	internal TerminalContent( PanelContext context, TerminalModule module )
	{
		_context = context;
		_module = module;
		var restored = ReadRestored( context.RestoredState );
		var launch = context.Input as TerminalLaunch;
		_profile = launch?.Profile
			?? context.Input as ShellProfile
			?? restored.Profile
			?? ShellProfile.Resolve( context.App.Settings.Get( TerminalModule.Shell ), context.Host.IsLocal ? null : context.Host.Platform );
		if ( !context.Host.IsLocal )
			_profile = _profile.ForHost();
		_directories = [.. new[] { launch?.Directory, restored.Directory, context.WorkingFolder }.OfType<string>()];
		_directory = _directories.FirstOrDefault() ?? Home;
		Owner = launch?.Owner ?? restored.Owner;
		_startsIdle = launch is { Owner: not null, HasCommand: false };
		_isIdle = _startsIdle;
		_terminal = new( InitialColumns, InitialRows, context.App.Settings.Get( TerminalModule.Scrollback ) );
		_terminal.Replied += Write;
		_terminal.Copied += text => context.App.Window?.Clipboard.WriteText( text );
		_terminal.Prompted += () => _isIdle = true;
		module.Terminals.Add( this );
	}

	/// <summary>Captures the shell, its last reported directory and the conversation that opened it, so a restart reopens it there.</summary>
	public override JsonElement? CaptureState() =>
		JsonSerializer.SerializeToElement( new SavedTerminal( _profile.Name, _profile.CommandLine, _terminal.WorkingDirectory ?? _directory, Owner ) );

	/// <summary>Ends the shell when the panel closes.</summary>
	public override void Closed()
	{
		_module.Terminals.Remove( this );
		_session?.Dispose();
		_session = null;
	}

	/// <summary>Replaces the shell with an agent's new launch: ends the old one, clears the screen and history, and starts the new one in its folder.</summary>
	/// <remarks>A panel not measured yet starts the new shell when it is, as it would have started the old one.</remarks>
	internal void Relaunch( TerminalLaunch launch )
	{
		lock ( _pending )
		{
			_run++;
			_pending.Clear();
		}

		_session?.Dispose();
		_session = null;
		_profile = launch.Profile ?? _profile;
		_directories = [.. new[] { launch.Directory, _context.WorkingFolder }.OfType<string>()];
		_directory = _directories.FirstOrDefault() ?? Home;
		_startsIdle = !launch.HasCommand;
		_isIdle = _startsIdle;
		_hasExited = false;
		_terminal.Reset();
		_scrollOffset = 0;
		_hasSelection = false;
		if ( _isStarted )
			Start();

		UpdateVersion();
	}

	/// <summary>Starts the shell at the measured grid size, in the first of its folders the workspace has.</summary>
	private void Start()
	{
		_hasExited = false;
		_isIdle = _startsIdle;
		if ( !_context.App.IsCompact )
			_grid.Focus();
		var workspace = _context.Workspace;
		var run = _run;
		FindDirectoryAsync( workspace, _directories, _context.Lifetime ).WhenDone( _context.Post, found =>
		{
			if ( run != _run )
				return;

			_directory = found.IsCompletedSuccessfully && found.Result is { } directory ? directory : Home;
			Open( workspace );
		} );
	}

	/// <summary>Gets the folder a shell starts in when none of its folders exists: the host user's home folder, This PC's or the one a paired host
	/// reported; null on a paired host that did not say, which then starts it in its service's own current folder.</summary>
	private string? Home => _context.Host.Home;

	/// <summary>Opens the shell's pseudoterminal through the workspace, or explains why it could not start.</summary>
	/// <remarks>This PC gets the shell setting's command line as written, since programs such as <c>cmd</c> read their own command line by rules that
	/// splitting it into arguments would not keep; a remote host gets the program and its arguments, split by its system's rules, and its default shell
	/// in place of one of another system (<see cref="ShellProfile.FitTo"/>). The host's system is read here rather than when the panel opened, since a
	/// panel made before the host's first <c>sync</c> took it for Windows; the panel keeps its own profile, so a restart on the right system finds it.</remarks>
	private void Open( IWorkspaceHost workspace )
	{
		var platform = _context.Host.Platform;
		var profile = workspace is LocalWorkspaceHost ? _profile : _profile.FitTo( platform );
		try
		{
			var run = _run;
			Action<string> output = text => QueueOutput( run, text );
			Action<int> exited = code => _context.Post( () =>
			{
				if ( run == _run )
					UpdateExited( code );
			} );
			if ( workspace is LocalWorkspaceHost local )
				_session = local.OpenPty( profile.CommandLine, _directory, _terminal.Columns, _terminal.Rows, ShellVariables, output, exited );
			else
			{
				var (file, arguments) = profile.Split( platform );
				_session = workspace.OpenPty( file, arguments, _directory, _terminal.Columns, _terminal.Rows, ShellVariables, output, exited );
			}
		}
		catch ( Exception error ) when ( error is Win32Exception or System.Runtime.InteropServices.COMException )
		{
			_hasExited = true;
			_terminal.Feed( $"\x1b[0m\x1b[31mCould not start {profile.CommandLine}: {error.Message}\x1b[0m\r\nChange the Terminal shell setting, then press Enter to try again.\r\n" );
			UpdateVersion();
		}
	}

	/// <summary>Finds the first folder the workspace has, or null when it has none of them.</summary>
	private static async Task<string?> FindDirectoryAsync( IWorkspaceHost workspace, IReadOnlyList<string> directories, CancellationToken cancellationToken )
	{
		foreach ( var directory in directories )
		{
			try
			{
				if ( await workspace.DirectoryExistsAsync( directory, cancellationToken ).ConfigureAwait( false ) )
					return directory;
			}
			catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException or ArgumentException )
			{
				// A folder that cannot be checked is passed over, as a missing one is.
			}
		}
		return null;
	}

	/// <summary>Collects output of the current run on the reader thread and queues one UI-thread apply for a burst; a replaced shell's output is dropped.</summary>
	private void QueueOutput( int run, string text )
	{
		lock ( _pending )
		{
			if ( run != _run )
				return;

			_pending.Append( text );
			if ( _isFlushQueued )
				return;

			_isFlushQueued = true;
		}

		if ( !_context.Post( ApplyOutput ) )
		{
			lock ( _pending )
				_isFlushQueued = false;
		}
	}

	/// <summary>Feeds queued output to the terminal, keeping a scrolled-back view on the same lines.</summary>
	private void ApplyOutput()
	{
		string text;
		lock ( _pending )
		{
			text = _pending.ToString();
			_pending.Clear();
			_isFlushQueued = false;
		}

		var firstLine = _terminal.FirstScreenLine;
		_terminal.Feed( text );
		if ( _scrollOffset > 0 )
			_scrollOffset = (int)Math.Clamp( _scrollOffset + _terminal.FirstScreenLine - firstLine, 0, _terminal.History.Count );

		UpdateVersion();
		UpdateInputArea();
	}

	/// <summary>Closes the panel after a clean exit, or reports the exit code and offers a restart.</summary>
	private void UpdateExited( int code )
	{
		ApplyOutput();
		_session?.Dispose();
		_session = null;
		if ( code == 0 )
		{
			_context.App.Panels.Close( _context.Id );
			return;
		}

		_hasExited = true;
		_terminal.Feed( $"\x1b[0m\r\n\x1b[2m[Process exited with code {code}. Press Enter to restart.]\x1b[0m\r\n" );
		UpdateVersion();
	}

	/// <summary>Starts the shell again after it exited.</summary>
	private void UpdateRestart()
	{
		_isStarted = true;
		Start();
	}

	/// <summary>Sends input to the shell.</summary>
	private void Write( string text ) => _session?.Write( text );

	/// <summary>Requests a grid rebuild.</summary>
	private void UpdateVersion() => _version.Value++;

	/// <summary>Reads the shell, directory and opening conversation saved by <see cref="CaptureState"/>.</summary>
	private static (ShellProfile? Profile, string? Directory, Guid? Owner) ReadRestored( JsonElement? state )
	{
		if ( state is not { ValueKind: JsonValueKind.Object } element )
			return (null, null, null);

		try
		{
			var saved = element.Deserialize<SavedTerminal>();
			return saved is { Command.Length: > 0 }
				? (new ShellProfile( saved.Name, saved.Command ), saved.Directory, saved.Owner)
				: (null, saved?.Directory, saved?.Owner);
		}
		catch ( JsonException )
		{
			return (null, null, null);
		}
	}

	/// <summary>Holds the panel state saved across restarts.</summary>
	/// <param name="Name">The shell's display name.</param>
	/// <param name="Command">The shell's command line.</param>
	/// <param name="Directory">The directory to start in.</param>
	/// <param name="Owner">The conversation panel whose agent opened the terminal, or null.</param>
	private sealed record SavedTerminal( string Name, string Command, string? Directory, Guid? Owner = null );
}
