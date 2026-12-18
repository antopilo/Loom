using System.Runtime.InteropServices;
using Lokn.Core;
using Microsoft.Web.WebView2.Core;

namespace Lokn.Modules.Browser;

/// <summary>Creates a host's pages with WebView2 (Edge) on Windows, in one environment over the host's user data folder.</summary>
internal sealed partial class WebView2Engine : BrowserEngine
{
	/// <summary>Stores the environment once its creation started.</summary>
	private readonly Task<CoreWebView2Environment> _environment;

	/// <summary>Starts creating the environment over a user data folder; a paired host's pages connect through its session's proxy, loopback included,
	/// so localhost means the host and never this PC.</summary>
	/// <param name="dataPath">The user data folder, which keeps the browser arguments, the proxy among them, it started with.</param>
	/// <param name="proxy">The proxy the pages connect through, or null for none.</param>
	/// <exception cref="WebView2RuntimeNotFoundException">The Edge WebView2 runtime is not installed.</exception>
	internal WebView2Engine( string dataPath, string? proxy )
	{
		// Chromium sends loopback addresses past a proxy unless told otherwise.
		var options = proxy is null ? null : new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = $"--proxy-server={proxy} --proxy-bypass-list=<-loopback>" };
		_environment = CoreWebView2Environment.CreateAsync( null, dataPath, options );
	}

	/// <summary>Creates a page's controller as a child of Lokn's window, in a profile named after the settings profile.</summary>
	internal override Task<BrowserPage> CreatePageAsync( nint parent, string profile ) =>
		CreatePageAsync( parent, profile, composition: false );

	/// <summary>Creates a page's controller, using a DirectComposition visual controller when <paramref name="composition"/> is requested.</summary>
	internal override async Task<BrowserPage> CreatePageAsync( nint parent, string profile, bool composition )
	{
		var environment = await _environment;
		var options = environment.CreateCoreWebView2ControllerOptions();
		options.ProfileName = profile;
		if ( composition )
			return new WebView2Page( await environment.CreateCoreWebView2CompositionControllerAsync( parent, options ) );
		return new WebView2Page( await environment.CreateCoreWebView2ControllerAsync( parent, options ) );
	}

	/// <summary>Checks that the Edge WebView2 runtime is installed, reporting its version.</summary>
	internal static SetupStatus CheckRuntime()
	{
		try
		{
			return new( SetupState.Ready, CoreWebView2Environment.GetAvailableBrowserVersionString() );
		}
		catch ( WebView2RuntimeNotFoundException )
		{
			return new( SetupState.Missing, "Not installed" );
		}
	}

	/// <summary>Describes why a page could not start, or returns null for an error WebView2 does not raise.</summary>
	internal static string? DescribeStartFailure( Exception error ) => error switch
	{
		WebView2RuntimeNotFoundException => "The Microsoft Edge WebView2 runtime is not installed. Install it from https://developer.microsoft.com/microsoft-edge/webview2/ and reopen this panel.",
		COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException => $"The browser could not start: {error.Message}",
		_ => null,
	};

	/// <summary>Reads a window's client width in physical pixels.</summary>
	internal static bool TryReadWindowWidth( nint window, out double width )
	{
		var isRead = GetClientRect( window, out var client );
		width = client.Right - client.Left;
		return isRead;
	}

	/// <summary>Reads a window's client area in pixels.</summary>
	[LibraryImport( "user32.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool GetClientRect( nint window, out ClientRect rect );

	/// <summary>Mirrors the Win32 RECT structure.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct ClientRect
	{
		/// <summary>The left edge.</summary>
		public int Left;

		/// <summary>The top edge.</summary>
		public int Top;

		/// <summary>The right edge.</summary>
		public int Right;

		/// <summary>The bottom edge.</summary>
		public int Bottom;
	}
}
