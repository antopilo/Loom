using System.Runtime.InteropServices;
using System.Text.Json;

namespace Lokn.Modules.Browser;

/// <summary>Drives a WebKit page for agents: native mouse and keyboard events sent to the web view, which pages receive as a person's input, snapshots of
/// the viewport, and captures of any part of the page through WebKit's PDF rendering of the whole page; and saves the page as a PDF.</summary>
internal sealed partial class WebKitPage
{
	/// <summary>Defines the mouse event types: moved, left button down and up.</summary>
	private const ulong MouseMoved = 5, MouseDown = 1, MouseUp = 2;

	/// <summary>Defines the key event types: down and up.</summary>
	private const ulong KeyDown = 10, KeyUp = 11;

	/// <inheritdoc/>
	internal override async Task ClickAsync( double x, double y )
	{
		SendMouse( MouseMoved, x, y, 0 );
		SendMouse( MouseDown, x, y, 1 );
		SendMouse( MouseUp, x, y, 1 );
		await FlushAsync();
	}

	/// <inheritdoc/>
	internal override async Task HoverAsync( double x, double y )
	{
		SendMouse( MouseMoved, x, y, 0 );
		await FlushAsync();
	}

	/// <inheritdoc/>
	internal override async Task InsertTextAsync( string text )
	{
		SendText( text );
		await FlushAsync();
	}

	/// <summary>Sends the web view text as an input method commits it, replacing the selection.</summary>
	private unsafe void SendText( string text )
	{
		using var pool = ObjC.StartPool();
		RequireOpen();
		((delegate* unmanaged<nint, nint, nint, NSRange, void>)MsgSend)( _webView, ObjC.Sel( "insertText:replacementRange:" ), ObjC.String( text ),
			new NSRange( nuint.MaxValue >> 1, 0 ) );
	}

	/// <inheritdoc/>
	internal override async Task PressAsync( BrowserKey key )
	{
		using ( ObjC.StartPool() )
		{
			RequireOpen();
			ObjC.Send( _webView, "keyDown:", CreateKey( KeyDown, key ) );
			ObjC.Send( _webView, "keyUp:", CreateKey( KeyUp, key ) );
		}

		await FlushAsync();
	}

	/// <inheritdoc/>
	internal override async Task<(double Width, double Height)> ReadContentSizeAsync()
	{
		var size = JsonDocument.Parse( await ExecuteScriptAsync(
			"[Math.max(document.documentElement.scrollWidth, document.body ? document.body.scrollWidth : 0), Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0)]" ) );
		return (size.RootElement[0].GetDouble(), size.RootElement[1].GetDouble());
	}

	/// <inheritdoc/>
	/// <remarks>The viewport comes from a snapshot at the screen's scale. A clip comes from WebKit's PDF of the whole page, drawn at the clip's scale, so it
	/// reaches beyond the viewport without resizing the view; the view never changes, so it has nothing to restore.</remarks>
	internal override Task<byte[]> CaptureAsync( BrowserClip? clip, bool restoresView )
	{
		using var pool = ObjC.StartPool();
		RequireOpen();
		var completion = new TaskCompletionSource<byte[]>( TaskCreationOptions.RunContinuationsAsynchronously );
		if ( clip is not { } part )
		{
			var snapshot = ObjC.CreateBlock( CapturedAddress, new Action<nint, nint>( ( image, error ) =>
			{
				if ( image == 0 )
					completion.TrySetException( new InvalidOperationException( $"The page refused a snapshot: {(error == 0 ? "no image" : ObjC.DescribeError( error ))}" ) );
				else
					completion.TrySetResult( WebKitImages.EncodePng( image ) );
			} ) );
			ObjC.Send( _webView, "takeSnapshotWithConfiguration:completionHandler:", 0, snapshot );
			return completion.Task;
		}

		var pdf = ObjC.CreateBlock( CapturedAddress, new Action<nint, nint>( ( data, error ) =>
		{
			if ( data == 0 )
				completion.TrySetException( new InvalidOperationException( $"The page refused a capture: {(error == 0 ? "no image" : ObjC.DescribeError( error ))}" ) );
			else
				completion.TrySetResult( WebKitImages.DrawPdf( data, part ) );
		} ) );
		ObjC.Send( _webView, "createPDFWithConfiguration:completionHandler:", 0, pdf );
		return completion.Task;
	}

	/// <inheritdoc/>
	/// <remarks>WebKit prints through a print operation saved to the file, with half-inch margins and no header or footer; backgrounds print as set on the page's preferences.</remarks>
	internal override Task<bool> PrintToPdfAsync( string path )
	{
		using var pool = ObjC.StartPool();
		RequireOpen();
		var info = ObjC.Send( ObjC.Send( ObjC.Class( "NSPrintInfo" ), "sharedPrintInfo" ), "copy" );
		ObjC.Send( info, "setJobDisposition:", ObjC.String( "NSPrintSaveJob" ) );
		var dictionary = ObjC.Send( info, "dictionary" );
		ObjC.Send( dictionary, "setObject:forKey:", ObjC.FileUrl( path ), ObjC.String( "NSJobSavingURL" ) );
		ObjC.Send( dictionary, "setObject:forKey:", ObjC.Boolean( false ), ObjC.String( "NSPrintHeaderAndFooter" ) );
		const double margin = 36;
		foreach ( var edge in new[] { "setTopMargin:", "setBottomMargin:", "setLeftMargin:", "setRightMargin:" } )
			ObjC.SendDouble( info, edge, margin );
		ObjC.Send( info, "setHorizontalPagination:", 1 );
		ObjC.SendFlag( info, "setVerticallyCentered:", false );
		var operation = ObjC.Send( _webView, "printOperationWithPrintInfo:", info );
		ObjC.Release( info );
		ObjC.SendFlag( operation, "setShowsPrintPanel:", false );
		ObjC.SendFlag( operation, "setShowsProgressPanel:", false );
		// WebKit's print view needs a frame, or it prints blank pages.
		ObjC.SendRect( ObjC.Send( operation, "view" ), "setFrame:", ObjC.SendRectResult( _webView, "bounds" ) );
		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var context = GCHandle.ToIntPtr( GCHandle.Alloc( completion ) );
		ObjC.Send( operation, "runOperationModalForWindow:delegate:didRunSelector:contextInfo:", _window, _delegate, ObjC.Sel( "printOperationDidRun:success:contextInfo:" ), context );
		return completion.Task;
	}

