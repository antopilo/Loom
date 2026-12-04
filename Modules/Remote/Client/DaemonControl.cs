using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Lokn.Core;
using Microsoft.Win32;

namespace Lokn.Modules.Remote;

/// <summary>Starts and stops this PC's daemon, <c>Loom.exe --host</c>, and keeps its sign-in entry in the user's Run key, or on macOS in a per-user
/// LaunchAgent (docs/remote.md, Roles).</summary>
/// <remarks>On macOS the shell's HostRunner holds the same mutex, with <see cref="NamedWaitHandleOptions"/> that make it visible to every login session
/// of the user, since a daemon launchd starts at sign-in runs in another session than Loom. macOS has no named events, so a stop is <c>SIGTERM</c> to
/// the process <c>host.pid</c> in the data folder names, which the daemon writes once it holds the mutex and handles the signal.</remarks>
[SupportedOSPlatform( "windows" )]
[SupportedOSPlatform( "macos" )]
internal static class DaemonControl
{
	/// <summary>Defines the Run key the sign-in entry lives in.</summary>
	private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

	/// <summary>Defines the sign-in entry's value name; the shell's HostRunner removes the same value on uninstall.</summary>
	private const string RunValue = "LoomHost";

	/// <summary>Defines the daemon's stop event name, before a bare folder's hash; the same as the shell's HostRunner.</summary>
	private const string StopEventName = @"Local\LoomHost.stop";

	/// <summary>Defines the daemon's single-instance mutex name, before a bare folder's hash; the same as the shell's HostRunner.</summary>
	private const string MutexName = @"Local\LoomHost";

	/// <summary>Defines the LaunchAgent's label on macOS, also its file name in <c>~/Library/LaunchAgents</c>; the same as the shell's HostRunner.</summary>
	internal const string LaunchAgentLabel = "dev.lokn.desktop.host";

	/// <summary>Defines the file in the data folder that names the running daemon's process on macOS; the same as the shell's HostRunner.</summary>
	private const string PidFileName = "host.pid";

	/// <summary>Defines the variable that tells a daemon this module started that it runs detached, so on macOS it leaves this process's session and
	/// terminal as a daemon Windows starts without a console does; the same as the shell's HostRunner.</summary>
	private const string DetachVariable = "LOKN_HOST_DETACHED";

	/// <summary>Defines <c>SIGTERM</c>.</summary>
	private const int TerminateSignal = 15;

	/// <summary>Gets the bare folder this process shares with its daemon, or null for the user's daemon.</summary>
	public static string? BareFolder => LoknPaths.IsCustom ? LoknPaths.DataRoot : null;

	/// <summary>Gets the daemon's pipe name for this process.</summary>
	public static string PipeName => PipeHost.ComputePipeName( BareFolder );

	/// <summary>Gets the daemon's single-instance mutex name for this process: <c>Local\LoomHost</c>, with the bare folder's hash in a bare instance.</summary>
	internal static string MutexObjectName => ComputeName( MutexName );

	/// <summary>Gets the name of the event that stops this process's daemon: <c>Local\LoomHost.stop</c>, with the bare folder's hash in a bare instance.</summary>
	internal static string StopEventObjectName => ComputeName( StopEventName );

	/// <summary>Gets whether this process may change the daemon's sign-in entry: never in a bare instance, since the entry is the user's own daemon's.</summary>
	internal static bool CanChangeLoginItem => !LoknPaths.IsCustom;

	/// <summary>Gets whether this PC runs the daemon: Windows and macOS.</summary>
	[SupportedOSPlatformGuard( "windows" )]
	[SupportedOSPlatformGuard( "macos" )]
	internal static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

