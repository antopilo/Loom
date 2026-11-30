using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lokn.Modules.Browser;

/// <summary>Carries a shared page's other files inside it, so whatever the page loads works from its link: data it fetches, modules it imports, workers,
/// frames, pages it links to, images it sets from script and <c>srcset</c>s.</summary>
/// <remarks>
/// The files are found by the names the page and its stylesheets, scripts and pages write, and, for an artifact in its own folder under the reports, by
/// that folder's contents; only types a page loads go in, never a file without an extension, and never more than <see cref="PackLimit"/>. They are kept
/// in the page as a <c>loom-pack</c> block, by their path under a virtual folder that hides where they are on this PC, and modules import them through an
/// import map. <c>Reports\pack-shim.js</c> serves them: it answers <c>fetch</c>, <c>XMLHttpRequest</c> and workers, swaps the addresses elements load,
/// and opens linked pages and frames packed the same way.
/// </remarks>
public sealed partial class BrowserModule
{
	/// <summary>Defines the virtual folder the page's own folder becomes; its depth lets a page reach files up to eight folders above it.</summary>
	private const string VirtualRoot = "https://loom.invalid/_/_/_/_/_/_/_/_/";

	/// <summary>Defines the most bytes a page's files take together.</summary>
	private const long PackLimit = 40_000_000;

	/// <summary>Defines the most files a page carries.</summary>
	private const int PackFileLimit = 400;

	/// <summary>Defines the prefix modules import a packed file by, which the import map resolves.</summary>
	private const string ImportPrefix = "loom-pack:";

	/// <summary>Gets the media types of the files a page carries: those a packed page takes in, and the data, pages and models a script loads.</summary>
	private static Dictionary<string, string> CarriedTypes => field ??= new( PackedTypes, StringComparer.OrdinalIgnoreCase )
	{
		[".html"] = "text/html",
		[".htm"] = "text/html",
		[".json"] = "application/json",
		[".geojson"] = "application/geo+json",
		[".csv"] = "text/csv",
		[".tsv"] = "text/tab-separated-values",
		[".txt"] = "text/plain",
		[".md"] = "text/markdown",
		[".xml"] = "application/xml",
		[".wasm"] = "application/wasm",
		[".glb"] = "model/gltf-binary",
		[".gltf"] = "model/gltf+json",
		[".bin"] = "application/octet-stream",
	};

	/// <summary>Defines the types whose text names other files to carry.</summary>
	private static readonly HashSet<string> ReferringTypes = new( StringComparer.OrdinalIgnoreCase ) { ".html", ".htm", ".css", ".js", ".mjs", ".svg", ".json", ".gltf" };

	/// <summary>Defines the types the packed stylesheets already hold, which only stylesheets load.</summary>
	private static readonly HashSet<string> StylesheetOnlyTypes = new( StringComparer.OrdinalIgnoreCase ) { ".woff2", ".woff", ".ttf", ".otf" };

	/// <summary>Holds the shim script, read once from the module's resources.</summary>
	private static string PackShim => field ??= ReadResource( "Pack/pack-shim.js" );

