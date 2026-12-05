namespace Lokn.Core;

/// <summary>The operating system a host runs, which decides its paths, shells and keyboard.</summary>
/// <remarks>Maps to the <c>os</c> of the <c>sync</c> answer in docs/remote.md: <c>windows</c>, <c>macos</c> or <c>linux</c>.</remarks>
public enum HostPlatform
{
	/// <summary>Windows: drive paths such as <c>C:\Users\me</c>, PowerShell.</summary>
	Windows,

	/// <summary>macOS: paths such as <c>/Users/me</c>, zsh, the Command key.</summary>
	MacOS,

	/// <summary>Linux: paths such as <c>/home/me</c>, bash.</summary>
	Linux,
}

/// <summary>Names <see cref="HostPlatform"/> values on the wire and finds this PC's.</summary>
public static class HostPlatforms
{
	/// <summary>Gets this PC's platform.</summary>
	public static HostPlatform Current { get; } = OperatingSystem.IsWindows() ? HostPlatform.Windows : OperatingSystem.IsMacOS() ? HostPlatform.MacOS : HostPlatform.Linux;

	/// <summary>Builds the wire name: <c>windows</c>, <c>macos</c> or <c>linux</c>.</summary>
	public static string ToWire( HostPlatform platform ) => platform switch
	{
		HostPlatform.MacOS => "macos",
		HostPlatform.Linux => "linux",
		_ => "windows",
	};

	/// <summary>Reads a wire name; null or an unknown name is <see cref="HostPlatform.Windows"/>, since hosts that did not say ran on Windows.</summary>
	public static HostPlatform FromWire( string? name ) => name switch
	{
		"macos" => HostPlatform.MacOS,
		"linux" => HostPlatform.Linux,
		_ => HostPlatform.Windows,
	};
}

/// <summary>Handles full paths of any host's disk, where <see cref="Path"/> follows only this PC's rules: a Mac showing a Windows host's
/// <c>C:\repo</c>, or Windows showing a Mac host's <c>/Users/me/repo</c>.</summary>
/// <remarks>
/// The style comes from the path itself: a drive (<c>C:\</c>, <c>C:/</c>, <c>C:</c>) or a UNC prefix (<c>\\</c>) is a Windows path, a single leading
/// <c>/</c> a Unix path. A path in this PC's own style, or a relative one, goes to <see cref="Path"/> unchanged, so code on This PC behaves exactly as
/// before; only the other system's full paths are handled here, by text, never touching this PC's disk or current folder. A relative part combined
/// onto such a path takes its separators. Names compare as <see cref="Path"/> callers in Loom always did, ignoring case.
/// </remarks>
public static class HostPath
{
	/// <summary>Determines whether a path is a full Windows path: a drive with a separator, a bare drive, or a UNC path.</summary>
	public static bool IsWindowsPath( string path ) =>
		path.Length >= 2 && char.IsAsciiLetter( path[0] ) && path[1] == ':' && (path.Length == 2 || IsWindowsSeparator( path[2] ))
		|| path.StartsWith( @"\\", StringComparison.Ordinal );

	/// <summary>Determines whether a path is a full Unix path: one leading <c>/</c>, or <c>/</c> itself.</summary>
	public static bool IsUnixPath( string path ) => path.StartsWith( '/' ) && !path.StartsWith( "//", StringComparison.Ordinal );

	/// <summary>Determines whether a path is a full path of the other system than this PC's, handled by text.</summary>
	private static bool IsForeign( string path ) => OperatingSystem.IsWindows() ? IsUnixPath( path ) : IsWindowsPath( path );

	/// <summary>Determines whether a path is a full path on any system: this PC's rules, or the other system's full form.</summary>
	public static bool IsFullyQualified( string path ) => IsForeign( path ) || Path.IsPathFullyQualified( path );

	/// <summary>Gets the separator a path uses: <c>\</c> for a Windows path, <c>/</c> for a Unix path, else this PC's.</summary>
	public static char GetSeparator( string path ) => IsWindowsPath( path ) ? '\\' : IsUnixPath( path ) ? '/' : Path.DirectorySeparatorChar;

	/// <summary>Normalizes a full path as <see cref="Path.GetFullPath(string)"/> does: one kind of separator, no <c>.</c> or <c>..</c> parts, and a
	/// trailing separator kept; a relative path is resolved against this PC's current folder as before.</summary>
	public static string GetFullPath( string path ) => IsForeign( path ) ? Normalize( path ) : Path.GetFullPath( path );