	/// <summary>Gets <c>objc_msgSend</c>.</summary>
	private static nint MsgSend => ObjC.MsgSend;

	/// <summary>Gets the invoke function of the blocks captures complete with.</summary>
	private static unsafe nint CapturedAddress => (nint)(delegate* unmanaged<nint, nint, nint, void>)&Captured;

	/// <summary>Passes a capture's result on, then frees the block.</summary>
	[UnmanagedCallersOnly]
	private static void Captured( nint block, nint result, nint error )
	{
		using var callback = ObjC.EnterCallback();
		try
		{
			(ObjC.ReadBlockTarget( block ) as Action<nint, nint>)?.Invoke( result, error );
		}
		catch ( Exception failure )
		{
			ReportError?.Invoke( failure );
		}
		finally
		{
			ObjC.FreeBlock( block );
		}
	}

	/// <summary>Sends the web view a left mouse event at a point of its viewport in CSS pixels.</summary>
	private unsafe void SendMouse( ulong type, double x, double y, long clicks )
	{
		using var pool = ObjC.StartPool();
		RequireOpen();
		var zoom = ObjC.SendDouble( _webView, "pageZoom" ) * ObjC.SendDouble( _webView, "magnification" );
		var height = ObjC.SendRectResult( _webView, "bounds" ).Size.Height;
		var point = new CGPoint( x * zoom, ObjC.SendBool( _webView, "isFlipped" ) ? y * zoom : height - y * zoom );
		var location = ObjC.SendPoint( _webView, "convertPoint:toView:", point, 0 );
		var e = ((delegate* unmanaged<nint, nint, ulong, CGPoint, ulong, double, long, nint, long, long, float, nint>)MsgSend)( ObjC.Class( "NSEvent" ),
			ObjC.Sel( "mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:" ),
			type, location, 0, ReadUptime(), ObjC.SendLong( _window, "windowNumber" ), 0, 0, clicks, type == MouseDown ? 1 : 0 );
		ObjC.Send( _webView, type switch { MouseDown => "mouseDown:", MouseUp => "mouseUp:", _ => "mouseMoved:" }, e );
	}

	/// <summary>Creates a key event for a key, autoreleased.</summary>
	private unsafe nint CreateKey( ulong type, BrowserKey key ) =>
		((delegate* unmanaged<nint, nint, ulong, CGPoint, ulong, double, long, nint, nint, nint, byte, ushort, nint>)MsgSend)( ObjC.Class( "NSEvent" ),
			ObjC.Sel( "keyEventWithType:location:modifierFlags:timestamp:windowNumber:context:characters:charactersIgnoringModifiers:isARepeat:keyCode:" ),
			type, default, key.MacCharacters.Length > 0 && key.MacCharacters[0] >= '\uf700' ? (ulong)WebKitInput.FunctionKeyFlag : 0, ReadUptime(),
			ObjC.SendLong( _window, "windowNumber" ), 0, ObjC.String( key.MacCharacters ), ObjC.String( key.MacCharacters ), 0, key.MacKeyCode );

	/// <summary>Defines how long input may take to reach the page before an action returns anyway, in milliseconds, such as while a dialog the input
	/// opened waits for the user.</summary>
	private const int FlushTimeoutMs = 1_000;

	/// <summary>Waits until the page handled the input sent before, so a next action, such as Enter after typing, comes after it; a page a dialog
	/// holds returns after <see cref="FlushTimeoutMs"/>.</summary>
	private Task FlushAsync() => Task.WhenAny( ExecuteScriptAsync( "0" ), Task.Delay( FlushTimeoutMs ) );

	/// <summary>Reads the time since the system started, which events are stamped with.</summary>
	private static double ReadUptime() => ObjC.SendDouble( ObjC.Send( ObjC.Class( "NSProcessInfo" ), "processInfo" ), "systemUptime" );

	/// <summary>Throws when the page is closed.</summary>
	/// <exception cref="InvalidOperationException">The page is closed.</exception>
	private void RequireOpen()
	{
		if ( _isClosed )
			throw new InvalidOperationException( "The tab's page is not running." );
	}

	/// <summary>Mirrors NSRange.</summary>
	/// <param name="Location">The start.</param>
	/// <param name="Length">The length.</param>
	[StructLayout( LayoutKind.Sequential )]
	private readonly record struct NSRange( nuint Location, nuint Length );
}