	/// <summary>Finds the files a page carries, by file, with each one's virtual path: those its text and its files' text name, and the rest of an
	/// artifact's own folder under the reports.</summary>
	/// <param name="page">The page's file.</param>
	/// <param name="folder">The page's folder.</param>
	private Dictionary<string, string> CollectPackedFiles( string page, string folder )
	{
		var found = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var queue = new Queue<string>();
		var total = 0L;
		void Add( string file )
		{
			var extension = Path.GetExtension( file );
			if ( found.ContainsKey( file ) || found.Count >= PackFileLimit || !CarriedTypes.ContainsKey( extension ) || ComputeVirtualPath( folder, file ) is not { } key )
				return;

			var length = new FileInfo( file ).Length;
			if ( total + length > PackLimit )
				return;

			total += length;
			found[file] = key;
			if ( ReferringTypes.Contains( extension ) )
				queue.Enqueue( file );
		}

		Add( page );
		// An artifact in a folder of its own may build file names in script; its whole folder goes, never a folder outside the reports.
		var reports = Path.GetFullPath( ReportsPath ) + Path.DirectorySeparatorChar;
		if ( folder.StartsWith( reports, StringComparison.OrdinalIgnoreCase ) && Directory.Exists( folder ) )
		{
			foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ) )
				Add( file );
		}
		while ( queue.TryDequeue( out var file ) )
		{
			var directory = Path.GetDirectoryName( file )!;
			foreach ( Match match in FileReference().Matches( File.ReadAllText( file ) ) )
			{
				if ( ResolveFile( directory, WebUtilityDecode( match.Value ) ) is { } named )
					Add( named );
			}
		}
		// The page itself is already the document, and the stylesheets hold their fonts.
		found.Remove( page );
		foreach ( var file in found.Keys.Where( file => StylesheetOnlyTypes.Contains( Path.GetExtension( file ) ) ).ToArray() )
			found.Remove( file );
		return found;
	}

	/// <summary>Computes a file's path under the virtual folder, or null for a file on another drive or too many folders above the page.</summary>
	private static string? ComputeVirtualPath( string folder, string file )
	{
		var relative = Path.GetRelativePath( folder, file ).Replace( '\\', '/' );
		if ( Path.IsPathRooted( relative ) || relative.Split( '/' ).TakeWhile( part => part == ".." ).Count() > 8 )
			return null;

		var escaped = string.Join( '/', relative.Split( '/' ).Select( part => part == ".." ? part : Uri.EscapeDataString( part ) ) );
		return Uri.UnescapeDataString( new Uri( new Uri( VirtualRoot ), escaped ).AbsolutePath );
	}

	/// <summary>Points a script's relative imports at the packed files, which the import map resolves.</summary>
	/// <param name="script">The script's text.</param>
	/// <param name="folder">The folder its relative imports start from.</param>
	/// <param name="files">The packed files.</param>
	private static string RewriteImports( string script, string folder, Dictionary<string, string> files ) => ImportSpecifier().Replace( script, match =>
		ResolveFile( folder, match.Groups["spec"].Value ) is { } file && files.TryGetValue( file, out var key )
			? match.Groups["head"].Value + match.Groups["q"].Value + ImportPrefix + key + match.Groups["q"].Value
			: match.Value );

	/// <summary>Puts the packed files at the start of a page's head: the import map for its modules, the files, and the script that serves them.</summary>
	/// <param name="html">The packed page.</param>
	/// <param name="folder">The page's folder.</param>
	/// <param name="files">The packed files.</param>
	private static string AddPackedFiles( string html, string folder, Dictionary<string, string> files )
	{
		if ( files.Count == 0 )
			return html;

		var carried = new Dictionary<string, string[]>();
		var imports = new Dictionary<string, string>();
		foreach ( var (file, key) in files )
		{
			var extension = Path.GetExtension( file );
			var type = CarriedTypes[extension];
			var directory = Path.GetDirectoryName( file )!;
			var bytes = extension.ToLowerInvariant() switch
			{
				".css" => Encoding.UTF8.GetBytes( PackCss( File.ReadAllText( file ), directory ) ),
				".js" or ".mjs" => Encoding.UTF8.GetBytes( RewriteImports( File.ReadAllText( file ), directory, files ) ),
				_ => File.ReadAllBytes( file ),
			};
			var data = Convert.ToBase64String( bytes );
			carried[key] = [type, data];
			if ( type == "text/javascript" )
				imports[ImportPrefix + key] = $"data:text/javascript;base64,{data}";
		}

		var head = new StringBuilder();
		if ( imports.Count > 0 )
			head.Append( "<script type=\"importmap\">" ).Append( JsonSerializer.Serialize( new { imports } ) ).Append( "</script>" );
		head.Append( "<script type=\"application/json\" id=\"loom-pack\" data-dir=\"" ).Append( new Uri( VirtualRoot ).AbsolutePath ).Append( "\">" )
			.Append( JsonSerializer.Serialize( carried ) ).Append( "</script><script>" ).Append( PackShim ).Append( "</script>" );
		var start = HeadStart().Match( html ) is { Success: true } opening ? opening : HtmlStart().Match( html );
		return start.Success ? html.Insert( start.Index + start.Length, head.ToString() ) : head + html;
	}

	/// <summary>Reads a text resource of the module.</summary>
	private static string ReadResource( string name )
	{
		using var stream = typeof( BrowserModule ).Assembly.GetManifestResourceStream( name ) ?? throw new InvalidOperationException( $"The Browser module lacks {name}." );
		using var reader = new StreamReader( stream );
		return reader.ReadToEnd();
	}

	/// <summary>Finds a relative file name in text, such as <c>data/rows.json</c> or <c>../kit/app.js</c>; web addresses and paths of this PC are left out.</summary>
	[GeneratedRegex( @"(?<![\w/:.%~\\-])(?:\.{1,2}/)*[\w%~.-]+(?:/[\w%~.-]+)*\.[A-Za-z0-9]{1,8}\b" )]
	private static partial Regex FileReference();

	/// <summary>Finds a relative module specifier: in <c>import … from</c>, <c>export … from</c>, a bare <c>import</c> or a dynamic <c>import()</c>.</summary>
	[GeneratedRegex( @"(?<head>\b(?:import|export)\b[^""';()]*?\bfrom\s*|\bimport\s*\(\s*|\bimport\s+)(?<q>[""'])(?<spec>\.{1,2}/[^""']+|/[^""'/][^""']*)\k<q>" )]
	private static partial Regex ImportSpecifier();

	/// <summary>Finds a <c>script</c> element without a <c>src</c>, whose text may import modules.</summary>
	[GeneratedRegex( @"(?<open><script\b(?![^>]*\bsrc\s*=)[^>]*>)(?<js>.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline )]
	private static partial Regex InlineScript();

	/// <summary>Finds a stylesheet's <c>@import</c> of a quoted name or a <c>url()</c>.</summary>
	[GeneratedRegex( @"@import\s+(?:url\(\s*)?(?<q>[""']?)(?<value>[^""')\s;]+)\k<q>\s*\)?[^;]*;", RegexOptions.IgnoreCase )]
	private static partial Regex CssImport();
}