	/// <summary>Resolves a path against a base folder as <see cref="Path.GetFullPath(string, string)"/> does, in the base folder's style.</summary>
	/// <param name="path">A full path, or one relative to <paramref name="basePath"/>.</param>
	/// <param name="basePath">A full folder path.</param>
	public static string GetFullPath( string path, string basePath ) =>
		IsFullyQualified( path ) ? GetFullPath( path )
		: IsForeign( basePath ) ? Normalize( Combine( basePath, path ) )
		: Path.GetFullPath( path, basePath );

	/// <summary>Normalizes a full path and trims its trailing separator, the form Loom keeps folders in.</summary>
	public static string NormalizeFolder( string path ) => TrimEndingDirectorySeparator( GetFullPath( path ) );

	/// <summary>Combines a folder and a path as <see cref="Path.Combine(string, string)"/> does: a full path wins, a relative one is joined with the
	/// folder's separator and takes it.</summary>
	public static string Combine( string folder, string path )
	{
		if ( IsFullyQualified( path ) || folder.Length == 0 )
			return path;
		if ( !IsForeign( folder ) )
			return Path.Combine( folder, path );

		var separator = GetSeparator( folder );
		var relative = separator == '\\' ? path.Replace( '/', '\\' ) : path.Replace( '\\', '/' );
		return IsSeparator( folder[^1], separator ) ? folder + relative : folder + separator + relative;
	}

	/// <summary>Combines a folder and two paths, as <see cref="Path.Combine(string, string, string)"/> does.</summary>
	public static string Combine( string folder, string path, string path2 ) => Combine( Combine( folder, path ), path2 );

	/// <summary>Combines a folder and three paths, as <see cref="Path.Combine(string, string, string, string)"/> does.</summary>
	public static string Combine( string folder, string path, string path2, string path3 ) => Combine( Combine( Combine( folder, path ), path2 ), path3 );

	/// <summary>Gets the last part of a path, as <see cref="Path.GetFileName(string)"/> does; empty after a trailing separator.</summary>
	public static string GetFileName( string path )
	{
		if ( !IsForeign( path ) )
			return Path.GetFileName( path );

		var separator = GetSeparator( path );
		var start = path.Length;
		while ( start > 0 && !IsSeparator( path[start - 1], separator ) && !(separator == '\\' && start == 2 && path[1] == ':') )
			start--;
		return path[start..];
	}

	/// <summary>Gets the extension of a path's last part, as <see cref="Path.GetExtension(string)"/> does.</summary>
	public static string GetExtension( string path ) => Path.GetExtension( GetFileName( path ) );

	/// <summary>Gets the folder of a path, as <see cref="Path.GetDirectoryName(string)"/> does: null for a root, separators made one kind.</summary>
	public static string? GetDirectoryName( string path )
	{
		if ( !IsForeign( path ) )
			return Path.GetDirectoryName( path );

		var separator = GetSeparator( path );
		var rootLength = ComputeRootLength( path, separator );
		var end = path.Length;
		while ( end > rootLength && !IsSeparator( path[end - 1], separator ) )
			end--;
		if ( end <= rootLength && path.Length <= rootLength )
			return null;
		// Separators before the name go, down to the root's own.
		while ( end > rootLength && IsSeparator( path[end - 1], separator ) )
			end--;
		var folder = path[..Math.Max( end, rootLength )];
		return separator == '\\' ? folder.Replace( '/', '\\' ) : folder;
	}

	/// <summary>Trims one trailing separator unless it is the root's, as <see cref="Path.TrimEndingDirectorySeparator(string)"/> does.</summary>
	public static string TrimEndingDirectorySeparator( string path )
	{
		if ( !IsForeign( path ) )
			return Path.TrimEndingDirectorySeparator( path );

		var separator = GetSeparator( path );
		return path.Length > ComputeRootLength( path, separator ) && IsSeparator( path[^1], separator ) ? path[..^1] : path;
	}

	/// <summary>Gets a path relative to a folder, as <see cref="Path.GetRelativePath(string, string)"/> does, with the folder's separator; the path
	/// itself when they share no root.</summary>
	public static string GetRelativePath( string folder, string path )
	{
		if ( !IsForeign( folder ) && !IsForeign( path ) )
			return Path.GetRelativePath( folder, path );

		var separator = GetSeparator( folder );
		var from = SplitFull( Normalize( folder ), separator, out var fromRoot );
		var to = SplitFull( IsFullyQualified( path ) ? Normalize( path ) : Normalize( Combine( folder, path ) ), separator, out var toRoot );
		if ( !string.Equals( fromRoot, toRoot, StringComparison.OrdinalIgnoreCase ) )
			return path;

		var shared = 0;
		while ( shared < from.Length && shared < to.Length && string.Equals( from[shared], to[shared], StringComparison.OrdinalIgnoreCase ) )
			shared++;
		var parts = Enumerable.Repeat( "..", from.Length - shared ).Concat( to[shared..] ).ToArray();
		return parts.Length == 0 ? "." : string.Join( separator, parts );
	}

