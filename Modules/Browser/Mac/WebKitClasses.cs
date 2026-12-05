using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Lokn.Core;

namespace Lokn.Modules.Browser;

/// <summary>Defines the Objective-C classes the WebKit pages need, once per load of the module: a web view that reports keyboard focus, and a delegate
/// that receives WebKit's navigation, UI, script message, download and observation callbacks and passes them to the page (<see cref="WebKitPage"/>).</summary>
/// <remarks>The callbacks are unmanaged entry points; each finds its page by the delegate or view WebKit names, and never lets an exception reach WebKit.</remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe class WebKitClasses
{
	/// <summary>Defines WebKit's error code for a script that threw.</summary>
	internal const long ScriptThrew = 4;

	/// <summary>Defines WebKit's error code for a script value it cannot return, such as a promise.</summary>
	internal const long ResultUnsupported = 5;

	/// <summary>Defines the web view properties the delegate observes: the title, and whether history goes back and forward.</summary>
	internal static readonly string[] ObservedKeys = ["title", "canGoBack", "canGoForward"];

	/// <summary>Stores where each download is saved, by its WKDownload, until it ends.</summary>
	private static readonly Dictionary<nint, string> Downloads = [];

	/// <summary>Gets the web view class.</summary>
	internal static nint WebView { get; } = ObjC.DefineClass( "WKWebView", "LoknWebView", [],
	[
		("becomeFirstResponder", (nint)(delegate* unmanaged<nint, nint, byte>)&BecomeFirstResponder, "B@:"),
		("resignFirstResponder", (nint)(delegate* unmanaged<nint, nint, byte>)&ResignFirstResponder, "B@:"),
	] );

	/// <summary>Gets the delegate class.</summary>
	internal static nint Delegate { get; } = ObjC.DefineClass( "NSObject", "LoknWebDelegate", ["WKNavigationDelegate", "WKUIDelegate", "WKScriptMessageHandler", "WKDownloadDelegate"],
	[
		("webView:decidePolicyForNavigationAction:decisionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DecideAction, "v@:@@@?"),
		("webView:decidePolicyForNavigationResponse:decisionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DecideResponse, "v@:@@@?"),
		("webView:didStartProvisionalNavigation:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&Started, "v@:@@"),
		("webView:didReceiveServerRedirectForProvisionalNavigation:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&Redirected, "v@:@@"),
		("webView:didCommitNavigation:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&Committed, "v@:@@"),
		("webView:didFinishNavigation:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&Finished, "v@:@@"),
		("webView:didFailProvisionalNavigation:withError:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&FailedProvisional, "v@:@@@"),
		("webView:didFailNavigation:withError:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&Failed, "v@:@@@"),
		("_webView:navigation:didSameDocumentNavigation:", (nint)(delegate* unmanaged<nint, nint, nint, nint, long, void>)&SameDocument, "v@:@@q"),
		("webViewWebContentProcessDidTerminate:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Terminated, "v@:@"),
		("webView:navigationResponse:didBecomeDownload:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&BecameDownload, "v@:@@@"),
		("webView:navigationAction:didBecomeDownload:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&BecameDownload, "v@:@@@"),
		("download:decideDestinationUsingResponse:suggestedFilename:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&DecideDestination, "v@:@@@@?"),
		("downloadDidFinish:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&DownloadFinished, "v@:@"),
		("download:didFailWithError:resumeData:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&DownloadFailed, "v@:@@@"),
		("userContentController:didReceiveScriptMessage:", (nint)(delegate* unmanaged<nint, nint, nint, nint, void>)&Received, "v@:@@"),
		("observeValueForKeyPath:ofObject:change:context:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&Observed, "v@:@@@^v"),
		("webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint>)&CreateWebView, "@@:@@@@"),
		("webView:runJavaScriptAlertPanelWithMessage:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&Alert, "v@:@@@@?"),
		("webView:runJavaScriptConfirmPanelWithMessage:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&Confirm, "v@:@@@@?"),
		("webView:runJavaScriptTextInputPanelWithPrompt:defaultText:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, void>)&Prompt, "v@:@@@@@?"),
		("webView:runOpenPanelWithParameters:initiatedByFrame:completionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&OpenPanel, "v@:@@@@?"),
		("printOperationDidRun:success:contextInfo:", (nint)(delegate* unmanaged<nint, nint, nint, byte, nint, void>)&Printed, "v@:@B^v"),
	] );

	/// <summary>Gets the delegate every download reports to, which lives as long as the module, so a download outlives its page.</summary>
	private static nint DownloadDelegate { get; } = ObjC.Send( ObjC.Send( Delegate, "alloc" ), "init" );

	/// <summary>Gets whether WebKit's defaults for Loom are registered: no automatic spelling correction, whose panel runs its own event loop and stops
	/// Goo until the next key, and which Edge does not do either; misspellings are still underlined.</summary>
	internal static bool HasDefaults { get; } = RegisterDefaults();

	/// <summary>Gets the name pages see after WebKit's in the user agent: Safari's version, so sites serve what they serve Safari.</summary>
	internal static string SafariVersion { get; } = ReadSafariVersion();

	/// <summary>Runs a script in a web view's page world, calling back with its result and error, either of which may be nil.</summary>
	internal static void Evaluate( nint webView, string script, Action<nint, nint>? done ) =>
		ObjC.Send( webView, "evaluateJavaScript:completionHandler:", ObjC.String( script ), ObjC.CreateBlock( CompletedAddress, done ) );

	/// <summary>Runs a script as the body of an async function in a web view's page world, with named string arguments, calling back with its result and error.</summary>
	internal static void CallAsync( nint webView, string body, Dictionary<string, string>? arguments, Action<nint, nint> done )
	{
		var dictionary = ObjC.Send( ObjC.Class( "NSMutableDictionary" ), "dictionary" );
		foreach ( var (name, value) in arguments ?? [] )
			ObjC.Send( dictionary, "setObject:forKey:", ObjC.String( value ), ObjC.String( name ) );
		ObjC.Send( webView, "callAsyncJavaScript:arguments:inFrame:inContentWorld:completionHandler:", ObjC.String( body ), dictionary, 0,
			ObjC.Send( ObjC.Class( "WKContentWorld" ), "pageWorld" ), ObjC.CreateBlock( CompletedAddress, done ) );
	}

	/// <summary>Creates a one-shot completion block for a system call that answers with a result and an error, either of which may be nil.</summary>
	internal static nint CreateCompletion( Action<nint, nint> done ) => ObjC.CreateBlock( CompletedAddress, done );

	/// <summary>Converts a script's result to JSON as WebView2 returns it: <c>null</c> for nil or a value JSON cannot hold.</summary>
	internal static string ToJson( nint value )
	{
		var serializer = ObjC.Class( "NSJSONSerialization" );
		if ( value == 0 || ObjC.IsKindOf( value, "NSNull" ) )
			return "null";

		// Fragments allowed, so a single string, number or boolean is JSON too, and slashes as they are, as WebView2 writes them.
		var data = ObjC.Send( serializer, "dataWithJSONObject:options:error:", value, 4 | 8, 0 );
		return data == 0 ? "null" : System.Text.Encoding.UTF8.GetString( ObjC.ReadData( data ) );
	}

	/// <summary>Reads what a thrown script error says, as <c>Error: message</c>.</summary>
	internal static string ReadScriptError( nint error )
	{
		var message = ObjC.ReadString( ObjC.Send( ObjC.Send( error, "userInfo" ), "objectForKey:", ObjC.String( "WKJavaScriptExceptionMessage" ) ) );
		return message ?? ObjC.DescribeError( error );
	}

	/// <summary>Names a load error as WebView2 names its web errors.</summary>
	internal static string DescribeStatus( string? domain, long code ) => domain != "NSURLErrorDomain" ? (domain == "WebKitErrorDomain" && code == 102 ? "OperationCanceled" : "Unknown") : code switch
	{
		-999 => "OperationCanceled",
		-1001 => "Timeout",
		-1003 or -1006 => "HostNameNotResolved",
		-1004 => "CannotConnect",
		-1005 => "ConnectionAborted",
		-1009 or -1018 or -1020 => "Disconnected",
		-1007 => "RedirectFailed",
		-1011 => "ErrorHttpInvalidServerResponse",
		-1201 => "CertificateExpired",
		-1202 or -1203 or -1204 or -1205 or -1206 => "CertificateIsInvalid",
		-1200 => "ServerUnreachable",
		_ => "Unknown",
	};

	/// <summary>Builds the page shown in place of one that could not load, in Loom's theme: what failed and why.</summary>
	internal static string ComputeErrorPage( string address, string reason )
	{
		var theme = Theme.Current;
		static string Hex( Goo.Color color ) => $"#{(int)Math.Round( color.R * 255 ):x2}{(int)Math.Round( color.G * 255 ):x2}{(int)Math.Round( color.B * 255 ):x2}";
		var host = Uri.TryCreate( address, UriKind.Absolute, out var uri ) && uri.Host.Length > 0 ? uri.Host : address;
		return $$"""
			<!doctype html><html><head><meta charset="utf-8"><title>{{Escape( host )}}</title>
			<style>html{background:{{Hex( theme.Panel )}};color:{{Hex( theme.Text )}};font:14px -apple-system,system-ui,sans-serif}
			main{max-width:560px;margin:18vh auto;padding:0 24px}h1{font-size:22px;font-weight:600;margin:0 0 12px}p{color:{{Hex( theme.Muted )}};line-height:1.5;margin:0 0 8px;overflow-wrap:anywhere}</style></head>
			<body><main><h1>Can't reach this page</h1><p>{{Escape( reason )}}</p><p>{{Escape( address )}}</p></main></body></html>
			""";
	}

	/// <summary>Escapes text for HTML.</summary>
	private static string Escape( string text ) => System.Net.WebUtility.HtmlEncode( text );

	/// <summary>Registers WebKit's defaults for Loom, below any the user set; see <see cref="HasDefaults"/>.</summary>
	private static bool RegisterDefaults()
	{
		using var pool = ObjC.StartPool();
		var defaults = ObjC.Send( ObjC.Class( "NSDictionary" ), "dictionaryWithObject:forKey:", ObjC.Boolean( false ), ObjC.String( "WebAutomaticSpellingCorrectionEnabled" ) );
		ObjC.Send( ObjC.Send( ObjC.Class( "NSUserDefaults" ), "standardUserDefaults" ), "registerDefaults:", defaults );
		return true;
	}

	/// <summary>Reads Safari's version from its bundle, or a recent one.</summary>
	private static string ReadSafariVersion()
	{
		using var pool = ObjC.StartPool();
		var bundle = ObjC.Send( ObjC.Class( "NSBundle" ), "bundleWithPath:", ObjC.String( "/Applications/Safari.app" ) );
		var version = bundle == 0 ? null : ObjC.ReadString( ObjC.Send( bundle, "objectForInfoDictionaryKey:", ObjC.String( "CFBundleShortVersionString" ) ) );
		return $"Version/{version ?? "18.0"} Safari/605.1.15";
	}

	/// <summary>Gets the invoke function of the blocks scripts complete with.</summary>
	private static nint CompletedAddress => (nint)(delegate* unmanaged<nint, nint, nint, void>)&Completed;

	/// <summary>Calls back with a script's result and error, then frees the block.</summary>
	[UnmanagedCallersOnly]
	private static void Completed( nint block, nint result, nint error )
	{
		using var callback = ObjC.EnterCallback();
		try
		{
			(ObjC.ReadBlockTarget( block ) as Action<nint, nint>)?.Invoke( result, error );
		}
		catch ( Exception failure )
		{
			WebKitPage.ReportError?.Invoke( failure );
		}
		finally
		{
			ObjC.FreeBlock( block );
		}
	}

	/// <summary>Calls the superclass, then reports that the page took the keyboard.</summary>
	[UnmanagedCallersOnly]
	private static byte BecomeFirstResponder( nint self, nint command )
	{
		var isTaken = ObjC.SendSuperBool( self, ObjC.Class( "WKWebView" ), "becomeFirstResponder" );
		if ( isTaken )
			WebKitPage.Dispatch( self, page => page.UpdateGotFocus() );
		return isTaken ? (byte)1 : (byte)0;
	}

	/// <summary>Calls the superclass, then reports that the page lost the keyboard.</summary>
	[UnmanagedCallersOnly]
	private static byte ResignFirstResponder( nint self, nint command )
	{
		var isGiven = ObjC.SendSuperBool( self, ObjC.Class( "WKWebView" ), "resignFirstResponder" );
		if ( isGiven )
			WebKitPage.Dispatch( self, page => page.UpdateLostFocus() );
		return isGiven ? (byte)1 : (byte)0;
	}

	/// <summary>Decides a navigation's policy with its page; WebKit requires the handler to be called, so it always is.</summary>
	[UnmanagedCallersOnly]
	private static void DecideAction( nint self, nint command, nint webView, nint action, nint handler )
	{
		long policy = 1;
		WebKitPage.Dispatch( self, page => policy = page.DecideAction( action ) );
		ObjC.CallBlock( handler, (nint)policy );
	}

	/// <summary>Decides a response's policy with its page; the handler is always called.</summary>
	[UnmanagedCallersOnly]
	private static void DecideResponse( nint self, nint command, nint webView, nint response, nint handler )
	{
		long policy = 1;
		WebKitPage.Dispatch( self, page => policy = page.DecideResponse( response ) );
		ObjC.CallBlock( handler, (nint)policy );
	}

	/// <summary>Passes on a provisional navigation's start.</summary>
	[UnmanagedCallersOnly]
	private static void Started( nint self, nint command, nint webView, nint navigation ) => WebKitPage.Dispatch( self, page => page.UpdateStarted( navigation ) );

	/// <summary>Passes on a redirect.</summary>
	[UnmanagedCallersOnly]
	private static void Redirected( nint self, nint command, nint webView, nint navigation ) => WebKitPage.Dispatch( self, page => page.UpdateRedirected( navigation ) );

	/// <summary>Passes on a commit.</summary>
	[UnmanagedCallersOnly]
	private static void Committed( nint self, nint command, nint webView, nint navigation ) => WebKitPage.Dispatch( self, page => page.UpdateCommitted() );

	/// <summary>Passes on a finished load.</summary>
	[UnmanagedCallersOnly]
	private static void Finished( nint self, nint command, nint webView, nint navigation ) => WebKitPage.Dispatch( self, page => page.UpdateFinished( navigation ) );

	/// <summary>Passes on a load that failed before it committed.</summary>
	[UnmanagedCallersOnly]
	private static void FailedProvisional( nint self, nint command, nint webView, nint navigation, nint error ) =>
		WebKitPage.Dispatch( self, page => page.UpdateFailed( navigation, error, isProvisional: true ) );

	/// <summary>Passes on a load that failed after it committed.</summary>
	[UnmanagedCallersOnly]
	private static void Failed( nint self, nint command, nint webView, nint navigation, nint error ) =>
		WebKitPage.Dispatch( self, page => page.UpdateFailed( navigation, error, isProvisional: false ) );

	/// <summary>Passes on an address change within the page.</summary>
	[UnmanagedCallersOnly]
	private static void SameDocument( nint self, nint command, nint webView, nint navigation, long type ) => WebKitPage.Dispatch( self, page => page.UpdateSameDocument() );

	/// <summary>Passes on the end of the page's web content process.</summary>
	[UnmanagedCallersOnly]
	private static void Terminated( nint self, nint command, nint webView ) => WebKitPage.Dispatch( self, page => page.UpdateTerminated() );

	/// <summary>Sends a new download's progress to the module's download delegate.</summary>
	[UnmanagedCallersOnly]
	private static void BecameDownload( nint self, nint command, nint webView, nint source, nint download ) => ObjC.Send( download, "setDelegate:", DownloadDelegate );

	/// <summary>Saves a download in Downloads under its suggested name, numbered when the name is taken.</summary>
	[UnmanagedCallersOnly]
	private static void DecideDestination( nint self, nint command, nint download, nint response, nint filename, nint handler )
	{
		using var callback = ObjC.EnterCallback();
		nint url = 0;
		try
		{
			var folder = Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.UserProfile ), "Downloads" );
			Directory.CreateDirectory( folder );
			var name = Path.GetFileName( ObjC.ReadString( filename ) ?? "" );
			if ( name.Length == 0 )
				name = "download";

			var path = Path.Combine( folder, name );
			for ( var copy = 2; File.Exists( path ) || Directory.Exists( path ); copy++ )
				path = Path.Combine( folder, $"{Path.GetFileNameWithoutExtension( name )} ({copy}){Path.GetExtension( name )}" );
			Downloads[download] = path;
			url = ObjC.FileUrl( path );
		}
		catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException )
		{
			// Without a folder to save in, the download is cancelled.
		}

		ObjC.CallBlock( handler, url );
	}

	/// <summary>Bounces the Downloads stack in the Dock for a finished download, as Safari does.</summary>
	[UnmanagedCallersOnly]
	private static void DownloadFinished( nint self, nint command, nint download )
	{
		using var callback = ObjC.EnterCallback();
		if ( !Downloads.Remove( download, out var path ) )
			return;

		var center = ObjC.Send( ObjC.Class( "NSDistributedNotificationCenter" ), "defaultCenter" );
		ObjC.Send( center, "postNotificationName:object:", ObjC.String( "com.apple.DownloadFileFinished" ), ObjC.String( path ) );
	}

	/// <summary>Forgets a failed download.</summary>
	[UnmanagedCallersOnly]
	private static void DownloadFailed( nint self, nint command, nint download, nint error, nint resumeData ) => Downloads.Remove( download );

	/// <summary>Passes on a page's message.</summary>
	[UnmanagedCallersOnly]
	private static void Received( nint self, nint command, nint controller, nint message ) => WebKitPage.Dispatch( self, page => page.UpdateMessage( message ) );

	/// <summary>Passes on a change of an observed property.</summary>
	[UnmanagedCallersOnly]
	private static void Observed( nint self, nint command, nint keyPath, nint instance, nint change, nint context ) =>
		WebKitPage.Dispatch( self, page => page.UpdateObserved( ObjC.ReadString( keyPath ) ) );

	/// <summary>Opens a new window's address as a new tab instead, and creates no web view.</summary>
	[UnmanagedCallersOnly]
	private static nint CreateWebView( nint self, nint command, nint webView, nint configuration, nint action, nint features )
	{
		WebKitPage.Dispatch( self, page => page.UpdateNewWindow( action ) );
		return 0;
	}

	/// <summary>Shows a page's alert as a sheet on Loom's window.</summary>
	[UnmanagedCallersOnly]
	private static void Alert( nint self, nint command, nint webView, nint message, nint frame, nint handler ) =>
		WebKitDialogs.ShowAlert( webView, message, frame, ObjC.CopyBlock( handler ) );

	/// <summary>Shows a page's confirmation as a sheet on Loom's window.</summary>
	[UnmanagedCallersOnly]
	private static void Confirm( nint self, nint command, nint webView, nint message, nint frame, nint handler ) =>
		WebKitDialogs.ShowConfirm( webView, message, frame, ObjC.CopyBlock( handler ) );

	/// <summary>Shows a page's text prompt as a sheet on Loom's window.</summary>
	[UnmanagedCallersOnly]
	private static void Prompt( nint self, nint command, nint webView, nint prompt, nint text, nint frame, nint handler ) =>
		WebKitDialogs.ShowPrompt( webView, prompt, text, frame, ObjC.CopyBlock( handler ) );

	/// <summary>Shows the file chooser of a page's file input as a sheet on Loom's window.</summary>
	[UnmanagedCallersOnly]
	private static void OpenPanel( nint self, nint command, nint webView, nint parameters, nint frame, nint handler ) =>
		WebKitDialogs.ShowOpenPanel( webView, parameters, ObjC.CopyBlock( handler ) );

	/// <summary>Completes a PDF export with whether it was saved.</summary>
	[UnmanagedCallersOnly]
	private static void Printed( nint self, nint command, nint operation, byte success, nint context )
	{
		var handle = GCHandle.FromIntPtr( context );
		var completion = (TaskCompletionSource<bool>)handle.Target!;
		handle.Free();
		completion.TrySetResult( success != 0 );
	}
}