	/// <summary>Gets the LaunchAgent that starts the user's daemon at sign-in on macOS.</summary>
	internal static string LaunchAgentPath =>
		Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.UserProfile ), "Library", "LaunchAgents", LaunchAgentLabel + ".plist" );

	/// <summary>Gets whether this process's daemon runs, which holds its mutex.</summary>
	public static bool IsRunning
	{
		get
		{
			if ( !TryOpenMutex( out var mutex ) )
				return false;
			mutex.Dispose();
			return true;
		}
	}

	/// <summary>Starts the daemon hidden and detached from this process, with this process's executable or another Loom executable.</summary>
	/// <param name="executable">The Loom executable to start, or null for this process's own; checks start the built <c>Loom.exe</c> this way.</param>
	/// <returns>The started process; the caller disposes its handle, while the daemon outlives this window.</returns>
	/// <exception cref="InvalidOperationException">The process has no executable path.</exception>
	/// <exception cref="System.ComponentModel.Win32Exception">The executable could not be started.</exception>
	public static Process Start( string? executable = null )
	{
		var info = new ProcessStartInfo( executable ?? Environment.ProcessPath ?? throw new InvalidOperationException( "Loom cannot find its own executable to start the daemon." ) )
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			WindowStyle = ProcessWindowStyle.Hidden,
		};
		foreach ( var argument in BuildArguments() )
			info.ArgumentList.Add( argument );
		if ( OperatingSystem.IsMacOS() )
			info.Environment[DetachVariable] = "1";

		return Process.Start( info ) ?? throw new InvalidOperationException( "The daemon's process did not start." );
	}

	/// <summary>Asks the running daemon to stop through its stop event, or on macOS its <c>SIGTERM</c>; does nothing when none runs. A daemon on macOS that
	/// only just started gets the signal once it named its process.</summary>
	public static void Stop()
	{
		if ( OperatingSystem.IsMacOS() )
		{
			if ( !SignalStop() )
				_ = Task.Run( WaitAndSignalStop );
			return;
		}

		if ( !OperatingSystem.IsWindows() || !EventWaitHandle.TryOpenExisting( StopEventObjectName, out var stop ) )
			return;

		using ( stop )
			stop.Set();
	}

	/// <summary>Asks the running daemon to stop and waits until it released its mutex, which it does once it saved and shut down.</summary>
	/// <param name="timeout">How long to wait.</param>
	/// <returns>Whether no daemon runs any more.</returns>
	public static bool StopAndWait( TimeSpan timeout )
	{
		Stop();
		if ( !TryOpenMutex( out var mutex ) )
			return true;

		using ( mutex )
		{
			try
			{
				if ( !mutex.WaitOne( timeout ) )
					return false;
			}
			catch ( AbandonedMutexException )
			{
				// The daemon ended without releasing it; this thread owns it now.
			}
			mutex.ReleaseMutex();
			return true;
		}
	}

	/// <summary>Adds or removes the daemon's sign-in entry, <c>"&lt;exe&gt;" --host</c>, in the user's Run key, or on macOS the LaunchAgent; a bare instance
	/// never touches it (<see cref="CanChangeLoginItem"/>).</summary>
	public static void UpdateLoginItem( bool isOn )
	{
		if ( !CanChangeLoginItem )
			return;

		if ( OperatingSystem.IsMacOS() )
		{
			UpdateLaunchAgent( isOn );
			return;
		}

		using var key = Registry.CurrentUser.CreateSubKey( RunKey );
		if ( isOn && Environment.ProcessPath is { } path )
			key.SetValue( RunValue, string.Join( ' ', new[] { path }.Concat( BuildArguments() ).Select( QuoteArgument ) ) );
		else if ( key.GetValue( RunValue ) is not null )
			key.DeleteValue( RunValue );
	}

	/// <summary>Quotes one command-line argument the way the C runtime parses it back: quotes around one with a space, tab or quote, quotes inside
	/// escaped, and backslashes before a quote or the closing quote doubled.</summary>
	internal static string QuoteArgument( string argument )
	{
		if ( argument.Length > 0 && argument.IndexOfAny( [' ', '\t', '"'] ) < 0 )
			return argument;

		var quoted = new StringBuilder( "\"" );
		var backslashes = 0;
		foreach ( var character in argument )
		{
			if ( character == '\\' )
			{
				backslashes++;
				continue;
			}
			quoted.Append( '\\', character == '"' ? backslashes * 2 + 1 : backslashes );
			backslashes = 0;
			quoted.Append( character );
		}
		quoted.Append( '\\', backslashes * 2 );
		return quoted.Append( '"' ).ToString();
	}

	/// <summary>Builds the LaunchAgent that starts the daemon once at sign-in, in the user's graphical session only, as the Run value does on Windows:
	/// launchd neither keeps it alive nor starts it again after it stops. It passes on this process's temporary folder, where the daemon writes its log.</summary>
	/// <param name="executable">The Loom executable.</param>
	/// <param name="temporaryFolder">The temporary folder the daemon uses.</param>
	internal static string BuildLaunchAgent( string executable, string temporaryFolder )
	{
		var arguments = new StringBuilder();
		foreach ( var argument in new[] { executable }.Concat( BuildArguments() ) )
			arguments.Append( "\t\t<string>" ).Append( SecurityElement.Escape( argument ) ).Append( "</string>\n" );

		return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
			+ "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n"
			+ "<plist version=\"1.0\">\n<dict>\n"
			+ $"\t<key>Label</key>\n\t<string>{LaunchAgentLabel}</string>\n"
			+ $"\t<key>ProgramArguments</key>\n\t<array>\n{arguments}\t</array>\n"
			+ $"\t<key>EnvironmentVariables</key>\n\t<dict>\n\t\t<key>TMPDIR</key>\n\t\t<string>{SecurityElement.Escape( temporaryFolder )}</string>\n\t</dict>\n"
			+ "\t<key>RunAtLoad</key>\n\t<true/>\n"
			+ "\t<key>KeepAlive</key>\n\t<false/>\n"
			+ "\t<key>LimitLoadToSessionType</key>\n\t<string>Aqua</string>\n"
			+ "\t<key>ProcessType</key>\n\t<string>Interactive</string>\n"
			+ "</dict>\n</plist>\n";
	}

	/// <summary>Writes the LaunchAgent for the running executable, or deletes it. launchd reads it at the next sign-in, as Windows reads the Run value; a
	/// daemon launchd already started keeps running.</summary>
	[SupportedOSPlatform( "macos" )]
	private static void UpdateLaunchAgent( bool isOn )
	{
		var path = LaunchAgentPath;
		if ( !isOn || Environment.ProcessPath is not { } executable )
		{
			File.Delete( path );
			return;
		}

		var text = BuildLaunchAgent( executable, Path.GetTempPath() );
		if ( File.Exists( path ) && File.ReadAllText( path ) == text )
			return;

		Directory.CreateDirectory( Path.GetDirectoryName( path )! );
		var temporary = path + ".tmp";
		File.WriteAllText( temporary, text );
		File.Move( temporary, path, overwrite: true );
	}

	/// <summary>Sends <c>SIGTERM</c> to the daemon that holds the mutex, which it handles as a stop request.</summary>
	/// <returns>Whether nothing more is to do: the daemon got the signal, or none runs; false while it has not named its process yet.</returns>
	[SupportedOSPlatform( "macos" )]
	private static bool SignalStop()
	{
		if ( !IsRunning )
			return true;
		return ReadDaemonProcess() is { } id && Kill( id, TerminateSignal ) == 0;
	}

	/// <summary>Keeps trying <see cref="SignalStop"/> a while, for a daemon that only just started.</summary>
	[SupportedOSPlatform( "macos" )]
	private static async Task WaitAndSignalStop()
	{
		var deadline = DateTime.UtcNow + StopPatience;
		while ( !SignalStop() && DateTime.UtcNow < deadline )
			await Task.Delay( 50 ).ConfigureAwait( false );
	}

	/// <summary>Defines how long a stop waits for a daemon that only just started to name its process.</summary>
	private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds( 10 );

	/// <summary>Reads the running daemon's process from <c>host.pid</c> in the data folder: only a running Loom process that started before the file was
	/// written, so a file a crashed daemon left behind never names another process; null otherwise.</summary>
	[SupportedOSPlatform( "macos" )]
	private static int? ReadDaemonProcess()
	{
		var path = LoknPaths.Combine( PidFileName );
		try
		{
			var written = File.GetLastWriteTimeUtc( path );
			if ( !int.TryParse( File.ReadAllText( path ).Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id ) )
				return null;

			using var process = Process.GetProcessById( id );
			return process.ProcessName == "Loom" && process.StartTime.ToUniversalTime() <= written.AddSeconds( 1 ) ? id : null;
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException )
		{
			return null;
		}
	}

	/// <summary>Opens the daemon's mutex when it exists: on macOS visible to every session of the user.</summary>
	private static bool TryOpenMutex( out Mutex mutex )
	{
		bool isOpen;
		Mutex? opened;
		if ( OperatingSystem.IsMacOS() )
			isOpen = Mutex.TryOpenExisting( ComputeUserName( MutexObjectName ), new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out opened );
		else
			isOpen = Mutex.TryOpenExisting( MutexObjectName, out opened );
		mutex = opened!;
		return isOpen;
	}

	/// <summary>Drops the <c>Local\</c> prefix of a name that <see cref="NamedWaitHandleOptions"/> scope instead.</summary>
	internal static string ComputeUserName( string name ) => name[(name.IndexOf( '\\' ) + 1)..];

	/// <summary>Builds a daemon object name, with the bare folder's hash when there is one.</summary>
	private static string ComputeName( string name ) => BareFolder is { } bare ? $"{name}.{PipeHost.ComputeBareHash( bare )}" : name;

	/// <summary>Builds the daemon's arguments: <c>--host</c>, and <c>--bare &lt;folder&gt;</c> for a bare folder, so a bare instance only ever starts its own
	/// daemon.</summary>
	internal static string[] BuildArguments() => BareFolder is { } bare ? ["--host", "--bare", bare] : ["--host"];

	/// <summary>Sends a signal to a process.</summary>
	[SupportedOSPlatform( "macos" )]
	[DllImport( "libc", EntryPoint = "kill", SetLastError = true )]
	private static extern int Kill( int process, int signal );
}