	/// <summary>Determines whether two paths name the same file or folder, ignoring case, a trailing separator and the kind of separators.</summary>
	public static bool IsSame( string first, string second ) =>
		string.Equals( NormalizeFolder( first ), NormalizeFolder( second ), StringComparison.OrdinalIgnoreCase );

	/// <summary>Determines whether a path is a folder or inside it, ignoring case and the kind of separators.</summary>
	/// <param name="path">The path to test.</param>
	/// <param name="folder">The folder.</param>
	public static bool IsWithin( string path, string folder )
	{
		var full = NormalizeFolder( path );
		var root = NormalizeFolder( folder );
		if ( string.Equals( full, root, StringComparison.OrdinalIgnoreCase ) )
			return true;
		var separator = GetSeparator( root );
		var prefix = IsSeparator( root[^1], separator ) ? root : root + separator;
		return full.StartsWith( prefix, StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>Determines whether a path contains a folder name as a whole part, such as <c>.git</c>, with either kind of separator.</summary>
	/// <param name="path">The path.</param>
	/// <param name="name">The folder name, without separators.</param>
	public static bool ContainsPart( string path, string name )
	{
		var start = 0;
		while ( (start = path.IndexOf( name, start, StringComparison.OrdinalIgnoreCase )) >= 0 )
		{
			var end = start + name.Length;
			if ( start > 0 && IsWindowsSeparator( path[start - 1] ) && (end == path.Length || IsWindowsSeparator( path[end] )) )
				return true;
			start = end;
		}
		return false;
	}

	/// <summary>Normalizes the other system's full path by text: one kind of separator, no empty, <c>.</c> or <c>..</c> parts, a trailing separator kept.</summary>
	private static string Normalize( string path )
	{
		var separator = GetSeparator( path );
		var parts = SplitFull( path, separator, out var root );
		var trailing = parts.Length > 0 && IsSeparator( path[^1], separator ) ? separator.ToString() : "";
		return root + string.Join( separator, parts ) + trailing;
	}

	/// <summary>Splits a full path into its root, with its separator, and its parts, resolving <c>.</c> and <c>..</c>; <c>..</c> stops at the root.</summary>
	private static string[] SplitFull( string path, char separator, out string root )
	{
		var rootLength = ComputeRootLength( path, separator );
		root = path[..rootLength];
		if ( separator == '\\' )
			root = root.Replace( '/', '\\' );
		if ( root.Length > 0 && !IsSeparator( root[^1], separator ) )
			root += separator;
		var parts = new List<string>();
		foreach ( var part in path[rootLength..].Split( separator == '\\' ? ['\\', '/'] : ['/'], StringSplitOptions.RemoveEmptyEntries ) )
		{
			if ( part == ".." )
			{
				if ( parts.Count > 0 )
					parts.RemoveAt( parts.Count - 1 );
			}
			else if ( part != "." )
				parts.Add( part );
		}
		return [.. parts];
	}

	/// <summary>Measures a path's root: <c>/</c>; <c>C:\</c> or <c>C:</c>; or <c>\\server\share\</c>.</summary>
	private static int ComputeRootLength( string path, char separator )
	{
		if ( separator == '/' )
			return path.StartsWith( '/' ) ? 1 : 0;
		if ( path.StartsWith( @"\\", StringComparison.Ordinal ) )
		{
			// \\server\share and the separator after it.
			var index = 2;
			for ( var parts = 0; parts < 2 && index < path.Length; parts++ )
			{
				while ( index < path.Length && !IsWindowsSeparator( path[index] ) )
					index++;
				if ( index < path.Length )
					index++;
			}
			return index;
		}
		return path.Length >= 3 && IsWindowsSeparator( path[2] ) ? 3 : Math.Min( path.Length, 2 );
	}

	/// <summary>Determines whether a character separates parts in a path of the given style: <c>\</c> and <c>/</c> on Windows, <c>/</c> on Unix.</summary>
	private static bool IsSeparator( char character, char separator ) => separator == '\\' ? IsWindowsSeparator( character ) : character == '/';

	/// <summary>Determines whether a character is <c>\</c> or <c>/</c>.</summary>
	private static bool IsWindowsSeparator( char character ) => character is '\\' or '/';
}
