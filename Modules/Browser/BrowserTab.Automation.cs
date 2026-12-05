using System.Text.Json;

namespace Lokn.Modules.Browser;

/// <summary>Drives a tab's page for agents: scripts, real pointer and keyboard input, navigation waits and screenshots (<see cref="BrowserPage"/>).</summary>
/// <remarks>Call on the UI thread while the page runs; continuations return to it.</remarks>
internal sealed partial class BrowserTab
{
	/// <summary>Defines how long a navigation may take to finish before a call returns without waiting for it, in milliseconds.</summary>
	internal const int LoadTimeoutMs = 30_000;

	/// <summary>Defines how long a script may run before its call returns an error, in milliseconds.</summary>
	private const int ScriptTimeoutMs = 30_000;

	/// <summary>Defines the tallest full-page screenshot in CSS pixels, so an endless page stays a readable image.</summary>
	private const double MaxCaptureHeight = 16_000;

	/// <summary>Maps the key names agents press to their DOM key and code, Windows virtual key, macOS key code and characters, and the text the key types.</summary>
	private static readonly Dictionary<string, BrowserKey> Keys = new( StringComparer.OrdinalIgnoreCase )
	{
		["Enter"] = new( "Enter", "Enter", 13, 36, "\r", "\r" ),
		["Tab"] = new( "Tab", "Tab", 9, 48, "\t", "" ),
		["Escape"] = new( "Escape", "Escape", 27, 53, "\u001b", "" ),
		["Backspace"] = new( "Backspace", "Backspace", 8, 51, "\u007f", "" ),
		["Delete"] = new( "Delete", "Delete", 46, 117, "\uf728", "" ),
		["Space"] = new( " ", "Space", 32, 49, " ", " " ),
		["ArrowUp"] = new( "ArrowUp", "ArrowUp", 38, 126, "\uf700", "" ),
		["ArrowDown"] = new( "ArrowDown", "ArrowDown", 40, 125, "\uf701", "" ),
		["ArrowLeft"] = new( "ArrowLeft", "ArrowLeft", 37, 123, "\uf702", "" ),
		["ArrowRight"] = new( "ArrowRight", "ArrowRight", 39, 124, "\uf703", "" ),
		["Home"] = new( "Home", "Home", 36, 115, "\uf729", "" ),
		["End"] = new( "End", "End", 35, 119, "\uf72b", "" ),
		["PageUp"] = new( "PageUp", "PageUp", 33, 116, "\uf72c", "" ),
		["PageDown"] = new( "PageDown", "PageDown", 34, 121, "\uf72d", "" ),
	};

	/// <summary>Gets the names of the keys <see cref="PressAsync"/> accepts.</summary>
	internal static IEnumerable<string> KeyNames => Keys.Keys;

	/// <summary>Gets how the latest navigation ended, such as "loaded" or "failed: HostNameNotResolved", or empty before one finished.</summary>
	internal string LastLoad { get; private set; } = "";

	/// <summary>Gets the running page.</summary>
	private BrowserPage RunningPage => Page ?? throw new InvalidOperationException( "The tab's page is not running." );

	/// <summary>Evaluates a JavaScript expression in the page, awaiting a promise it returns, and returns its value as JSON, or null for undefined.</summary>
	/// <exception cref="InvalidOperationException">The script threw, ran too long, or the page is gone.</exception>
	internal async Task<JsonElement?> EvaluateAsync( string expression, CancellationToken cancellation )
	{
		var call = RunningPage.EvaluateAsync( expression );
		var finished = await Task.WhenAny( call, Task.Delay( ScriptTimeoutMs, cancellation ) );
		cancellation.ThrowIfCancellationRequested();
		if ( finished != call )
			throw new InvalidOperationException( $"The script was still running after {ScriptTimeoutMs / 1000} seconds." );

		return await call;
	}

