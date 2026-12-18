using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Goo;

namespace Lokn.Modules.Browser;

/// <summary>Routes the keyboard between Goo and the WebKit pages, as Windows does between Lokn's window and WebView2's.</summary>
/// <remarks>
/// SDL, under Goo, reads every key event of the application before any view, so typing in a page would also reach Goo, its text field included. A local
/// event monitor sees each event first: while a page holds the keyboard, its keys go to the page alone, past SDL, except Loom's shortcuts, which the
/// panel takes (<see cref="BrowserContent.UpdateAccelerator"/>); a key the page leaves unhandled WebKit sends on to the application, menus included.
/// A click outside a page that holds the keyboard gives it back to Goo, since Goo's view never takes it itself.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe class WebKitInput
{
	/// <summary>Defines the Command modifier flag.</summary>
	internal const long CommandFlag = 1 << 20;

	/// <summary>Defines the Shift modifier flag.</summary>
	private const long ShiftFlag = 1 << 17;

	/// <summary>Defines the Control modifier flag.</summary>
	private const long ControlFlag = 1 << 18;

	/// <summary>Defines the Option modifier flag.</summary>
	private const long OptionFlag = 1 << 19;

	/// <summary>Defines the function key flag, set for arrows, F-keys and the like.</summary>
	internal const long FunctionKeyFlag = 1 << 23;

	/// <summary>Defines the event types the monitor sees: key down and up, and mouse button presses.</summary>
	private const ulong Mask = (1UL << 10) | (1UL << 11) | (1UL << 1) | (1UL << 3) | (1UL << 25);

	/// <summary>Maps the characters of keys that Loom shortcuts use, as the keyboard layout types them, to Goo keys.</summary>
	private static readonly Dictionary<char, Key> Characters = new()
	{
		[';'] = Key.Semicolon,
		['='] = Key.Equal,
		[','] = Key.Comma,
		['-'] = Key.Minus,
		['.'] = Key.Period,
		['/'] = Key.Slash,
		['`'] = Key.GraveAccent,
		['['] = Key.LeftBracket,
		['\\'] = Key.BackSlash,
		[']'] = Key.RightBracket,
		['\''] = Key.Apostrophe,
		['\t'] = Key.Tab,
		['\r'] = Key.Enter,
	};

	/// <summary>Maps macOS key codes of the US layout's positions to Goo keys, for keys whose characters the modifiers changed.</summary>
	private static readonly Dictionary<ushort, Key> Codes = new()
	{
		[0] = Key.A, [11] = Key.B, [8] = Key.C, [2] = Key.D, [14] = Key.E, [3] = Key.F, [5] = Key.G, [4] = Key.H, [34] = Key.I, [38] = Key.J,
		[40] = Key.K, [37] = Key.L, [46] = Key.M, [45] = Key.N, [31] = Key.O, [35] = Key.P, [12] = Key.Q, [15] = Key.R, [1] = Key.S, [17] = Key.T,
		[32] = Key.U, [9] = Key.V, [13] = Key.W, [7] = Key.X, [16] = Key.Y, [6] = Key.Z,
		[29] = Key.Number0, [18] = Key.Number1, [19] = Key.Number2, [20] = Key.Number3, [21] = Key.Number4, [23] = Key.Number5, [22] = Key.Number6,
		[26] = Key.Number7, [28] = Key.Number8, [25] = Key.Number9,
		[41] = Key.Semicolon, [24] = Key.Equal, [43] = Key.Comma, [27] = Key.Minus, [47] = Key.Period, [44] = Key.Slash, [50] = Key.GraveAccent,
		[33] = Key.LeftBracket, [42] = Key.BackSlash, [30] = Key.RightBracket, [39] = Key.Apostrophe, [48] = Key.Tab, [36] = Key.Enter, [76] = Key.Enter,
		[122] = Key.F1, [120] = Key.F2, [99] = Key.F3, [118] = Key.F4, [96] = Key.F5, [97] = Key.F6, [98] = Key.F7, [100] = Key.F8, [101] = Key.F9,
		[109] = Key.F10, [103] = Key.F11, [111] = Key.F12,
	};

	/// <summary>Stores the monitor while a page is open, or zero.</summary>
	private static nint _monitor;

	/// <summary>Stores the monitor's block while a page is open, or zero.</summary>
	private static nint _block;

	/// <summary>Counts the open pages.</summary>
	private static int _pages;

	/// <summary>Starts routing the keyboard with the first open page.</summary>
	internal static void Attach()
	{
		if ( _pages++ > 0 )
			return;

		WebKitEditMenu.Add();

		_block = ObjC.CreateBlock( (nint)(delegate* unmanaged<nint, nint, nint>)&Route, null );
		_monitor = ObjC.Retain( ((delegate* unmanaged<nint, nint, ulong, nint, nint>)ObjC.MsgSend)(
			ObjC.Class( "NSEvent" ), ObjC.Sel( "addLocalMonitorForEventsMatchingMask:handler:" ), Mask, _block ) );
	}

	/// <summary>Stops routing the keyboard once the last page closed, so a module unloaded later leaves nothing that calls into it.</summary>
	internal static void Detach()
	{
		if ( --_pages > 0 )
			return;

		ObjC.Send( ObjC.Class( "NSEvent" ), "removeMonitor:", _monitor );
		ObjC.Release( _monitor );
		ObjC.FreeBlock( _block );
		_monitor = 0;
		_block = 0;
	}

	/// <summary>Returns the view SDL reads typing through while Goo edits text, else zero, which makes the window itself take the keyboard.</summary>
	internal static nint FindTextField( nint window )
	{
		var subviews = ObjC.Send( ObjC.Send( window, "contentView" ), "subviews" );
		var count = (int)ObjC.Send( subviews, "count" );
		for ( var index = 0; index < count; index++ )
		{
			var view = ObjC.Send( subviews, "objectAtIndex:", index );
			if ( ObjC.IsKindOf( view, "SDL3TranslatorResponder" ) )
				return view;
		}

		return 0;
	}

	/// <summary>Reports whether any page holds the keyboard of a window.</summary>
	internal static bool IsPageFocused( nint window ) => WebKitPage.FindByView( ObjC.Send( window, "firstResponder" ) ) is not null;

	/// <summary>Reports whether a page's web view holds the keyboard of a window.</summary>
	internal static bool Holds( nint window, nint webView ) => WebKitPage.FindByView( ObjC.Send( window, "firstResponder" ) ) is { } page && page.WebView == webView;

	/// <summary>Routes one event, returning it to let the application handle it, or zero once it was handled here.</summary>
	[UnmanagedCallersOnly]
	private static nint Route( nint block, nint e )
	{
		using var callback = ObjC.EnterCallback();
		try
		{
			return RouteEvent( e );
		}
		catch ( Exception error )
		{
			// An exception must not unwind through AppKit's frames, which would end the process.
			WebKitPage.ReportError?.Invoke( error );
			return e;
		}
	}

	/// <summary>Routes one event: see <see cref="WebKitInput"/>.</summary>
	private static nint RouteEvent( nint e )
	{
		var window = ObjC.Send( e, "window" );
		if ( window == 0 || WebKitPage.FindByView( ObjC.Send( window, "firstResponder" ) ) is not { } page )
			return e;

		var type = ObjC.SendLong( e, "type" );
		if ( type is not (10 or 11) )
		{
			// A press outside the page, on Goo's view, gives the keyboard back to Goo.
			var location = ((delegate* unmanaged<nint, nint, CGPoint>)ObjC.MsgSend)( e, ObjC.Sel( "locationInWindow" ) );
			var hit = ((delegate* unmanaged<nint, nint, CGPoint, nint>)ObjC.MsgSend)( ObjC.Send( window, "contentView" ), ObjC.Sel( "hitTest:" ), location );
			if ( WebKitPage.FindByView( hit ) is null )
				page.ReturnKeyboard();
			return e;
		}

		if ( type == 10 && Map( e ) is { } key && page.TakeAccelerator( key, ReadModifiers( e ) ) )
			return 0;

		// The page gets the key without SDL seeing it: the menu bar's shortcuts first, such as Edit's Copy and Paste, then the page's own key
		// equivalents, then the key itself.
		var flags = ObjC.SendLong( e, "modifierFlags" );
		if ( type == 10 && (flags & CommandFlag) != 0 && ObjC.Send( ObjC.Send( ObjC.Class( "NSApplication" ), "sharedApplication" ), "mainMenu" ) is var bar and not 0
			&& ObjC.SendBool( bar, "performKeyEquivalent:", e ) )
			return 0;

		if ( type == 10 && (flags & (CommandFlag | ControlFlag | FunctionKeyFlag)) != 0 && ObjC.SendBool( window, "performKeyEquivalent:", e ) )
			return 0;

		ObjC.Send( window, "sendEvent:", e );
		return 0;
	}

	/// <summary>Maps a key event to a Goo key: by the character the keyboard layout types, else by the key's position; null for keys no shortcut uses.</summary>
	private static Key? Map( nint e )
	{
		var text = ObjC.ReadString( ObjC.Send( e, "charactersIgnoringModifiers" ) );
		if ( text is { Length: 1 } )
		{
			var character = char.ToLowerInvariant( text[0] );
			if ( character is >= 'a' and <= 'z' )
				return Key.A + (character - 'a');
			if ( character is >= '0' and <= '9' )
				return Key.Number0 + (character - '0');
			if ( Characters.TryGetValue( character, out var typed ) )
				return typed;
		}

		return Codes.TryGetValue( (ushort)ObjC.SendLong( e, "keyCode" ), out var key ) ? key : null;
	}

	/// <summary>Reads the modifiers an event holds.</summary>
	private static KeyModifiers ReadModifiers( nint e )
	{
		var flags = ObjC.SendLong( e, "modifierFlags" );
		return ((flags & ControlFlag) != 0 ? KeyModifiers.Ctrl : KeyModifiers.None)
			| ((flags & ShiftFlag) != 0 ? KeyModifiers.Shift : KeyModifiers.None)
			| ((flags & OptionFlag) != 0 ? KeyModifiers.Alt : KeyModifiers.None)
			| ((flags & CommandFlag) != 0 ? KeyModifiers.Super : KeyModifiers.None);
	}
}
