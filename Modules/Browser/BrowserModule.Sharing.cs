using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Browser;

/// <summary>Remembers which pages Loom made are shared as links through the user's Loom account (<see cref="IArtifactSharing"/>), and packs a page into
/// the one self-contained file a link serves: its stylesheets, scripts, fonts and images go inside it.</summary>
/// <remarks>The shared pages are kept in <c>reports\shared.json</c>, by file and account, so signing in with another account shows them unshared.</remarks>
public sealed partial class BrowserModule
{
	/// <summary>Defines the media types of the files a packed page takes in; a page's other files, such as one without an extension, are never
	/// uploaded.</summary>
	private static readonly Dictionary<string, string> PackedTypes = new( StringComparer.OrdinalIgnoreCase )
	{
		[".css"] = "text/css",
		[".js"] = "text/javascript",
		[".mjs"] = "text/javascript",
		[".woff2"] = "font/woff2",
		[".woff"] = "font/woff",
		[".ttf"] = "font/ttf",
		[".otf"] = "font/otf",
		[".png"] = "image/png",
		[".jpg"] = "image/jpeg",
		[".jpeg"] = "image/jpeg",
		[".gif"] = "image/gif",
		[".webp"] = "image/webp",
		[".avif"] = "image/avif",
		[".svg"] = "image/svg+xml",
		[".ico"] = "image/x-icon",
		[".mp4"] = "video/mp4",
		[".webm"] = "video/webm",
		[".mp3"] = "audio/mpeg",
		[".ogg"] = "audio/ogg",
		[".wav"] = "audio/wav",
	};

	/// <summary>Stores the shared pages, once read.</summary>
	private List<SharedPage>? _shared;

	/// <summary>Counts changes to the shared pages, so the Share menu rebuilds.</summary>
	private readonly State<int> _sharedVersion = new( 0 );

	/// <summary>Gets the file the shared pages are kept in.</summary>
	private string SharedIndexPath => Path.Combine( ReportsPath, "shared.json" );

