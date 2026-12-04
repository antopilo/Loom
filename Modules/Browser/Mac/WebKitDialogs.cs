using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Browser;

/// <summary>Shows a page's own dialogs, as Edge does on Windows: alerts, confirmations, text prompts and the file chooser of a file input, each as a sheet on
/// Loom's window that answers the page once the user closes it.</summary>
/// <remarks>Each takes a copy of WebKit's completion handler, calls it exactly once, and releases it.</remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe class WebKitDialogs
{
	/// <summary>Defines the response of an alert's first button.</summary>
	private const long FirstButton = 1000;

	/// <summary>Defines the response of an open panel's OK button.</summary>
	private const long Chosen = 1;

	/// <summary>Shows an alert, then answers the page.</summary>
	internal static void ShowAlert( nint webView, nint message, nint frame, nint handler )
	{
		using var pool = ObjC.StartPool();
		var alert = CreateAlert( message, frame, ["OK"] );
		Begin( webView, alert, handler, _ => 0 );
	}

	/// <summary>Shows a confirmation with OK and Cancel, then answers the page whether OK was chosen.</summary>
	internal static void ShowConfirm( nint webView, nint message, nint frame, nint handler )
	{
		using var pool = ObjC.StartPool();
		var alert = CreateAlert( message, frame, ["OK", "Cancel"] );
		Begin( webView, alert, handler, response => response == FirstButton ? 1 : 0 );
	}

	/// <summary>Shows a text prompt with its default text, then answers the page with the text, or nil when cancelled.</summary>
	internal static void ShowPrompt( nint webView, nint prompt, nint text, nint frame, nint handler )
	{
		using var pool = ObjC.StartPool();
		var alert = CreateAlert( prompt, frame, ["OK", "Cancel"] );
		var field = ((delegate* unmanaged<nint, nint, CGRect, nint>)ObjC.MsgSend)( ObjC.Send( ObjC.Class( "NSTextField" ), "alloc" ), ObjC.Sel( "initWithFrame:" ),
			new CGRect( 0, 0, 300, 24 ) );
		ObjC.Send( field, "setStringValue:", text == 0 ? ObjC.String( "" ) : text );
		ObjC.Send( alert, "setAccessoryView:", field );
		ObjC.Send( ObjC.Send( alert, "window" ), "setInitialFirstResponder:", field );
		Begin( webView, alert, handler, response => response == FirstButton ? ObjC.Send( field, "stringValue" ) : 0, field );
	}

	/// <summary>Shows the file chooser of a file input, then answers the page with the chosen files, or nil when cancelled.</summary>
	internal static void ShowOpenPanel( nint webView, nint parameters, nint handler )
	{
		using var pool = ObjC.StartPool();
		var window = ObjC.Send( webView, "window" );
		if ( window == 0 )
		{
			Answer( handler, 0 );
			return;
		}

		var panel = ObjC.Retain( ObjC.Send( ObjC.Class( "NSOpenPanel" ), "openPanel" ) );
		ObjC.SendFlag( panel, "setCanChooseFiles:", true );
		ObjC.SendFlag( panel, "setCanChooseDirectories:", ObjC.SendBool( parameters, "allowsDirectories" ) );
		ObjC.SendFlag( panel, "setAllowsMultipleSelection:", ObjC.SendBool( parameters, "allowsMultipleSelection" ) );
		var ended = ObjC.CreateBlock( EndedAddress, new Action<long>( response =>
		{
			Answer( handler, response == Chosen ? ObjC.Send( panel, "URLs" ) : 0 );
			ObjC.Release( panel );
		} ) );
		ObjC.Send( panel, "beginSheetModalForWindow:completionHandler:", window, ended );
	}

	/// <summary>Creates an alert, owned by the caller, titled after the page's host as Edge titles it, with a message and buttons.</summary>
	private static nint CreateAlert( nint message, nint frame, string[] buttons )
	{
		var alert = ObjC.Send( ObjC.Send( ObjC.Class( "NSAlert" ), "alloc" ), "init" );
		var origin = frame == 0 ? 0 : ObjC.Send( frame, "securityOrigin" );
		var host = origin == 0 ? null : ObjC.ReadString( ObjC.Send( origin, "host" ) );
		ObjC.Send( alert, "setMessageText:", ObjC.String( host is { Length: > 0 } ? $"{host} says" : "This page says" ) );
		ObjC.Send( alert, "setInformativeText:", message == 0 ? ObjC.String( "" ) : message );
		foreach ( var button in buttons )
			ObjC.Send( alert, "addButtonWithTitle:", ObjC.String( button ) );
		return alert;
	}

	/// <summary>Shows an alert as a sheet on the page's window and answers the page with what the response gives; without a window, answers at once as cancelled.</summary>
	/// <param name="webView">The page's web view.</param>
	/// <param name="alert">The alert, released afterwards.</param>
	/// <param name="handler">WebKit's copied completion handler.</param>
	/// <param name="answer">Computes the handler's argument from the response.</param>
	/// <param name="owned">Another object the alert holds, released afterwards, or zero.</param>
	private static void Begin( nint webView, nint alert, nint handler, Func<long, nint> answer, nint owned = 0 )
	{
		var window = ObjC.Send( webView, "window" );
		if ( window == 0 )
		{
			Answer( handler, answer( 0 ) );
			ObjC.Release( alert );
			ObjC.Release( owned );
			return;
		}

		var ended = ObjC.CreateBlock( EndedAddress, new Action<long>( response =>
		{
			Answer( handler, answer( response ) );
			ObjC.Release( alert );
			ObjC.Release( owned );
		} ) );
		ObjC.Send( alert, "beginSheetModalForWindow:completionHandler:", window, ended );
	}

	/// <summary>Calls WebKit's completion handler once and releases it.</summary>
	private static void Answer( nint handler, nint argument )
	{
		ObjC.CallBlock( handler, argument );
		ObjC.ReleaseBlock( handler );
	}

	/// <summary>Gets the invoke function of the blocks sheets end with.</summary>
	private static nint EndedAddress => (nint)(delegate* unmanaged<nint, long, void>)&Ended;

	/// <summary>Passes a sheet's response on, then frees the block.</summary>
	[UnmanagedCallersOnly]
	private static void Ended( nint block, long response )
	{
		using var callback = ObjC.EnterCallback();
		try
		{
			(ObjC.ReadBlockTarget( block ) as Action<long>)?.Invoke( response );
		}
		catch ( Exception error )
		{
			WebKitPage.ReportError?.Invoke( error );
		}
		finally
		{
			ObjC.FreeBlock( block );
		}
	}
}
