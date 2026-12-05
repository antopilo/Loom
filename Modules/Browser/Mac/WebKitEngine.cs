using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Lokn.Modules.Browser;

/// <summary>Creates a host's pages with WebKit on macOS: one persistent website data store per settings profile, so cookies, history and caches stay
/// per profile like WebView2's profiles, and a paired host's pages connect through its session's proxy.</summary>
/// <remarks>WebKit keeps its stores under <c>~/Library/WebKit</c>, not in the host's data folder; the folder lists the stores' identifiers instead, so
/// removing the host removes them (<see cref="RemoveStores"/>). Each store's identifier derives from the data folder and the profile, so a bare
/// instance's pages never share the user's cookies.</remarks>
/// <param name="dataPath">The host's data folder (<see cref="BrowserModule.ComputeDataPath"/>).</param>
/// <param name="proxy">The SOCKS5 proxy the pages connect through, as <c>socks5://127.0.0.1:port</c>, or null for none.</param>
[SupportedOSPlatform( "macos" )]
internal sealed partial class WebKitEngine( string dataPath, string? proxy ) : BrowserEngine
{
	/// <summary>Defines the file in a host's data folder that lists its WebKit stores, one identifier per line.</summary>
	private const string StoresFile = "webkit-stores.txt";

	/// <summary>Defines the rules that block a page's subresources at loopback addresses, which a paired host's pages would otherwise load from this Mac;
	/// its documents are refused by the page itself (<see cref="WebKitPage.IsLoopback"/>). WebKit's rules have no alternation, so each host form is a rule.</summary>
	private const string LoopbackRules = """
		[
			{ "trigger": { "url-filter": "^[a-z]+://localhost[:/]", "url-filter-is-case-sensitive": false, "resource-type": ["image", "style-sheet", "script", "font", "raw", "svg-document", "media", "popup", "ping", "fetch", "websocket", "other"] }, "action": { "type": "block" } },
			{ "trigger": { "url-filter": "^[a-z]+://[^/]*\\.localhost[:/]", "url-filter-is-case-sensitive": false, "resource-type": ["image", "style-sheet", "script", "font", "raw", "svg-document", "media", "popup", "ping", "fetch", "websocket", "other"] }, "action": { "type": "block" } },
			{ "trigger": { "url-filter": "^[a-z]+://127\\.", "resource-type": ["image", "style-sheet", "script", "font", "raw", "svg-document", "media", "popup", "ping", "fetch", "websocket", "other"] }, "action": { "type": "block" } },
			{ "trigger": { "url-filter": "^[a-z]+://\\[::1\\]", "resource-type": ["image", "style-sheet", "script", "font", "raw", "svg-document", "media", "popup", "ping", "fetch", "websocket", "other"] }, "action": { "type": "block" } },
			{ "trigger": { "url-filter": "^[a-z]+://0\\.0\\.0\\.0[:/]", "resource-type": ["image", "style-sheet", "script", "font", "raw", "svg-document", "media", "popup", "ping", "fetch", "websocket", "other"] }, "action": { "type": "block" } }
		]
		""";

	/// <summary>Stores the compiled loopback rules once compiling started, retained, shared by every paired host's pages.</summary>
	private static Task<nint>? _loopbackRules;

	/// <summary>Stores each profile's website data store, retained, by profile.</summary>
	private readonly Dictionary<string, nint> _stores = new( StringComparer.Ordinal );

	/// <summary>Creates a page in Lokn's window, in the profile's website data store.</summary>
	/// <exception cref="InvalidOperationException">The window has no content view, or the host's pages need a proxy this macOS cannot set.</exception>
	/// <remarks>A paired host's pages never reach this Mac's loopback: WebKit sends loopback addresses past any proxy, so they are refused (<see cref="LoopbackRules"/>).</remarks>
	internal override async Task<BrowserPage> CreatePageAsync( nint parent, string profile )
	{
		var rules = proxy is null ? 0 : await (_loopbackRules ??= CompileLoopbackRules());
		using var pool = ObjC.StartPool();
		return new WebKitPage( parent, ReadStore( profile ), rules );
	}

	/// <summary>Describes why a page could not start, or returns null for an error WebKit does not raise.</summary>
	internal static string? DescribeStartFailure( Exception error ) => error is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException
		? $"The browser could not start: {error.Message}"
		: null;

	/// <summary>Reads the width of a window's content area in backing pixels, the units pages are placed in, so they land on whole pixels like WebView2's.</summary>
	internal static bool TryReadWindowWidth( nint window, out double width )
	{
		using var pool = ObjC.StartPool();
		var view = ObjC.Send( window, "contentView" );
		width = view == 0 ? 0 : ObjC.SendRectResult( view, "bounds" ).Size.Width * ObjC.SendDouble( window, "backingScaleFactor" );
		return width > 0;
	}

	/// <summary>Removes the WebKit stores a removed host's data folder lists; a store a page still uses stays.</summary>
	internal static void RemoveStores( string folder )
	{
		string[] identifiers;
		try
		{
			identifiers = File.ReadAllLines( Path.Combine( folder, StoresFile ) );
		}
		catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException )
		{
			return;
		}

		if ( !OperatingSystem.IsMacOSVersionAtLeast( 14 ) )
			return;