	/// <summary>Finds how a page is shared by an account, or null when it is not.</summary>
	/// <param name="path">The page's file.</param>
	/// <param name="login">The signed-in account.</param>
	internal SharedPage? FindShared( string path, string login )
	{
		_ = _sharedVersion.Value;
		var full = Path.GetFullPath( path );
		return ReadShared().FirstOrDefault( page => page.Login == login && string.Equals( page.Path, full, StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>Records how a page is shared, or forgets it when <paramref name="artifact"/> is null; call on the UI thread.</summary>
	/// <param name="path">The page's file.</param>
	/// <param name="login">The signed-in account.</param>
	/// <param name="artifact">The shared artifact, or null when it no longer is.</param>
	internal void RecordShared( string path, string login, SharedArtifact? artifact )
	{
		var shared = ReadShared();
		var full = Path.GetFullPath( path );
		shared.RemoveAll( page => page.Login == login && string.Equals( page.Path, full, StringComparison.OrdinalIgnoreCase ) );
		if ( artifact is not null )
			shared.Add( new SharedPage( full, login, artifact.Id, artifact.Url, artifact.Visibility ) );
		Directory.CreateDirectory( ReportsPath );
		var temporary = SharedIndexPath + ".tmp";
		File.WriteAllText( temporary, JsonSerializer.Serialize( shared, ReportsJson ) );
		File.Move( temporary, SharedIndexPath, overwrite: true );
		_sharedVersion.Value++;
		UpdateSharedWatch();
	}

	/// <summary>Reads the shared pages once; an empty list when the file is missing or does not parse.</summary>
	private List<SharedPage> ReadShared()
	{
		if ( _shared is not null )
			return _shared;

		try
		{
			_shared = File.Exists( SharedIndexPath ) ? JsonSerializer.Deserialize<List<SharedPage>>( File.ReadAllText( SharedIndexPath ), ReportsJson ) ?? [] : [];
		}
		catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException )
		{
			_shared = [];
		}
		return _shared;
	}

	/// <summary>Packs a page file into one self-contained html file: linked stylesheets and scripts go inside it, and the fonts, images, sounds and videos
	/// they and the page use become <c>data:</c> addresses. Web addresses stay as they are. The page's other files, such as data it fetches, modules it
	/// imports, frames and linked pages, travel inside it too and a small script serves them (<see cref="AddPackedFiles"/>). The style the user chose in the
	/// report's ⚙ panel goes on its body, so the link shows it.</summary>
	/// <param name="path">The page's file.</param>
	internal byte[] PackPage( string path ) => PackShared( path ).Html;

	/// <summary>Packs a page as <see cref="PackPage"/> does, and reports whether it took in answers of a server on this PC, which can change while its
	/// files stay the same.</summary>
	/// <param name="path">The page's file.</param>
	internal (byte[] Html, bool IsLive) PackShared( string path )
	{
		var full = Path.GetFullPath( path );
		var folder = Path.GetDirectoryName( full )!;
		var set = CollectPackedFiles( full, folder );
		var files = set.Files;
		var html = FindStyle( path ) is { } style ? style.Apply( File.ReadAllText( path ) ) : File.ReadAllText( path );
		html = StylesheetLink().Replace( html, match =>
			ReadAttribute( match.Value, "rel" ).Contains( "stylesheet", StringComparison.OrdinalIgnoreCase ) && ResolveFile( folder, ReadAttribute( match.Value, "href" ) ) is { } css
				? $"<style>{PackCss( File.ReadAllText( css ), Path.GetDirectoryName( css )! ).Replace( "</style", "<\\/style", StringComparison.OrdinalIgnoreCase )}</style>"
				: match.Value );
		html = ScriptSource().Replace( html, match =>
			ResolveFile( folder, match.Groups["src"].Value ) is { } script
				? $"<script{match.Groups["before"].Value}{match.Groups["after"].Value}>{RewriteImports( File.ReadAllText( script ), Path.GetDirectoryName( script )!, files ).Replace( "</script", "<\\/script", StringComparison.OrdinalIgnoreCase )}</script>"
				// A script a server on this PC serves runs from the answer the pack took in.
				: Uri.TryCreate( match.Groups["src"].Value, UriKind.Absolute, out var address ) && set.Served.TryGetValue( address.GetLeftPart( UriPartial.Query ), out var served )
					? $"<script{match.Groups["before"].Value}{match.Groups["after"].Value}>{Encoding.UTF8.GetString( served.Bytes ).Replace( "</script", "<\\/script", StringComparison.OrdinalIgnoreCase )}</script>"
					: match.Value );
		html = StyleBlock().Replace( html, match => match.Groups["open"].Value + PackCss( match.Groups["css"].Value, folder ) + "</style>" );
		html = SourceAttribute().Replace( html, match =>
			ResolveFile( folder, WebUtilityDecode( match.Groups["value"].Value ) ) is { } file && ComputeDataUri( file ) is { } data
				? $"{match.Groups["name"].Value}={match.Groups["quote"].Value}{data}{match.Groups["quote"].Value}"
				: match.Value );
		html = InlineScript().Replace( html, match => match.Groups["open"].Value + RewriteImports( match.Groups["js"].Value, folder, files ) + "</script>" );
		return (Encoding.UTF8.GetBytes( AddPackedFiles( html, set ) ), set.Served.Count > 0);
	}

	/// <summary>Turns the files a stylesheet's <c>url()</c>s name into <c>data:</c> addresses, relative to the stylesheet's folder, and puts the stylesheets
	/// its <c>@import</c>s name inside it.</summary>
	private static string PackCss( string css, string folder, int depth = 0 )
	{
		css = CssImport().Replace( css, match => depth < 8 && ResolveFile( folder, match.Groups["value"].Value ) is { } file
			&& file.EndsWith( ".css", StringComparison.OrdinalIgnoreCase ) ? PackCss( File.ReadAllText( file ), Path.GetDirectoryName( file )!, depth + 1 ) : match.Value );
		return CssUrl().Replace( css, match =>
			ResolveFile( folder, match.Groups["value"].Value ) is { } file && ComputeDataUri( file ) is { } data ? $"url(\"{data}\")" : match.Value );
	}

	/// <summary>Finds the file a page's relative or <c>file:</c> address names, or null for a web address, a fragment, or a missing file.</summary>
	private static string? ResolveFile( string folder, string address )
	{
		address = address.Trim();
		if ( address.Length == 0 || address.StartsWith( '#' ) || address.StartsWith( "//", StringComparison.Ordinal ) )
			return null;

		string path;
		if ( Uri.TryCreate( address, UriKind.Absolute, out var absolute ) && absolute.Scheme.Length > 1 )
		{
			if ( !absolute.IsFile )
				return null;

			path = absolute.LocalPath;
		}
		else
		{
			var relative = address.Split( '?', '#' )[0];
			path = Path.GetFullPath( Path.Combine( folder, Uri.UnescapeDataString( relative ).Replace( '/', Path.DirectorySeparatorChar ) ) );
		}
		return File.Exists( path ) ? path : null;
	}

	/// <summary>Encodes a file as a <c>data:</c> address, or returns null for a type a packed page never takes in.</summary>
	private static string? ComputeDataUri( string path ) => PackedTypes.TryGetValue( Path.GetExtension( path ), out var type )
		? $"data:{type};base64,{Convert.ToBase64String( File.ReadAllBytes( path ) )}"
		: null;

	/// <summary>Reads an attribute of one tag, or an empty string.</summary>
	private static string ReadAttribute( string tag, string name ) =>
		Regex.Match( tag, $@"\b{name}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))", RegexOptions.IgnoreCase ) is { Success: true } match ? WebUtilityDecode( match.Groups["v"].Value ) : "";

	/// <summary>Decodes the html entities an attribute's value may hold, such as <c>&amp;amp;</c>.</summary>
	private static string WebUtilityDecode( string value ) => System.Net.WebUtility.HtmlDecode( value );

	/// <summary>Finds a <c>link</c> tag.</summary>
	[GeneratedRegex( @"<link\b[^>]*>", RegexOptions.IgnoreCase )]
	private static partial Regex StylesheetLink();

	/// <summary>Finds an empty <c>script</c> element that loads a file.</summary>
	[GeneratedRegex( @"<script(?<before>\b[^>]*?)\s+src\s*=\s*(?<q>[""'])(?<src>[^""']*)\k<q>(?<after>[^>]*)>\s*</script>", RegexOptions.IgnoreCase )]
	private static partial Regex ScriptSource();

	/// <summary>Finds a <c>style</c> element.</summary>
	[GeneratedRegex( @"(?<open><style\b[^>]*>)(?<css>.*?)</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline )]
	private static partial Regex StyleBlock();

	/// <summary>Finds a quoted address attribute that loads media: <c>src</c>, <c>poster</c>, or an svg image's <c>href</c>.</summary>
	[GeneratedRegex( @"(?<name>\b(?:src|poster|xlink:href))\s*=\s*(?<quote>[""'])(?<value>[^""']*)\k<quote>", RegexOptions.IgnoreCase )]
	private static partial Regex SourceAttribute();

	/// <summary>Finds a stylesheet's <c>url()</c>.</summary>
	[GeneratedRegex( @"url\(\s*(?<q>[""']?)(?<value>[^""')]+)\k<q>\s*\)", RegexOptions.IgnoreCase )]
	private static partial Regex CssUrl();
}

/// <summary>Describes a page shared as a link.</summary>
/// <param name="Path">The page's file.</param>
/// <param name="Login">The account that shared it.</param>
/// <param name="Id">The shared artifact.</param>
/// <param name="Url">Its link.</param>
/// <param name="Visibility">Who can open it.</param>
internal sealed record SharedPage( string Path, string Login, string Id, Uri Url, ArtifactVisibility Visibility );
