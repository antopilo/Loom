using System.Text.Json;
using Goo;

namespace Lokn.Modules.Browser;

/// <summary>Names the pointer transitions forwarded from a Goo <see cref="GpuSurface"/> into a composition-hosted page.</summary>
internal enum BrowserPointerAction
{
	/// <summary>A mouse button was pressed.</summary>
	Down,

	/// <summary>The pointer moved.</summary>
	Move,

	/// <summary>A mouse button was released.</summary>
	Up,

	/// <summary>The pointer left the page surface.</summary>
	Leave,
}

/// <summary>Shows one web page on Lokn's window with the system's web engine: WebView2 (Edge) on Windows (<see cref="WebView2Page"/>), WebKit on macOS
/// (<see cref="WebKitPage"/>). Tabs, history, the address bar, the session and the agent tools are the same on both; only this page differs.</summary>
/// <remarks>Call on the UI thread; events are raised on it too.</remarks>
internal abstract class BrowserPage
{
	/// <summary>Occurs when the page requests a different pointer cursor while hosted in a Goo <see cref="GpuSurface"/>.</summary>
	internal event Action<Cursor>? CursorChanged;

	/// <summary>Gets whether this page renders into a Goo <see cref="GpuSurface"/> instead of a child HWND.</summary>
	internal virtual bool UsesGpuSurface => false;

	/// <summary>Attaches or detaches the page's offscreen composition visual target in GPU surface mode.</summary>
	internal virtual void AttachVisualTarget( object? visualTarget ) { }

	/// <summary>Forwards a Goo pointer event into the page in GPU surface mode.</summary>
	internal virtual void ForwardPointer( PointerEvent e, BrowserPointerAction action, double scaleX, double scaleY ) { }

	/// <summary>Notifies the page that the pointer left its GPU surface.</summary>
	internal virtual void ForwardPointerLeave() { }

	/// <summary>Forwards a Goo mouse wheel event into the page in GPU surface mode.</summary>
	internal virtual void ForwardWheel( WheelEvent e, double scaleX, double scaleY ) { }

	/// <summary>Raises <see cref="CursorChanged"/>.</summary>
	protected void OnCursorChanged( Cursor cursor ) => CursorChanged?.Invoke( cursor );

	/// <summary>Occurs when the page's address changes; the argument tells whether a new document replaced the page rather than the page changing its own address.</summary>
	internal event Action<bool>? SourceChanged;

	/// <summary>Occurs when the page's title changes.</summary>
	internal event Action? TitleChanged;

	/// <summary>Occurs when the page's history changes, so going back or forward may become possible.</summary>
	internal event Action? HistoryChanged;

	/// <summary>Occurs when a main-frame navigation starts or is redirected; setting <see cref="BrowserNavigationStart.Cancel"/> refuses it.</summary>
	internal event Action<BrowserNavigationStart>? NavigationStarting;

	/// <summary>Occurs when the new document of a navigation starts loading.</summary>
	internal event Action? ContentLoading;

	/// <summary>Occurs when the page's document finished parsing.</summary>
	internal event Action? DomContentLoaded;

	/// <summary>Occurs when a main-frame navigation ends, loaded or not.</summary>
	internal event Action<BrowserNavigationEnd>? NavigationCompleted;

	/// <summary>Occurs when the page posts a message to Loom with <c>window.chrome.webview.postMessage</c>; the argument is the message as JSON.</summary>
	internal event Action<string>? MessageReceived;

	/// <summary>Occurs when the page asks to open an address in a new window, which never opens; setting <see cref="BrowserNewWindow.Handled"/> keeps the engine from opening one itself.</summary>
	internal event Action<BrowserNewWindow>? NewWindowRequested;

	/// <summary>Occurs when a key that may be a Loom shortcut is pressed while the page holds the keyboard; setting <see cref="BrowserAccelerator.Handled"/>
	/// keeps it from the page.</summary>
	internal event Action<BrowserAccelerator>? AcceleratorKeyPressed;

