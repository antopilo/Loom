using System.Runtime.Versioning;
using System.Text.Json;
using Goo;

namespace Lokn.Modules.Browser;

/// <summary>Shows a page with a WKWebView, a subview of Lokn's window over Goo's own view, and drives it for agents with WebKit's own means: scripts,
/// native mouse and keyboard events, snapshots and PDF rendering.</summary>
/// <remarks>
/// WebKit's navigation delegate, its UI delegate and script messages arrive through <see cref="WebKitClasses"/>, which finds the page by its views.
/// Its events are mapped to WebView2's: a navigation starts once it is provisional, so a page's own same-document changes never count as one; a failed
/// load commits an error page at the failed address, as Edge does, so the tab shows where it failed. Pages talk to Loom through the same
/// <c>window.chrome.webview</c> as on Windows: Loom's own scripts get it in an isolated world, and local files, such as reports, in the page itself.
/// Call on the main thread, Goo's UI thread.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal sealed partial class WebKitPage : BrowserPage
{
	/// <summary>Defines the name of the message handler <c>window.chrome.webview.postMessage</c> sends through.</summary>
	internal const string MessageHandler = "loom";

	/// <summary>Defines the name of the message handler Loom's page script reports the page's own events through.</summary>
	internal const string EventHandler = "loomPage";

	/// <summary>Defines the content world Loom's own page scripts run in, apart from the page's scripts.</summary>
	private const string LoomWorld = "loom";

	/// <summary>Defines the script that gives a world <c>window.chrome.webview</c>, as WebView2 does, over WebKit's message handlers.</summary>
	private const string BridgeScript = """
		(() => {
			if (window.chrome && window.chrome.webview)
				return;
			const handlers = window.webkit && window.webkit.messageHandlers;
			if (!handlers || !handlers.loom)
				return;
			const target = new EventTarget();
			const webview = {
				postMessage: message => handlers.loom.postMessage(JSON.stringify(message)),
				addEventListener: (type, listener, options) => target.addEventListener(type, listener, options),
				removeEventListener: (type, listener, options) => target.removeEventListener(type, listener, options),
			};
			Object.defineProperty(webview, 'loomDispatch', { value: data => target.dispatchEvent(new MessageEvent('message', { data })) });
			window.chrome = window.chrome || {};
			window.chrome.webview = webview;
			if (handlers.loomPage)
				document.addEventListener('DOMContentLoaded', () => handlers.loomPage.postMessage('DOMContentLoaded'));
		})();
		""";

	/// <summary>Defines the script that gives a local file, such as a report, <c>window.chrome.webview</c> in its own world, which the report kit talks to Loom with;
	/// a web page keeps a window like Safari's, since sites tell browsers apart by <c>window.chrome</c>.</summary>
	private const string FileBridgeScript = "if (location.protocol === 'file:') " + BridgeScript;

	/// <summary>Defines WebKit's navigation types that a person or Loom starts: a link, a form, history and reload.</summary>
	private static readonly HashSet<long> PersonTypes = [0, 1, 2, 3, 4];

	/// <summary>Stores every open page by its web view and by its delegate, which WebKit's callbacks name.</summary>
	private static readonly Dictionary<nint, WebKitPage> Pages = [];

	/// <summary>Stores Lokn's window.</summary>
	private readonly nint _window;

	/// <summary>Stores the web view, retained.</summary>
	private readonly nint _webView;

	/// <summary>Stores the delegate that receives WebKit's callbacks for this page, retained.</summary>
	private readonly nint _delegate;

	/// <summary>Stores the content world Loom's own scripts run in.</summary>
	private readonly nint _loomWorld;

	/// <summary>Stores each provisional navigation's identifier by its WKNavigation.</summary>
	private readonly Dictionary<nint, ulong> _navigations = [];

	/// <summary>Stores, per error page being shown, the failed navigation's identifier and how it failed.</summary>
	private readonly Dictionary<nint, (ulong Id, string Status)> _errorPages = [];

	/// <summary>Stores the address the page shows, as WebView2's <c>Source</c>: committed, not one still loading.</summary>
	private string _source = "about:blank";

	/// <summary>Stores the identifier the next navigation gets.</summary>
	private ulong _nextNavigationId = 1;

	/// <summary>Stores the HTTP status of the main frame's latest response.</summary>
	private int _httpStatus;

	/// <summary>Tracks whether Loom's own call, such as a typed address, starts the next navigation.</summary>
	private bool _isOwnCall;

	/// <summary>Tracks whether the latest main-frame navigation the page decided on was a person's or Loom's, not a script's.</summary>
	private bool _isUserInitiated;

	/// <summary>Tracks the error page's address being loaded in place of a failed navigation, or null.</summary>
	private (string Address, ulong Id, string Status)? _loadingError;

	/// <summary>Tracks whether the page refuses loopback addresses, as a paired host's does, since WebKit sends them past the host's proxy to this Mac.</summary>
	private readonly bool _blocksLoopback;

	/// <summary>Tracks whether the page is closed.</summary>
	private bool _isClosed;

	/// <summary>Creates a hidden web view in Lokn's window over a website data store.</summary>
	/// <param name="window">Lokn's NSWindow.</param>
	/// <param name="store">The profile's website data store.</param>
	/// <param name="loopbackRules">The rules that block loopback subresources, for a paired host's pages, which also refuse loopback documents; zero for this PC's.</param>
	/// <exception cref="InvalidOperationException">The window has no content view.</exception>
	internal WebKitPage( nint window, nint store, nint loopbackRules )
	{
		_blocksLoopback = loopbackRules != 0;
		_window = window;
		ObjC.UiContext ??= SynchronizationContext.Current;
		_ = WebKitClasses.HasDefaults;
		var content = ObjC.Send( window, "contentView" );
		if ( content == 0 )
			throw new InvalidOperationException( "Loom's window has no view to show pages in." );

		var configuration = ObjC.Send( ObjC.Send( ObjC.Class( "WKWebViewConfiguration" ), "alloc" ), "init" );
		ObjC.Send( configuration, "setWebsiteDataStore:", store );
		ObjC.Send( configuration, "setApplicationNameForUserAgent:", ObjC.String( WebKitClasses.SafariVersion ) );
		var preferences = ObjC.Send( configuration, "preferences" );
		// Edge lets the user inspect a page; WebKit's inspector opens from the page's context menu with this.
		ObjC.Send( preferences, "setValue:forKey:", ObjC.Boolean( true ), ObjC.String( "developerExtrasEnabled" ) );
		if ( ObjC.RespondsTo( preferences, "setShouldPrintBackgrounds:" ) )
			ObjC.SendFlag( preferences, "setShouldPrintBackgrounds:", true );

		_delegate = ObjC.Send( ObjC.Send( WebKitClasses.Delegate, "alloc" ), "init" );
		_loomWorld = ObjC.Send( ObjC.Class( "WKContentWorld" ), "worldWithName:", ObjC.String( LoomWorld ) );
		var page = ObjC.Send( ObjC.Class( "WKContentWorld" ), "pageWorld" );
		var scripts = ObjC.Send( configuration, "userContentController" );
		ObjC.Send( scripts, "addScriptMessageHandler:contentWorld:name:", _delegate, page, ObjC.String( MessageHandler ) );
		ObjC.Send( scripts, "addScriptMessageHandler:contentWorld:name:", _delegate, _loomWorld, ObjC.String( MessageHandler ) );
		ObjC.Send( scripts, "addScriptMessageHandler:contentWorld:name:", _delegate, _loomWorld, ObjC.String( EventHandler ) );
		AddScript( scripts, BridgeScript, _loomWorld );
		AddScript( scripts, FileBridgeScript, page );
		if ( loopbackRules != 0 )
			ObjC.Send( scripts, "addContentRuleList:", loopbackRules );

		_webView = ObjC.SendInit( ObjC.Send( WebKitClasses.WebView, "alloc" ), "initWithFrame:configuration:", default, configuration );
		ObjC.Release( configuration );
		Pages[_webView] = this;
		Pages[_delegate] = this;
		ObjC.Send( _webView, "setNavigationDelegate:", _delegate );
		ObjC.Send( _webView, "setUIDelegate:", _delegate );
		ObjC.SendFlag( _webView, "setAllowsBackForwardNavigationGestures:", true );
		ObjC.SendFlag( _webView, "setAllowsMagnification:", true );
		if ( ObjC.RespondsTo( _webView, "setInspectable:" ) )
			ObjC.SendFlag( _webView, "setInspectable:", true );
		// The page is transparent where it paints nothing, so the color behind it shows, as WebView2's default background does.
		ObjC.Send( _webView, "setValue:forKey:", ObjC.Boolean( false ), ObjC.String( "drawsBackground" ) );
		ObjC.SendFlag( _webView, "setHidden:", true );
		foreach ( var key in WebKitClasses.ObservedKeys )
			ObjC.Send( _webView, "addObserver:forKeyPath:options:context:", _delegate, ObjC.String( key ), 0, 0 );

		// Kept a fixed distance from the window's top while it resizes, until the panel places it again.
		ObjC.Send( _webView, "setAutoresizingMask:", ObjC.SendBool( content, "isFlipped" ) ? 0 : 8 );
		ObjC.Send( content, "addSubview:", _webView );
		WebKitInput.Attach();
	}

	/// <summary>Gets or sets what reports an error a WebKit callback raised, which cannot pass back through WebKit; set by the module while it runs.</summary>
	internal static Action<Exception>? ReportError { get; set; }

	/// <inheritdoc/>
	internal override string Source => _source;

	/// <inheritdoc/>
	internal override string DocumentTitle
	{
		get
		{
			using var pool = ObjC.StartPool();
			return ObjC.ReadString( ObjC.Send( _webView, "title" ) ) ?? "";
		}
	}

	/// <inheritdoc/>
	internal override bool CanGoBack => ObjC.SendBool( _webView, "canGoBack" );

	/// <inheritdoc/>
	internal override bool CanGoForward => ObjC.SendBool( _webView, "canGoForward" );

	/// <summary>Gets the web view.</summary>
	internal nint WebView => _webView;

	/// <summary>Gets Lokn's window the page is in.</summary>
	internal nint Window => _window;

	/// <inheritdoc/>
	internal override unsafe void SetBackground( Color color )
	{
		using var pool = ObjC.StartPool();
		var background = ((delegate* unmanaged<nint, nint, double, double, double, double, nint>)ObjC.MsgSend)(
			ObjC.Class( "NSColor" ), ObjC.Sel( "colorWithSRGBRed:green:blue:alpha:" ), color.R / 255.0, color.G / 255.0, color.B / 255.0, 1 );
		ObjC.Send( _webView, "setUnderPageBackgroundColor:", background );
		ObjC.SendFlag( _webView, "setWantsLayer:", true );
		ObjC.Send( ObjC.Send( _webView, "layer" ), "setBackgroundColor:", ObjC.Send( background, "CGColor" ) );
	}

	/// <inheritdoc/>
	/// <remarks>A local file is read from the disk with access to every folder, as a page Edge shows can reach any file.</remarks>
	internal override void Navigate( string address )
	{
		using var pool = ObjC.StartPool();
		var url = ObjC.Url( address );
		if ( url == 0 )
			return;

		_isOwnCall = true;
		if ( ObjC.SendBool( url, "isFileURL" ) )
			ObjC.Send( _webView, "loadFileURL:allowingReadAccessToURL:", url, ObjC.FileUrl( "/" ) );
		else
			ObjC.Send( _webView, "loadRequest:", ObjC.Send( ObjC.Class( "NSURLRequest" ), "requestWithURL:", url ) );
	}

	/// <inheritdoc/>
	internal override void GoBack()
	{
		_isOwnCall = true;
		ObjC.Send( _webView, "goBack" );
	}

	/// <inheritdoc/>
	internal override void GoForward()
	{
		_isOwnCall = true;
		ObjC.Send( _webView, "goForward" );
	}

	/// <inheritdoc/>
	internal override void Reload()
	{
		_isOwnCall = true;
		ObjC.Send( _webView, "reload" );
	}

	/// <inheritdoc/>
	internal override void Stop() => ObjC.Send( _webView, "stopLoading" );

	/// <inheritdoc/>
	/// <remarks>The placement is in the window's backing pixels from its top left, which the content view's points and direction convert.</remarks>
	internal override void Place( System.Drawing.Rectangle? bounds )
	{
		using var pool = ObjC.StartPool();
		if ( bounds is not { } placement )
		{
			ObjC.SendFlag( _webView, "setHidden:", true );
			return;
		}

		var content = ObjC.Send( _window, "contentView" );
		var scale = ObjC.SendDouble( _window, "backingScaleFactor" );
		var height = ObjC.SendRectResult( content, "bounds" ).Size.Height;
		var top = placement.Top / scale;
		var size = new CGSize( placement.Width / scale, placement.Height / scale );
		var y = ObjC.SendBool( content, "isFlipped" ) ? top : height - top - size.Height;
		ObjC.SendRect( _webView, "setFrame:", new CGRect( new CGPoint( placement.Left / scale, y ), size ) );
		ObjC.SendFlag( _webView, "setHidden:", false );
	}

	/// <inheritdoc/>
	internal override void Focus() => ObjC.SendBool( _window, "makeFirstResponder:", _webView );

	/// <inheritdoc/>
	/// <remarks>SDL reads the keyboard through its own text field while Goo edits text, else through the window.</remarks>
	internal override void ReturnKeyboard()
	{
		using var pool = ObjC.StartPool();
		ObjC.SendBool( _window, "makeFirstResponder:", WebKitInput.FindTextField( _window ) );
	}

	/// <inheritdoc/>
	internal override void ReclaimKeyboard()
	{
		if ( WebKitInput.IsPageFocused( _window ) )
			ReturnKeyboard();
	}

	/// <inheritdoc/>
	internal override void ReleaseKeyboard( bool wasFocused )
	{
		if ( wasFocused || HasKeyboard )
			ReclaimKeyboard();
	}

	/// <summary>Gets whether this page holds the keyboard.</summary>
	internal bool HasKeyboard => !_isClosed && WebKitInput.Holds( _window, _webView );

	/// <inheritdoc/>
	internal override void Close()
	{
		if ( _isClosed )
			return;

		using var pool = ObjC.StartPool();
		_isClosed = true;
		var hadKeyboard = WebKitInput.Holds( _window, _webView );
		foreach ( var key in WebKitClasses.ObservedKeys )
			ObjC.Send( _webView, "removeObserver:forKeyPath:", _delegate, ObjC.String( key ) );
		var scripts = ObjC.Send( ObjC.Send( _webView, "configuration" ), "userContentController" );
		ObjC.Send( scripts, "removeAllScriptMessageHandlers" );
		ObjC.Send( _webView, "setNavigationDelegate:", 0 );
		ObjC.Send( _webView, "setUIDelegate:", 0 );
		ObjC.Send( _webView, "stopLoading" );
		ObjC.Send( _webView, "removeFromSuperview" );
		if ( hadKeyboard )
			ReturnKeyboard();
		Pages.Remove( _webView );
		Pages.Remove( _delegate );
		ObjC.Release( _webView );
		ObjC.Release( _delegate );
		WebKitInput.Detach();
	}

	/// <inheritdoc/>
	/// <remarks>The script runs in Loom's own world, where it has <c>window.chrome.webview</c> without the page seeing it.</remarks>
	internal override Task AddStartScriptAsync( string script )
	{
		using var pool = ObjC.StartPool();
		AddScript( ObjC.Send( ObjC.Send( _webView, "configuration" ), "userContentController" ), script, _loomWorld );
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	/// <remarks>Like WebView2's, a script that throws or returns a value JSON cannot hold, such as a promise, returns <c>null</c>.</remarks>
	internal override Task<string> ExecuteScriptAsync( string script )
	{
		using var pool = ObjC.StartPool();
		var completion = new TaskCompletionSource<string>( TaskCreationOptions.RunContinuationsAsynchronously );
		if ( _isClosed )
		{
			completion.SetException( new InvalidOperationException( "The page is closed." ) );
			return completion.Task;
		}

		WebKitClasses.Evaluate( _webView, script, ( result, error ) =>
		{
			if ( error == 0 )
				completion.TrySetResult( WebKitClasses.ToJson( result ) );
			else if ( ObjC.SendLong( error, "code" ) is WebKitClasses.ScriptThrew or WebKitClasses.ResultUnsupported )
				completion.TrySetResult( "null" );
			else
				completion.TrySetException( new InvalidOperationException( ObjC.DescribeError( error ) ) );
		} );
		return completion.Task;
	}

	/// <inheritdoc/>
	internal override void PostMessage( string json )
	{
		if ( _isClosed )
			return;

		using var pool = ObjC.StartPool();
		WebKitClasses.Evaluate( _webView, $"window.chrome?.webview?.loomDispatch?.({json})", null );
	}

	/// <inheritdoc/>
	/// <remarks>The expression is evaluated as a script in the page's world, so statements work as in DevTools; a page whose security policy refuses
	/// <c>eval</c> runs it as an expression instead.</remarks>
	internal override async Task<JsonElement?> EvaluateAsync( string expression )
	{
		var arguments = new Dictionary<string, string> { ["script"] = expression };
		var (value, error) = await CallAsync( "const value = await (0, eval)(script);\nreturn value === undefined ? undefined : JSON.stringify(value);", arguments );
		if ( error is not null && error.Contains( "unsafe-eval", StringComparison.Ordinal ) )
			(value, error) = await CallAsync( $"const value = await (\n{expression}\n);\nreturn value === undefined ? undefined : JSON.stringify(value);", null );
		if ( error is not null )
			throw new InvalidOperationException( "The script threw " + error );

		if ( value is null )
			return null;

		using var document = JsonDocument.Parse( value );
		return document.RootElement.Clone();
	}

	/// <summary>Runs a script as the body of an async function in the page's world and returns its string result, or how it threw.</summary>
	/// <exception cref="InvalidOperationException">The page is closed or refused the call.</exception>
	private Task<(string? Value, string? Error)> CallAsync( string body, Dictionary<string, string>? arguments )
	{
		using var pool = ObjC.StartPool();
		var completion = new TaskCompletionSource<(string?, string?)>( TaskCreationOptions.RunContinuationsAsynchronously );
		if ( _isClosed )
		{
			completion.SetException( new InvalidOperationException( "The tab's page is not running." ) );
			return completion.Task;
		}

		WebKitClasses.CallAsync( _webView, body, arguments, ( result, error ) =>
		{
			if ( error == 0 )
				completion.TrySetResult( (ObjC.IsKindOf( result, "NSString" ) ? ObjC.ReadString( result ) : null, null) );
			else if ( ObjC.SendLong( error, "code" ) == WebKitClasses.ScriptThrew )
				completion.TrySetResult( (null, WebKitClasses.ReadScriptError( error )) );
			else
				completion.TrySetException( new InvalidOperationException( $"The page refused the script: {ObjC.DescribeError( error )}" ) );
		} );
		return completion.Task;
	}

	/// <summary>Raises the page's events for a WebKit callback, reporting an error it raises rather than letting it reach WebKit.</summary>
	internal static void Dispatch( nint key, Action<WebKitPage> action )
	{
		using var callback = ObjC.EnterCallback();
		try
		{
			if ( Pages.TryGetValue( key, out var page ) && !page._isClosed )
				action( page );
		}
		catch ( Exception error )
		{
			// An exception must not unwind through WebKit's frames, which would end the process.
			ReportError?.Invoke( error );
		}
	}

	/// <summary>Returns the open page whose web view is, or holds, a view, or null.</summary>
	internal static WebKitPage? FindByView( nint view )
	{
		foreach ( var page in Pages.Values )
		{
			if ( !page._isClosed && (view == page._webView || (ObjC.IsKindOf( view, "NSView" ) && ObjC.SendBool( view, "isDescendantOf:", page._webView ))) )
				return page;
		}

		return null;
	}

	/// <summary>Raises a key the page holds that may be a Loom shortcut, and reports whether Loom took it.</summary>
	internal bool TakeAccelerator( Key key, KeyModifiers modifiers )
	{
		var accelerator = new BrowserAccelerator( key, modifiers );
		OnAcceleratorKeyPressed( accelerator );
		return accelerator.Handled;
	}

	/// <summary>Raises that the page took the keyboard.</summary>
	internal void UpdateGotFocus() => OnGotFocus();

	/// <summary>Raises that the page lost the keyboard.</summary>
	internal void UpdateLostFocus() => OnLostFocus();

	/// <summary>Decides whether a navigation may go ahead: a command-click or middle click opens a new tab, an address only another app opens goes to it, and a download downloads.</summary>
	/// <returns>WebKit's policy: 0 cancels, 1 allows, 2 downloads.</returns>
	internal long DecideAction( nint action )
	{
		var request = ObjC.Send( action, "request" );
		var address = ObjC.ReadUrl( ObjC.Send( request, "URL" ) ) ?? "";
		var frame = ObjC.Send( action, "targetFrame" );
		var isMain = frame != 0 && ObjC.SendBool( frame, "isMainFrame" );
		var type = ObjC.SendLong( action, "navigationType" );
		if ( ObjC.RespondsTo( action, "shouldPerformDownload" ) && ObjC.SendBool( action, "shouldPerformDownload" ) )
			return 2;
		var isRefused = _blocksLoopback && IsLoopback( address );
		if ( !isMain )
			return isRefused ? 0 : 1;

		if ( _loadingError is { } failed && failed.Address == address )
			return 1;

		var isOwnCall = _isOwnCall;
		_isOwnCall = false;
		var flags = ObjC.SendLong( action, "modifierFlags" );
		if ( type == 0 && ((flags & WebKitInput.CommandFlag) != 0 || ObjC.SendLong( action, "buttonNumber" ) == 2) )
		{
			OnNewWindowRequested( new BrowserNewWindow( address ) );
			return 0;
		}

		if ( isRefused )
		{
			RefuseLoopback( address );
			return 0;
		}

		var url = ObjC.Send( request, "URL" );
		var scheme = ObjC.ReadString( ObjC.Send( url, "scheme" ) ) ?? "";
		if ( scheme is not ("about" or "data" or "blob" or "javascript") && !ObjC.SendBool( ObjC.Class( "WKWebView" ), "handlesURLScheme:", ObjC.String( scheme ) ) )
		{
			// Mail, phone and app links open in their app, as Edge offers to.
			if ( isOwnCall || type == 0 )
				ObjC.SendBool( ObjC.Send( ObjC.Class( "NSWorkspace" ), "sharedWorkspace" ), "openURL:", url );
			return 0;
		}

		_isUserInitiated = isOwnCall || PersonTypes.Contains( type )
			|| (ObjC.RespondsTo( action, "_isUserInitiated" ) && ObjC.SendBool( action, "_isUserInitiated" ));
		return 1;
	}

	/// <summary>Decides what to do with a response: a main-frame response the page cannot show, or one marked as an attachment, downloads; records the
	/// main frame's HTTP status.</summary>
	/// <returns>WebKit's policy: 1 allows, 2 downloads.</returns>
	internal long DecideResponse( nint navigationResponse )
	{
		var response = ObjC.Send( navigationResponse, "response" );
		var isMain = ObjC.SendBool( navigationResponse, "isForMainFrame" );
		var isHttp = ObjC.IsKindOf( response, "NSHTTPURLResponse" );
		if ( isMain )
			_httpStatus = isHttp ? (int)ObjC.SendLong( response, "statusCode" ) : 0;

		var disposition = isHttp ? ObjC.ReadString( ObjC.Send( response, "valueForHTTPHeaderField:", ObjC.String( "Content-Disposition" ) ) ) : null;
		var isAttachment = disposition is not null && disposition.TrimStart().StartsWith( "attachment", StringComparison.OrdinalIgnoreCase );
		return isAttachment || !ObjC.SendBool( navigationResponse, "canShowMIMEType" ) ? 2 : 1;
	}

	/// <summary>Raises the start of a provisional navigation, or continues an error page's, which is part of the navigation that failed.</summary>
	internal void UpdateStarted( nint navigation )
	{
		var address = ObjC.ReadUrl( ObjC.Send( _webView, "URL" ) ) ?? "";
		if ( _loadingError is { } failed && failed.Address == address )
		{
			_loadingError = null;
			_errorPages[navigation] = (failed.Id, failed.Status);
			return;
		}

		var id = _nextNavigationId++;
		_navigations[navigation] = id;
		_httpStatus = 0;
		var start = new BrowserNavigationStart( address, isRedirected: false, _isUserInitiated, id );
		OnNavigationStarting( start );
		if ( start.Cancel )
			ObjC.Send( _webView, "stopLoading" );
	}

	/// <summary>Raises a redirect of a provisional navigation.</summary>
	internal void UpdateRedirected( nint navigation )
	{
		if ( !_navigations.TryGetValue( navigation, out var id ) )
			return;

		var start = new BrowserNavigationStart( ObjC.ReadUrl( ObjC.Send( _webView, "URL" ) ) ?? "", isRedirected: true, _isUserInitiated, id );
		OnNavigationStarting( start );
		if ( start.Cancel )
			ObjC.Send( _webView, "stopLoading" );
	}

	/// <summary>Raises a new document's commit: its address, and that its content loads.</summary>
	internal void UpdateCommitted()
	{
		_source = ObjC.ReadUrl( ObjC.Send( _webView, "URL" ) ) ?? _source;
		OnSourceChanged( true );
		OnContentLoading();
		OnHistoryChanged();
	}

	/// <summary>Raises an address change within the page, such as a script's history entry or a fragment.</summary>
	internal void UpdateSameDocument()
	{
		var address = ObjC.ReadUrl( ObjC.Send( _webView, "URL" ) ) ?? _source;
		if ( address == _source )
			return;

		_source = address;
		OnSourceChanged( false );
		OnHistoryChanged();
	}

	/// <summary>Raises the end of a navigation that loaded, or of the error page shown for one that failed, once the page's title arrived too.</summary>
	/// <remarks>WebKit sets the title after the load ends, where WebView2 has it before.</remarks>
	internal void UpdateFinished( nint navigation )
	{
		if ( _errorPages.Remove( navigation, out var failed ) )
			_ = CompleteAsync( new( failed.Id, false, 0, failed.Status ) );
		else if ( _navigations.Remove( navigation, out var id ) )
			_ = CompleteAsync( new( id, true, _httpStatus, "Unknown" ) );
	}

	/// <summary>Raises a navigation's end after a script's round trip through the page, by which the page's title arrived.</summary>
	private async Task CompleteAsync( BrowserNavigationEnd end )
	{
		try
		{
			await ExecuteScriptAsync( "0" );
		}
		catch ( InvalidOperationException )
		{
			// The page closed or its content process ended meanwhile; the navigation still ended.
		}

		if ( !_isClosed )
			OnNavigationCompleted( end );
	}

	/// <summary>Raises the end of a navigation that failed. A load that could not reach its page shows an error page at its address first, as Edge
	/// does; one that was cancelled, replaced or became a download ends where the page is.</summary>
	/// <param name="navigation">The navigation.</param>
	/// <param name="error">How it failed.</param>
	/// <param name="isProvisional">Whether it failed before its document committed.</param>
	internal void UpdateFailed( nint navigation, nint error, bool isProvisional )
	{
		if ( _errorPages.Remove( navigation, out var shown ) )
		{
			OnNavigationCompleted( new( shown.Id, false, 0, shown.Status ) );
			return;
		}

		if ( !_navigations.Remove( navigation, out var id ) )
			return;

		var domain = ObjC.ReadString( ObjC.Send( error, "domain" ) );
		var code = ObjC.SendLong( error, "code" );
		var status = WebKitClasses.DescribeStatus( domain, code );
		var address = ObjC.ReadString( ObjC.Send( ObjC.Send( error, "userInfo" ), "objectForKey:", ObjC.String( "NSErrorFailingURLStringKey" ) ) );
		if ( !isProvisional || status == "OperationCanceled" || domain != "NSURLErrorDomain" || address is null || ObjC.Url( address ) is not (var url and not 0) )
		{
			OnNavigationCompleted( new( id, false, 0, status ) );
			return;
		}

		_loadingError = (ObjC.ReadUrl( url ) ?? address, id, status);
		var request = ObjC.Send( ObjC.Class( "NSURLRequest" ), "requestWithURL:", url );
		ObjC.Send( _webView, "loadSimulatedRequest:responseHTMLString:", request, ObjC.String( WebKitClasses.ComputeErrorPage( address, ObjC.DescribeError( error ) ) ) );
	}

	/// <summary>Reports whether an address is at a loopback host, such as <c>localhost</c>, <c>*.localhost</c>, <c>127.0.0.1</c> or <c>[::1]</c>.</summary>
	internal static bool IsLoopback( string address ) => Uri.TryCreate( address, UriKind.Absolute, out var uri ) && uri.Host.Length > 0
		&& (uri.IsLoopback || uri.Host.EndsWith( ".localhost", StringComparison.OrdinalIgnoreCase ) || uri.Host == "0.0.0.0");

	/// <summary>Shows a refused loopback address of a paired host's page as a failed navigation with an error page that says why.</summary>
	private void RefuseLoopback( string address )
	{
		var id = _nextNavigationId++;
		OnNavigationStarting( new BrowserNavigationStart( address, isRedirected: false, isUserInitiated: true, id ) );
		var url = ObjC.Url( address );
		_loadingError = (ObjC.ReadUrl( url ) ?? address, id, "CannotConnect");
		var page = WebKitClasses.ComputeErrorPage( address,
			"This Mac cannot open the paired host's local pages: macOS sends loopback addresses past the connection to the host, so they would reach this Mac instead." );
		// A load cannot start while WebKit decides on another, so it starts once the decision returned.
		var request = ObjC.Retain( ObjC.Send( ObjC.Class( "NSURLRequest" ), "requestWithURL:", url ) );
		ObjC.UiContext?.Post( _ =>
		{
			using var pool = ObjC.StartPool();
			if ( !_isClosed )
				ObjC.Send( _webView, "loadSimulatedRequest:responseHTMLString:", request, ObjC.String( page ) );
			ObjC.Release( request );
		}, null );
	}

	/// <summary>Raises a page's message to Loom, given as JSON, or the end of its document's parsing; only the main frame's count.</summary>
	internal void UpdateMessage( nint message )
	{
		if ( !ObjC.SendBool( ObjC.Send( message, "frameInfo" ), "isMainFrame" ) )
			return;

		var name = ObjC.ReadString( ObjC.Send( message, "name" ) );
		var body = ObjC.Send( message, "body" );
		if ( name == EventHandler )
		{
			if ( ObjC.ReadString( body ) == "DOMContentLoaded" )
				OnDomContentLoaded();
		}
		else if ( name == MessageHandler && ObjC.IsKindOf( body, "NSString" ) && ObjC.ReadString( body ) is { } json )
		{
			OnMessageReceived( json );
		}
	}

	/// <summary>Raises a change of the page's title or history.</summary>
	internal void UpdateObserved( string? key )
	{
		if ( key == "title" )
			OnTitleChanged();
		else
			OnHistoryChanged();
	}

	/// <summary>Raises a request to open an address in a new window, which opens a new tab instead.</summary>
	internal void UpdateNewWindow( nint action )
	{
		var address = ObjC.ReadUrl( ObjC.Send( ObjC.Send( action, "request" ), "URL" ) );
		if ( address is { Length: > 0 } )
			OnNewWindowRequested( new BrowserNewWindow( address ) );
	}

	/// <summary>Loads the page again after its web content process ended, as Edge's page offers to.</summary>
	internal void UpdateTerminated() => ObjC.Send( _webView, "reload" );

	/// <summary>Adds a script every main-frame document runs as it is created, in a content world.</summary>
	private static void AddScript( nint scripts, string source, nint world )
	{
		var script = ObjC.Send( ObjC.Send( ObjC.Class( "WKUserScript" ), "alloc" ), "initWithSource:injectionTime:forMainFrameOnly:inContentWorld:",
			ObjC.String( source ), 0, 1, world );
		ObjC.Send( scripts, "addUserScript:", script );
		ObjC.Release( script );
	}
}