	/// <summary>Runs an action that may navigate the page, then waits for that navigation to finish.</summary>
	/// <param name="action">Starts what may navigate, such as a click.</param>
	/// <param name="startMs">How long a navigation may take to start before the action counts as not navigating.</param>
	/// <param name="cancellation">Stops waiting.</param>
	/// <returns>How the navigation ended, "still loading" after <see cref="LoadTimeoutMs"/>, or null when none started.</returns>
	internal async Task<string?> RunNavigationAsync( Func<Task> action, int startMs, CancellationToken cancellation )
	{
		var page = RunningPage;
		var started = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var completed = new TaskCompletionSource<string>( TaskCreationOptions.RunContinuationsAsynchronously );
		void Start( BrowserNavigationStart e ) => started.TrySetResult();
		void Complete( BrowserNavigationEnd e ) => completed.TrySetResult( DescribeLoad( e ) );
		page.NavigationStarting += Start;
		page.NavigationCompleted += Complete;
		try
		{
			await action();
			var first = await Task.WhenAny( started.Task, completed.Task, Task.Delay( startMs, cancellation ) );
			cancellation.ThrowIfCancellationRequested();
			if ( first != started.Task && first != completed.Task )
				return null;

			var end = await Task.WhenAny( completed.Task, Task.Delay( LoadTimeoutMs, cancellation ) );
			cancellation.ThrowIfCancellationRequested();
			return end == completed.Task ? await completed.Task : "still loading";
		}
		finally
		{
			page.NavigationStarting -= Start;
			page.NavigationCompleted -= Complete;
		}
	}

	/// <summary>Clicks with the left mouse button at a point in the page's viewport, in CSS pixels, as a person would.</summary>
	internal Task ClickAsync( double x, double y ) => RunningPage.ClickAsync( x, y );

	/// <summary>Moves the mouse to a point in the page's viewport, in CSS pixels.</summary>
	internal Task HoverAsync( double x, double y ) => RunningPage.HoverAsync( x, y );

	/// <summary>Types text into the focused element, replacing its selection, as an input method would.</summary>
	internal Task InsertTextAsync( string text ) => RunningPage.InsertTextAsync( text );

	/// <summary>Presses and releases one named key in the focused element.</summary>
	/// <exception cref="ArgumentException">The key is not one of <see cref="KeyNames"/>.</exception>
	internal Task PressAsync( string name )
	{
		if ( !Keys.TryGetValue( name, out var key ) )
			throw new ArgumentException( $"Unknown key {name}; use one of {string.Join( ", ", Keys.Keys )}." );

		return RunningPage.PressAsync( key );
	}

	/// <summary>Captures the page as PNG: the viewport, the whole page up to <see cref="MaxCaptureHeight"/> CSS pixels tall, or only the first element a CSS selector matches.</summary>
	/// <exception cref="ArgumentException">The selector matches no element, or one with no size.</exception>
	internal async Task<byte[]> CaptureAsync( bool isFullPage, string? selector, CancellationToken cancellation )
	{
		BrowserClip? clip = null;
		if ( selector is not null )
		{
			var script = $$"""(() => { const e = document.querySelector({{JsonSerializer.Serialize( selector )}}); if (!e) return null; const r = e.getBoundingClientRect(); return { x: r.left + scrollX, y: r.top + scrollY, width: r.width, height: r.height }; })()""";
			if ( await EvaluateAsync( script, cancellation ) is not { ValueKind: JsonValueKind.Object } box )
				throw new ArgumentException( $"No element matches {selector}." );
			var width = box.GetProperty( "width" ).GetDouble();
			var height = Math.Min( box.GetProperty( "height" ).GetDouble(), MaxCaptureHeight );
			if ( width < 1 || height < 1 )
				throw new ArgumentException( $"The element {selector} has no size." );
			clip = new( box.GetProperty( "x" ).GetDouble(), box.GetProperty( "y" ).GetDouble(), width, height, 1 );
		}
		else if ( isFullPage )
		{
			var size = await RunningPage.ReadContentSizeAsync();
			clip = new( 0, 0, size.Width, Math.Min( size.Height, MaxCaptureHeight ), 1 );
		}

		return await RunningPage.CaptureAsync( clip, restoresView: true );
	}

	/// <summary>Describes how a navigation ended for an agent.</summary>
	private static string DescribeLoad( BrowserNavigationEnd e ) => !e.IsSuccess
		? $"failed: {e.ErrorStatus}"
		: e.HttpStatusCode is 0 or (>= 200 and < 400) ? "loaded" : $"loaded with HTTP {e.HttpStatusCode}";

	/// <summary>Records how a navigation ended.</summary>
	private void UpdateLastLoad( BrowserNavigationEnd e ) => LastLoad = DescribeLoad( e );
}
