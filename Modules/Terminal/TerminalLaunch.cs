namespace Lokn.Modules.Terminal;

/// <summary>Asks a terminal panel to run a shell in a given folder, as an agent's <c>terminal_open</c> or a <c>lokn://terminal/open</c> link does.</summary>
/// <param name="Profile">The shell, or the snippet to run in one; null for the panel's usual shell, the Terminal shell setting's or the host's default.</param>
/// <param name="Directory">The folder to start in; the panel falls back to its usual folders when it does not exist.</param>
/// <param name="Owner">The conversation panel whose agent asked, which may reuse the terminal for its next launch, or null.</param>
/// <param name="HasCommand">Whether the shell runs a command first, so it is busy until its first prompt.</param>
internal sealed record TerminalLaunch( ShellProfile? Profile, string? Directory, Guid? Owner, bool HasCommand );