	/// <summary>Occurs when the page takes the keyboard.</summary>
	internal event Action? GotFocus;

	/// <summary>Occurs when the page loses the keyboard.</summary>
	internal event Action? LostFocus;

	/// <summary>Gets the address the page shows.</summary>
	internal abstract string Source { get; }

	/// <summary>Gets the page's title.</summary>
	internal abstract string DocumentTitle { get; }

	/// <summary>Gets whether the page's history has a page to go back to.</summary>
	internal abstract bool CanGoBack { get; }

	/// <summary>Gets whether the page's history has a page to go forward to.</summary>
	internal abstract bool CanGoForward { get; }

	/// <summary>Sets the color the page shows before it paints, such as Loom's panel color.</summary>
	internal abstract void SetBackground( Color color );

	/// <summary>Loads an address.</summary>
	internal abstract void Navigate( string address );

	/// <summary>Goes back in history.</summary>
	internal abstract void GoBack();

	/// <summary>Goes forward in history.</summary>
	internal abstract void GoForward();

	/// <summary>Loads the page again.</summary>
	internal abstract void Reload();

	/// <summary>Stops loading.</summary>
	internal abstract void Stop();

	/// <summary>Shows the page at a placement in Lokn's window pixels, or hides it with null.</summary>
	internal abstract void Place( System.Drawing.Rectangle? bounds );

	/// <summary>Gives the page the keyboard.</summary>
	internal abstract void Focus();

	/// <summary>Gives the keyboard to Lokn's window at once, such as before a shortcut the page handed back runs.</summary>
	internal abstract void ReturnKeyboard();

	/// <summary>Gives the keyboard back to Lokn's window when the page, or anything else, still holds it, after a shortcut was handed back.</summary>
	internal abstract void ReclaimKeyboard();

	/// <summary>Gives the keyboard back to Lokn's window after the page was hidden or closed, when the page held it or the system left it on the hidden page.</summary>
	/// <param name="wasFocused">Whether the page reported holding the keyboard before it was hidden or closed.</param>
	internal abstract void ReleaseKeyboard( bool wasFocused );

	/// <summary>Closes the page.</summary>
	internal abstract void Close();

	/// <summary>Adds a script every document of the page runs as it is created, before its own scripts.</summary>
	internal abstract Task AddStartScriptAsync( string script );

	/// <summary>Runs a script in the page and returns its value as JSON, as <c>null</c> for undefined.</summary>
	/// <exception cref="InvalidOperationException">The page closed or navigated away meanwhile.</exception>
	internal abstract Task<string> ExecuteScriptAsync( string script );

	/// <summary>Sends the page a message, given as JSON, which its <c>window.chrome.webview</c> raises as a <c>message</c> event.</summary>
	internal abstract void PostMessage( string json );

	/// <summary>Evaluates a JavaScript expression in the page as an agent's call, awaiting a promise it returns, and returns its value as JSON, or null for undefined.</summary>
	/// <exception cref="InvalidOperationException">The script threw, or the page refused the call or is gone.</exception>
	internal abstract Task<JsonElement?> EvaluateAsync( string expression );

	/// <summary>Clicks with the left mouse button at a point in the page's viewport, in CSS pixels, as a person would.</summary>
	internal abstract Task ClickAsync( double x, double y );

	/// <summary>Moves the mouse to a point in the page's viewport, in CSS pixels.</summary>
	internal abstract Task HoverAsync( double x, double y );

	/// <summary>Types text into the focused element, replacing its selection, as an input method would.</summary>
	internal abstract Task InsertTextAsync( string text );

	/// <summary>Presses and releases one key in the focused element.</summary>
	internal abstract Task PressAsync( BrowserKey key );

	/// <summary>Reads the size of the page's whole content in CSS pixels.</summary>
	internal abstract Task<(double Width, double Height)> ReadContentSizeAsync();