		using var pool = ObjC.StartPool();
		foreach ( var line in identifiers )
		{
			if ( !Guid.TryParse( line, out var identifier ) )
				continue;

			var uuid = CreateUuid( identifier );
			ObjC.Send( ObjC.Class( "WKWebsiteDataStore" ), "removeDataStoreForIdentifier:completionHandler:", uuid, ObjC.CreateBlock( RemovedAddress, null ) );
			ObjC.Release( uuid );
		}
	}

	/// <summary>Returns a profile's website data store, creating it on first use: persistent and the profile's own from macOS 14, the default store before.</summary>
	/// <exception cref="InvalidOperationException">The host's pages need a proxy, which macOS sets on a store only from version 14.</exception>
	private nint ReadStore( string profile )
	{
		if ( _stores.TryGetValue( profile, out var existing ) )
			return existing;

		nint store;
		if ( OperatingSystem.IsMacOSVersionAtLeast( 14 ) )
		{
			var identifier = ComputeIdentifier( dataPath, profile );
			Record( identifier );
			var uuid = CreateUuid( identifier );
			store = ObjC.Send( ObjC.Class( "WKWebsiteDataStore" ), "dataStoreForIdentifier:", uuid );
			ObjC.Release( uuid );
			if ( proxy is not null )
				ObjC.Send( store, "setProxyConfigurations:", CreateProxies( proxy ) );
		}
		else if ( proxy is null )
		{
			store = ObjC.Send( ObjC.Class( "WKWebsiteDataStore" ), "defaultDataStore" );
		}
		else
		{
			throw new InvalidOperationException( "Showing a paired host's pages needs macOS 14 or later." );
		}

		_stores[profile] = ObjC.Retain( store );
		return store;
	}

	/// <summary>Compiles <see cref="LoopbackRules"/> into WebKit's rule store.</summary>
	/// <exception cref="InvalidOperationException">WebKit refused the rules.</exception>
	private static Task<nint> CompileLoopbackRules()
	{
		using var pool = ObjC.StartPool();
		var completion = new TaskCompletionSource<nint>( TaskCreationOptions.RunContinuationsAsynchronously );
		var store = ObjC.Send( ObjC.Class( "WKContentRuleListStore" ), "defaultStore" );
		ObjC.Send( store, "compileContentRuleListForIdentifier:encodedContentRuleList:completionHandler:", ObjC.String( "loom-paired-loopback" ), ObjC.String( LoopbackRules ),
			WebKitClasses.CreateCompletion( ( rules, error ) =>
			{
				if ( rules == 0 )
					completion.TrySetException( new InvalidOperationException( $"Its rules for the host's pages were refused: {(error == 0 ? "no rules" : ObjC.DescribeError( error ))}" ) );
				else
					completion.TrySetResult( ObjC.Retain( rules ) );
			} ) );
		return completion.Task;
	}

	/// <summary>Lists a store's identifier in the host's data folder, creating the folder, unless it is listed already.</summary>
	private void Record( Guid identifier )
	{
		Directory.CreateDirectory( dataPath );
		var path = Path.Combine( dataPath, StoresFile );
		var text = identifier.ToString();
		if ( !File.Exists( path ) || !File.ReadAllLines( path ).Contains( text, StringComparer.OrdinalIgnoreCase ) )
			File.AppendAllLines( path, [text] );
	}

	/// <summary>Computes a store's identifier from the data folder and the profile, the same every start.</summary>
	private static Guid ComputeIdentifier( string path, string profile )
	{
		Span<byte> hash = stackalloc byte[32];
		SHA256.HashData( Encoding.UTF8.GetBytes( $"{Path.GetFullPath( path )}\n{profile}" ), hash );
		// A name-based UUID: version 5's bits over a SHA-256 hash.
		hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
		hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
		return new Guid( hash[..16], bigEndian: true );
	}

	/// <summary>Creates an NSUUID, owned by the caller.</summary>
	private static unsafe nint CreateUuid( Guid identifier )
	{
		Span<byte> bytes = stackalloc byte[16];
		identifier.TryWriteBytes( bytes, bigEndian: true, out _ );
		fixed ( byte* pointer = bytes )
			return ObjC.Send( ObjC.Send( ObjC.Class( "NSUUID" ), "alloc" ), "initWithUUIDBytes:", (nint)pointer );
	}

	/// <summary>Creates the proxy configurations that send every connection of a store's pages, loopback included, to a SOCKS5 proxy, autoreleased.</summary>
	/// <exception cref="InvalidOperationException">The proxy is not a SOCKS5 address.</exception>
	private static nint CreateProxies( string server )
	{
		if ( !Uri.TryCreate( server, UriKind.Absolute, out var uri ) || uri.Scheme != "socks5" )
			throw new InvalidOperationException( $"Its proxy {server} is not a SOCKS5 proxy." );

		var endpoint = nw_endpoint_create_host( uri.Host, uri.Port.ToString( System.Globalization.CultureInfo.InvariantCulture ) );
		var configuration = nw_proxy_config_create_socksv5( endpoint );
		ObjC.Release( endpoint );
		var proxies = ObjC.Send( ObjC.Class( "NSArray" ), "arrayWithObject:", configuration );
		ObjC.Release( configuration );
		return proxies;
	}

	/// <summary>Gets the invoke function of the block a store removal completes with.</summary>
	private static unsafe nint RemovedAddress => (nint)(delegate* unmanaged<nint, nint, void>)&Removed;

	/// <summary>Frees the block a store removal completed with; a store in use reports an error and stays.</summary>
	[UnmanagedCallersOnly]
	private static void Removed( nint block, nint error ) => ObjC.FreeBlock( block );

	/// <summary>Creates a network endpoint for a host and port.</summary>
	[LibraryImport( "/System/Library/Frameworks/Network.framework/Network", StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint nw_endpoint_create_host( string host, string port );

	/// <summary>Creates a SOCKS5 proxy configuration for an endpoint.</summary>
	[LibraryImport( "/System/Library/Frameworks/Network.framework/Network" )]
	private static partial nint nw_proxy_config_create_socksv5( nint endpoint );
}
