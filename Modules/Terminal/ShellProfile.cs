using System.Text;
using Lokn.Core;

namespace Lokn.Modules.Terminal;

/// <summary>Names a shell and the command line that starts it.</summary>
/// <param name="Name">The display name.</param>
/// <param name="CommandLine">The full command line; <see cref="Split"/> turns it into the program and arguments the workspace starts.</param>
internal sealed record ShellProfile( string Name, string CommandLine )
{
	/// <summary>Defines the programs that run only on Windows, named without their extension.</summary>
	private static readonly string[] WindowsPrograms = ["cmd", "powershell", "wsl"];

	/// <summary>Defines the shells that run only on Unix when named without an extension; <c>bash</c> is not among them, since Windows has one on its
	/// search path.</summary>
	private static readonly string[] UnixPrograms = ["sh", "zsh", "fish", "nu", "dash", "ksh", "csh", "tcsh"];

	/// <summary>Defines the extensions of Windows programs.</summary>
	private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat", ".com"];

	/// <summary>Gets the command line that starts the same shell on another PC, naming its program the way that PC finds it rather than where this PC has
	/// it; null for a profile that names its program as written, such as the shell setting's or a restored terminal's.</summary>
	internal string? PortableCommandLine
	{
		get; init;
	}

	/// <summary>Finds installed shells, with PowerShell first on Windows and the login shell first on Unix.</summary>
	internal static IReadOnlyList<ShellProfile> Detect()
	{
		if ( !OperatingSystem.IsWindows() )
			return DetectUnix();

		var system = Environment.GetFolderPath( Environment.SpecialFolder.System );
		// Each shell's program as another PC finds it: by name on its search path, and Git Bash, which has no name of its own there, in Git's default folder.
		var candidates = new (string Name, string? Path, string Arguments, string Portable)[]
		{
			("PowerShell", ToolLocator.Find( "pwsh.exe" ) ?? FindExisting( Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.ProgramFiles ), "PowerShell", "7", "pwsh.exe" ) ), " -NoLogo", "pwsh.exe"),
			("Windows PowerShell", FindExisting( Path.Combine( system, "WindowsPowerShell", "v1.0", "powershell.exe" ) ), " -NoLogo", "powershell.exe"),
			("Command Prompt", FindExisting( Environment.GetEnvironmentVariable( "ComSpec" ) ) ?? FindExisting( Path.Combine( system, "cmd.exe" ) ), "", "cmd.exe"),
			("Git Bash", FindGitBash(), " -i -l", "\"C:\\Program Files\\Git\\bin\\bash.exe\""),
			("WSL", FindExisting( Path.Combine( system, "wsl.exe" ) ), "", "wsl.exe"),
		};

		return candidates
			.Where( candidate => candidate.Path is not null )
			.Select( candidate => new ShellProfile( candidate.Name, Quote( candidate.Path! ) + candidate.Arguments ) { PortableCommandLine = candidate.Portable + candidate.Arguments } )
			.ToArray();
	}

	/// <summary>Builds the profile for a configured command line, or when it is blank, the first shell detected on This PC, or for a paired host its
	/// system's default shell (<see cref="ForPlatform"/>), since what this PC has installed says nothing of the host.</summary>
	/// <param name="commandLine">The shell setting.</param>
	/// <param name="host">The paired host's system the shell runs on, or null for This PC.</param>
	internal static ShellProfile Resolve( string commandLine, HostPlatform? host = null )
	{
		if ( !string.IsNullOrWhiteSpace( commandLine ) )
			return new( commandLine.Trim(), commandLine.Trim() );

		return host is { } platform ? ForPlatform( platform ) : Detect().FirstOrDefault() ?? new( "Command Prompt", "cmd.exe" );
	}

	/// <summary>Gets the shell a host starts when nothing else is chosen: Windows PowerShell, which every Windows has on its search path; on macOS zsh,
	/// its default, and on Linux bash, each as a login shell so the user's profile files set PATH.</summary>
	/// <param name="platform">The host's system.</param>
	internal static ShellProfile ForPlatform( HostPlatform platform ) => platform switch
	{
		HostPlatform.MacOS => new( "zsh", "zsh -l" ),
		HostPlatform.Linux => new( "bash", "bash -l" ),
		_ => new( "Windows PowerShell", "powershell.exe -NoLogo" ),
	};

	/// <summary>Gets the local login shell, or when it is not set the system's default: zsh on macOS, the POSIX shell elsewhere.</summary>
	private static string UnixShell => Environment.GetEnvironmentVariable( "SHELL" ) is { Length: > 0 } shell ? shell : OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/sh";

	/// <summary>Lists the login shell, then the common interactive shells found on the search path.</summary>
	private static IReadOnlyList<ShellProfile> DetectUnix() =>
		new[] { "bash", "zsh", "fish", "nu", "sh" }.Select( name => ToolLocator.Find( name ) ).OfType<string>()
			.Prepend( UnixShell ).Select( CreateUnixProfile ).DistinctBy( profile => profile.Name ).ToArray();

	/// <summary>Quotes an exact executable path for the local POSIX shell. On macOS the shell starts as a login shell, as Terminal starts it, so the
	/// profile files that set PATH run even when Loom started from the Finder or the Dock.</summary>
	private static ShellProfile CreateUnixProfile( string path )
	{
		var name = Path.GetFileName( path );
		var command = "'" + path.Replace( "'", "'\\''", StringComparison.Ordinal ) + "'";
		return new( name, OperatingSystem.IsMacOS() ? command + " -l" : command ) { PortableCommandLine = name };
	}

	/// <summary>Gets the profile that starts this shell on a paired host: a detected shell by its program's name there (<see cref="PortableCommandLine"/>),
	/// any other as written.</summary>
	internal ShellProfile ForHost() => PortableCommandLine is { } portable ? new( Name, portable ) : this;

	/// <summary>Gets this profile when its program runs on the host's system, else the host's default shell: a program that belongs to another system,
	/// such as a <c>.exe</c> for a Mac or zsh for Windows, could not start there.</summary>
	/// <param name="platform">The host's system.</param>
	internal ShellProfile FitTo( HostPlatform platform )
	{
		var program = ReadProgram();
		var isForeign = platform == HostPlatform.Windows ? IsUnixProgram( program ) : IsWindowsProgram( program );
		return isForeign ? ForPlatform( platform ) : this;
	}

	/// <summary>Reads the program the command line starts, without its quotes, for telling which system it belongs to.</summary>
	private string ReadProgram()
	{
		var line = CommandLine.Trim();
		if ( line.Length > 0 && line[0] is '"' or '\'' )
		{
			var close = line.IndexOf( line[0], 1 );
			return line[1..(close < 0 ? line.Length : close)];
		}

		var end = line.IndexOfAny( [' ', '\t'] );
		return end < 0 ? line : line[..end];
	}

	/// <summary>Determines whether a program runs only on Windows: a drive, UNC or backslashed path, a Windows extension, or a Windows-only name.</summary>
	private static bool IsWindowsProgram( string program ) =>
		HostPath.IsWindowsPath( program ) || program.Contains( '\\' )
		|| WindowsExtensions.Any( extension => program.EndsWith( extension, StringComparison.OrdinalIgnoreCase ) )
		|| WindowsPrograms.Contains( ReadProgramName( program ), StringComparer.OrdinalIgnoreCase );

	/// <summary>Determines whether a program runs only on Unix: a Unix or home-relative path, or a Unix shell named without an extension.</summary>
	private static bool IsUnixProgram( string program ) =>
		HostPath.IsUnixPath( program ) || program.StartsWith( "~/", StringComparison.Ordinal )
		|| UnixPrograms.Contains( ReadProgramName( program ), StringComparer.OrdinalIgnoreCase );

	/// <summary>Reads a program's file name after either system's separator.</summary>
	private static string ReadProgramName( string program ) => program[(program.LastIndexOfAny( ['/', '\\'] ) + 1)..];

	/// <summary>Splits the command line into the program and its arguments by the host's rules: those Windows programs split their own command line
	/// with, or a POSIX shell's.</summary>
	/// <param name="platform">The system the program runs on.</param>
	internal (string File, string[] Arguments) Split( HostPlatform platform = HostPlatform.Windows ) =>
		platform == HostPlatform.Windows ? SplitWindows() : SplitPosix();

	/// <summary>Splits the command line by the rules Windows programs split their own command line with.</summary>
	/// <remarks>The program ends at the first space, or is quoted without escapes; arguments honour quotes, <c>""</c> inside quotes and backslashes before a quote.</remarks>
	private (string File, string[] Arguments) SplitWindows()
	{
		var line = CommandLine.Trim();
		var end = line.StartsWith( '"' ) ? line.IndexOf( '"', 1 ) : line.IndexOfAny( [' ', '\t'] );
		var file = line.StartsWith( '"' ) ? line[1..(end < 0 ? line.Length : end)] : line[..(end < 0 ? line.Length : end)];
		var index = end < 0 ? line.Length : line.StartsWith( '"' ) ? end + 1 : end;

		var arguments = new List<string>();
		var current = new StringBuilder();
		var isQuoted = false;
		var hasArgument = false;
		while ( index < line.Length )
		{
			var character = line[index];
			if ( character == '\\' )
			{
				var count = 0;
				for ( ; index < line.Length && line[index] == '\\'; index++ )
					count++;

				// Backslashes halve before a quote, and an odd one left escapes it; elsewhere they stand for themselves.
				var beforeQuote = index < line.Length && line[index] == '"';
				current.Append( '\\', beforeQuote ? count / 2 : count );
				if ( beforeQuote && count % 2 == 1 )
				{
					current.Append( '"' );
					index++;
				}
				hasArgument = true;
				continue;
			}

			if ( character == '"' )
			{
				if ( isQuoted && index + 1 < line.Length && line[index + 1] == '"' )
				{
					current.Append( '"' );
					index++;
				}
				else
					isQuoted = !isQuoted;
				hasArgument = true;
			}
			else if ( !isQuoted && character is ' ' or '\t' )
			{
				if ( hasArgument )
					arguments.Add( current.ToString() );
				current.Clear();
				hasArgument = false;
			}
			else
			{
				current.Append( character );
				hasArgument = true;
			}
			index++;
		}

		if ( hasArgument )
			arguments.Add( current.ToString() );
		return (file, [.. arguments]);
	}

	/// <summary>Splits the command line as a POSIX shell splits words: at unquoted whitespace, single quotes kept literally, double quotes with
	/// backslash escaping <c>"</c>, <c>\</c>, <c>$</c> and <c>`</c>, and a backslash outside quotes escaping any character.</summary>
	private (string File, string[] Arguments) SplitPosix()
	{
		var words = new List<string>();
		var current = new StringBuilder();
		var hasWord = false;
		var quote = '\0';
		var line = CommandLine.Trim();
		for ( var index = 0; index < line.Length; index++ )
		{
			var character = line[index];
			if ( quote == '\'' )
			{
				if ( character == '\'' )
					quote = '\0';
				else
					current.Append( character );
			}
			else if ( character == '\\' && index + 1 < line.Length && (quote == '\0' || line[index + 1] is '"' or '\\' or '$' or '`') )
			{
				current.Append( line[++index] );
				hasWord = true;
			}
			else if ( quote == '"' )
			{
				if ( character == '"' )
					quote = '\0';
				else
					current.Append( character );
			}
			else if ( character is '\'' or '"' )
			{
				quote = character;
				hasWord = true;
			}
			else if ( character is ' ' or '\t' )
			{
				if ( hasWord )
					words.Add( current.ToString() );
				current.Clear();
				hasWord = false;
			}
			else
			{
				current.Append( character );
				hasWord = true;
			}
		}

		if ( hasWord )
			words.Add( current.ToString() );
		return words.Count == 0 ? ("", []) : (words[0], [.. words.Skip( 1 )]);
	}

	/// <summary>Finds PowerShell 7 on PATH or in its default install directory; elsewhere than Windows, on PATH.</summary>
	internal static string? FindPowerShell() => !OperatingSystem.IsWindows() ? ToolLocator.Find( "pwsh" )
		: ToolLocator.Find( "pwsh.exe" ) ?? FindExisting( Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.ProgramFiles ), "PowerShell", "7", "pwsh.exe" ) );

	/// <summary>Finds the Bash that runs snippets: Git Bash on Windows, else the system's.</summary>
	internal static string? FindBash() => OperatingSystem.IsWindows() ? FindGitBash() : ToolLocator.Find( "bash" );

	/// <summary>Finds Windows PowerShell in the system directory.</summary>
	internal static string? FindWindowsPowerShell() =>
		FindExisting( Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.System ), "WindowsPowerShell", "v1.0", "powershell.exe" ) );

	/// <summary>Finds the Command Prompt.</summary>
	internal static string? FindCommandPrompt() =>
		FindExisting( Environment.GetEnvironmentVariable( "ComSpec" ) ) ?? FindExisting( Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.System ), "cmd.exe" ) );

	/// <summary>Finds Git for Windows' bash beside git on PATH or in the default install directory.</summary>
	internal static string? FindGitBash()
	{
		if ( ToolLocator.Find( "git.exe" ) is { } git && Path.GetDirectoryName( Path.GetDirectoryName( git ) ) is { } root
			&& FindExisting( Path.Combine( root, "bin", "bash.exe" ) ) is { } bash )
			return bash;

		return FindExisting( Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.ProgramFiles ), "Git", "bin", "bash.exe" ) );
	}

	/// <summary>Returns the path when the file exists.</summary>
	private static string? FindExisting( string? path ) => path is { Length: > 0 } && File.Exists( path ) ? path : null;

	/// <summary>Quotes a path that contains spaces.</summary>
	internal static string Quote( string path ) => path.Contains( ' ' ) ? $"\"{path}\"" : path;
}