	/// <summary>Captures the page as PNG: the viewport in device pixels without a clip, else the clip, in CSS pixels of the whole page, at its scale.</summary>
	/// <param name="clip">The part of the page to capture, or null for the viewport.</param>
	/// <param name="restoresView">Whether the page's view is given back to the panel afterwards, where capturing beyond the viewport resized it.</param>
	internal abstract Task<byte[]> CaptureAsync( BrowserClip? clip, bool restoresView );

	/// <summary>Saves the page as a PDF file with its backgrounds, without a header and footer, with half-inch margins; returns whether it was saved.</summary>
	internal abstract Task<bool> PrintToPdfAsync( string path );

	/// <summary>Raises <see cref="SourceChanged"/>.</summary>
	protected void OnSourceChanged( bool isNewDocument ) => SourceChanged?.Invoke( isNewDocument );

	/// <summary>Raises <see cref="TitleChanged"/>.</summary>
	protected void OnTitleChanged() => TitleChanged?.Invoke();

	/// <summary>Raises <see cref="HistoryChanged"/>.</summary>
	protected void OnHistoryChanged() => HistoryChanged?.Invoke();

	/// <summary>Raises <see cref="NavigationStarting"/>.</summary>
	protected void OnNavigationStarting( BrowserNavigationStart start ) => NavigationStarting?.Invoke( start );

	/// <summary>Raises <see cref="ContentLoading"/>.</summary>
	protected void OnContentLoading() => ContentLoading?.Invoke();

	/// <summary>Raises <see cref="DomContentLoaded"/>.</summary>
	protected void OnDomContentLoaded() => DomContentLoaded?.Invoke();

	/// <summary>Raises <see cref="NavigationCompleted"/>.</summary>
	protected void OnNavigationCompleted( BrowserNavigationEnd end ) => NavigationCompleted?.Invoke( end );

	/// <summary>Raises <see cref="MessageReceived"/>.</summary>
	protected void OnMessageReceived( string json ) => MessageReceived?.Invoke( json );

	/// <summary>Raises <see cref="NewWindowRequested"/>.</summary>
	protected void OnNewWindowRequested( BrowserNewWindow request ) => NewWindowRequested?.Invoke( request );

	/// <summary>Raises <see cref="AcceleratorKeyPressed"/>.</summary>
	protected void OnAcceleratorKeyPressed( BrowserAccelerator accelerator ) => AcceleratorKeyPressed?.Invoke( accelerator );

	/// <summary>Raises <see cref="GotFocus"/>.</summary>
	protected void OnGotFocus() => GotFocus?.Invoke();

	/// <summary>Raises <see cref="LostFocus"/>.</summary>
	protected void OnLostFocus() => LostFocus?.Invoke();
}

/// <summary>Creates a host's pages with the system's web engine, all sharing the host's cookies, history and caches per settings profile.</summary>
internal abstract class BrowserEngine
{
	/// <summary>Creates a page inside Lokn's window, hidden until placed.</summary>
	/// <param name="parent">Lokn's native window: an HWND on Windows, an NSWindow on macOS.</param>
	/// <param name="profile">The settings profile whose cookies and history the page uses.</param>
	internal abstract Task<BrowserPage> CreatePageAsync( nint parent, string profile );

	/// <summary>Creates a page inside Lokn's window, optionally using visual-hosted composition for Goo <see cref="GpuSurface"/> Z-layering.</summary>
	internal virtual Task<BrowserPage> CreatePageAsync( nint parent, string profile, bool composition ) => CreatePageAsync( parent, profile );

	/// <summary>Describes why a page could not start for the user, or returns null for an error the browser does not expect.</summary>
	internal static string? DescribeFailure( Exception error ) => OperatingSystem.IsMacOS() ? WebKitEngine.DescribeStartFailure( error ) : WebView2Engine.DescribeStartFailure( error );

