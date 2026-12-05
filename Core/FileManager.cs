using System.Diagnostics;

namespace Lokn.Core;

/// <summary>Opens paths in the local file manager: File Explorer on Windows, Finder on macOS, the desktop's own on Linux.</summary>
public static class FileManager
{
	/// <summary>Gets the file manager's name for menu items such as "Show in Finder".</summary>
	public static string Name => OperatingSystem.IsWindows() ? "File Explorer" : OperatingSystem.IsMacOS() ? "Finder" : "File Manager";

	/// <summary>Opens a folder or reveals a file, or with <paramref name="useShellExecute"/> opens the path in its default app. On Linux, revealing a file
	/// opens its containing folder.</summary>
	public static void Open( string path, bool selectFile = false, bool useShellExecute = false )
	{
		if ( OperatingSystem.IsMacOS() )
		{
			// open reveals and selects a file with -R, and otherwise shows a folder in Finder or opens a file in its default app.
			var open = new ProcessStartInfo( "/usr/bin/open" );
			if ( selectFile && !useShellExecute )
				open.ArgumentList.Add( "-R" );
			open.ArgumentList.Add( Path.GetFullPath( path ) );
			Process.Start( open )?.Dispose();
			return;
		}

		if ( !OperatingSystem.IsWindows() )
		{
			var full = Path.GetFullPath( path );
			var folder = selectFile ? Path.GetDirectoryName( full )! : full;
			Process.Start( new ProcessStartInfo( "xdg-open" ) { ArgumentList = { folder } } )?.Dispose();
			return;
		}

		var start = new ProcessStartInfo( useShellExecute ? path : "explorer.exe" ) { UseShellExecute = useShellExecute };
		if ( !useShellExecute )
		{
			if ( selectFile )
				start.ArgumentList.Add( "/select," );
			start.ArgumentList.Add( path );
		}
		Process.Start( start )?.Dispose();
	}
}
