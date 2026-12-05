using System.Text;
using Lokn.Core;

namespace Lokn.Modules.Terminal;

/// <summary>Builds the shell profile that runs a code block from a chat and then stays open for more commands.</summary>
internal static class ShellSnippet
{
	/// <summary>Defines the longest terminal title taken from a snippet's first line.</summary>
	private const int TitleLength = 40;

	/// <summary>Defines the Bash lines that mark every prompt with OSC 133;A, kept by the login shell the snippet ends in.</summary>
	private const string BashPromptMark = "export PROMPT_COMMAND=\"printf '\\033]133;A\\007'${PROMPT_COMMAND:+; $PROMPT_COMMAND}\"\n";

	/// <summary>Defines the Command Prompt lines that mark every prompt with OSC 133;A, keeping the prompt it had.</summary>
	private const string CommandPromptMark = "@if not defined PROMPT set \"PROMPT=$P$G\"\r\n@set \"PROMPT=$E]133;A$E\\%PROMPT%\"\r\n";

	/// <summary>Defines the PowerShell lines that mark every prompt with OSC 133;A, around the prompt the profile set.</summary>
	private const string PowerShellPromptMark = """
		$global:__LoomPrompt = $function:prompt
		function global:prompt { [Console]::Write( "$([char]27)]133;A$([char]7)" ); & $global:__LoomPrompt }

		""";

	/// <summary>Names the shell family a fenced-code language belongs to, or null for a language that is not a shell.</summary>
	internal static ShellKind? FindKind( string language ) => language.Trim().ToLowerInvariant() switch
	{
		"powershell" or "pwsh" or "ps1" or "ps" => ShellKind.PowerShell,
		"cmd" or "bat" or "batch" => ShellKind.CommandPrompt,
		"bash" or "sh" or "shell" or "zsh" or "console" or "shellsession" => ShellKind.Bash,
		_ => null,
	};

	/// <summary>Builds the profile that runs a snippet, or null when no shell for its language is installed.</summary>
	/// <remarks>
	/// PowerShell takes the snippet encoded, so no quoting can break it. Bash and the Command Prompt run it from a file in
	/// <c>%TEMP%\Lokn\snippets</c>. A Bash snippet runs in Git Bash on Windows, or in PowerShell when Git Bash is not installed, which suits simple
	/// commands; elsewhere it runs in the system's Bash, and Command Prompt snippets do not run.
	/// Each shell marks its prompts (OSC 133;A), so the panel knows when the snippet finished and nothing runs.
	/// </remarks>
	internal static ShellProfile? Build( string code, string language )
	{
		if ( FindKind( language ) is not { } kind || (kind == ShellKind.CommandPrompt && !OperatingSystem.IsWindows()) )
			return null;

		code = kind == ShellKind.Bash ? StripPrompts( code ) : code;
		var title = ComputeTitle( code );
		if ( kind == ShellKind.Bash && ShellProfile.FindBash() is { } bash )
		{
			var path = WriteScript( BashPromptMark + code.Replace( "\r\n", "\n" ), ".sh", new UTF8Encoding( false ) ).Replace( '\\', '/' );
			return new( title, $"{ShellProfile.Quote( bash )} -l -i -c \"source '{path}'; exec bash -l -i\"" );
		}

		if ( kind == ShellKind.CommandPrompt && ShellProfile.FindCommandPrompt() is { } cmd )
		{
			var path = WriteScript( "@chcp 65001 >nul\r\n" + CommandPromptMark + code.Replace( "\r\n", "\n" ).Replace( "\n", "\r\n" ), ".cmd", new UTF8Encoding( false ) );
			return new( title, $"{ShellProfile.Quote( cmd )} /K \"{path}\"" );
		}

		if ( (ShellProfile.FindPowerShell() ?? ShellProfile.FindWindowsPowerShell()) is not { } powerShell )
			return null;

		var encoded = Convert.ToBase64String( Encoding.Unicode.GetBytes( PowerShellPromptMark + code ) );
		return new( title, $"{ShellProfile.Quote( powerShell )} -NoLogo -NoExit -EncodedCommand {encoded}" );
	}

	/// <summary>Removes a leading "$ " prompt from each line, as console transcripts show commands.</summary>
	private static string StripPrompts( string code ) =>
		string.Join( "\n", code.Replace( "\r\n", "\n" ).Split( '\n' ).Select( line => line.StartsWith( "$ ", StringComparison.Ordinal ) ? line[2..] : line ) );

	/// <summary>Names the terminal after the snippet's first non-blank line.</summary>
	private static string ComputeTitle( string code )
	{
		var line = code.Replace( "\r\n", "\n" ).Split( '\n' ).FirstOrDefault( item => item.Trim().Length > 0 )?.Trim() ?? "Snippet";
		return line.Length <= TitleLength ? line : line[..(TitleLength - 1)] + "…";
	}

	/// <summary>Writes a snippet to a new file in Lokn's temporary snippets folder and returns its path.</summary>
	private static string WriteScript( string content, string extension, Encoding encoding )
	{
		var directory = Path.Combine( LoknPaths.TempRoot, "snippets" );
		Directory.CreateDirectory( directory );
		var path = Path.Combine( directory, Guid.NewGuid().ToString( "N" ) + extension );
		File.WriteAllText( path, content, encoding );
		return path;
	}
}

/// <summary>Names the shell family that runs a snippet.</summary>
internal enum ShellKind
{
	/// <summary>PowerShell 7, else Windows PowerShell.</summary>
	PowerShell,

	/// <summary>The Command Prompt.</summary>
	CommandPrompt,

	/// <summary>Git Bash, else PowerShell, on Windows; the system's Bash elsewhere.</summary>
	Bash,
}