	/// <summary>Reads the width of a window's client area in the units pages are placed in: physical pixels on Windows, points on macOS.</summary>
	internal static bool TryReadClientWidth( nint window, out double width )
	{
		if ( OperatingSystem.IsMacOS() )
			return WebKitEngine.TryReadWindowWidth( window, out width );

		return WebView2Engine.TryReadWindowWidth( window, out width );
	}
}

/// <summary>Describes a main-frame navigation a page starts.</summary>
/// <param name="uri">Where the navigation goes.</param>
/// <param name="isRedirected">Whether the navigation is a redirect of the one before.</param>
/// <param name="isUserInitiated">Whether a user gesture or Loom's own call started it rather than a page's script.</param>
/// <param name="navigationId">Identifies the navigation, which its redirects and its end share.</param>
internal sealed class BrowserNavigationStart( string uri, bool isRedirected, bool isUserInitiated, ulong navigationId )
{
	/// <summary>Gets where the navigation goes.</summary>
	internal string Uri { get; } = uri;

	/// <summary>Gets whether the navigation is a redirect of the one before.</summary>
	internal bool IsRedirected { get; } = isRedirected;

	/// <summary>Gets whether a user gesture or Loom's own call started it rather than a page's script.</summary>
	internal bool IsUserInitiated { get; } = isUserInitiated;

	/// <summary>Gets the navigation's identifier, which its redirects and its end share.</summary>
	internal ulong NavigationId { get; } = navigationId;

	/// <summary>Gets or sets whether the navigation is refused.</summary>
	internal bool Cancel { get; set; }
}

/// <summary>Describes how a main-frame navigation ended.</summary>
/// <param name="NavigationId">The navigation's identifier, as it started.</param>
/// <param name="IsSuccess">Whether the page loaded.</param>
/// <param name="HttpStatusCode">The response's HTTP status, or 0 for none.</param>
/// <param name="ErrorStatus">Why it failed, named as WebView2 names its web errors, such as <c>HostNameNotResolved</c>.</param>
internal readonly record struct BrowserNavigationEnd( ulong NavigationId, bool IsSuccess, int HttpStatusCode, string ErrorStatus );

/// <summary>Describes an address a page asks to open in a new window.</summary>
/// <param name="uri">The address.</param>
internal sealed class BrowserNewWindow( string uri )
{
	/// <summary>Gets the address.</summary>
	internal string Uri { get; } = uri;

	/// <summary>Gets or sets whether Loom took the request, so the engine opens no window of its own.</summary>
	internal bool Handled { get; set; }
}

/// <summary>Describes a key pressed while a page holds the keyboard that may be a Loom shortcut.</summary>
/// <param name="key">The key.</param>
/// <param name="modifiers">The modifiers held.</param>
internal sealed class BrowserAccelerator( Key key, KeyModifiers modifiers )
{
	/// <summary>Gets the key.</summary>
	internal Key Key { get; } = key;

	/// <summary>Gets the modifiers held.</summary>
	internal KeyModifiers Modifiers { get; } = modifiers;

	/// <summary>Gets or sets whether Loom took the key, which keeps it from the page.</summary>
	internal bool Handled { get; set; }
}

/// <summary>Describes a key agents press, for each engine.</summary>
/// <param name="Key">The DOM key value.</param>
/// <param name="Code">The DOM code.</param>
/// <param name="VirtualKey">The Windows virtual key.</param>
/// <param name="MacKeyCode">The macOS virtual key code.</param>
/// <param name="MacCharacters">The characters a macOS key event carries for the key, such as an arrow's function key character.</param>
/// <param name="Text">The text the key types, or an empty string.</param>
internal readonly record struct BrowserKey( string Key, string Code, int VirtualKey, ushort MacKeyCode, string MacCharacters, string Text );

/// <summary>Describes a part of a page to capture, in CSS pixels of the whole page.</summary>
/// <param name="X">The left edge.</param>
/// <param name="Y">The top edge.</param>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
/// <param name="Scale">How many image pixels each CSS pixel becomes.</param>
internal readonly record struct BrowserClip( double X, double Y, double Width, double Height, double Scale );
