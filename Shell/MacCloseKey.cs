using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Goo;
using Lokn.Core;

namespace Lokn;

/// <summary>Makes ⌘W close the active panel on macOS, as it closes a tab in a native app, instead of closing Loom's window and with it Loom.</summary>
/// <remarks>
/// SDL gives every macOS app a Window menu whose Close item has ⌘W and sends <c>performClose:</c> to the key window; a menu shortcut fires before
/// any view sees the key, so Loom's own ⌘W command (<c>shell.close</c>) never ran and the main window closed. That item is pointed at this class
/// instead: in Loom's main window ⌘W runs <c>shell.close</c>, and does nothing when there is no panel to close; any other window, such as Settings,
/// still closes. Runs on the main thread, which is Goo's UI thread on macOS.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe class MacCloseKey
{
	/// <summary>Defines the Objective-C runtime library.</summary>
	private const string Runtime = "/usr/lib/libobjc.A.dylib";

	/// <summary>Defines the command ⌘W runs in the main window.</summary>
	private const string CloseCommand = "shell.close";

	/// <summary>Stores <c>objc_msgSend</c>, called through function pointers of each message's shape.</summary>
	private static readonly nint MsgSend = NativeLibrary.GetExport( NativeLibrary.Load( Runtime ), "objc_msgSend" );

	/// <summary>Stores the application whose commands ⌘W runs, once attached.</summary>
	private static LoknApplication? _app;

	/// <summary>Stores Loom's main NSWindow, once attached.</summary>
	private static nint _mainWindow;

	/// <summary>Stores the menu target object, created once per process.</summary>
	private static nint _target;

	/// <summary>Points SDL's Close menu item at Loom's close command for this window; call on the UI thread once the window is open.</summary>
	/// <param name="app">The application whose <c>shell.close</c> command ⌘W runs.</param>
	/// <param name="window">Loom's main window.</param>
	internal static void Attach( LoknApplication app, Window window )
	{
		if ( window.NativeHandle is not { Kind: NativeWindowKind.Cocoa, Handle: not 0 } handle )
			return;

		_app = app;
		_mainWindow = handle.Handle;
		var closeItem = FindCloseItem( Send( Send( Class( "NSApplication" ), Sel( "sharedApplication" ) ), Sel( "mainMenu" ) ) );
		if ( closeItem == 0 )
			return;

		_target = _target != 0 ? _target : CreateTarget();
		SendPointer( closeItem, Sel( "setTarget:" ), _target );
		SendPointer( closeItem, Sel( "setAction:" ), Sel( "loomClose:" ) );
	}

	/// <summary>Finds the menu item, in a menu or its submenus, that sends <c>performClose:</c> with the key equivalent w; 0 when there is none.</summary>
	private static nint FindCloseItem( nint menu )
	{
		if ( menu == 0 )
			return 0;

		var count = (long)Send( menu, Sel( "numberOfItems" ) );
		for ( long index = 0; index < count; index++ )
		{
			var item = SendLong( menu, Sel( "itemAtIndex:" ), index );
			if ( Send( item, Sel( "action" ) ) == Sel( "performClose:" ) && ReadString( Send( item, Sel( "keyEquivalent" ) ) ) == "w" )
				return item;
			if ( FindCloseItem( Send( item, Sel( "submenu" ) ) ) is not 0 and var found )
				return found;
		}
		return 0;
	}

	/// <summary>Registers and creates the object the Close item sends <c>loomClose:</c> to.</summary>
	private static nint CreateTarget()
	{
		var type = objc_getClass( "LoomCloseKeyTarget" );
		if ( type == 0 )
		{
			type = objc_allocateClassPair( Class( "NSObject" ), "LoomCloseKeyTarget", 0 );
			class_addMethod( type, Sel( "loomClose:" ), (nint)(delegate* unmanaged<nint, nint, nint, void>)&Close, "v@:@" );
			objc_registerClassPair( type );
		}
		return Send( Send( type, Sel( "alloc" ) ), Sel( "init" ) );
	}

	/// <summary>Handles ⌘W or Window › Close: closes the active panel in Loom's main window, else closes the key window as SDL's item did.</summary>
	[UnmanagedCallersOnly]
	private static void Close( nint self, nint selector, nint sender )
	{
		var key = Send( Send( Class( "NSApplication" ), Sel( "sharedApplication" ) ), Sel( "keyWindow" ) );
		if ( key != 0 && key != _mainWindow )
		{
			SendPointer( key, Sel( "performClose:" ), sender );
			return;
		}

		if ( _app is { } app && app.Commands.CanExecute( CloseCommand ) )
			_ = app.Commands.ExecuteAsync( CloseCommand );
	}

	/// <summary>Reads an NSString as a .NET string; empty for nil.</summary>
	private static string ReadString( nint text ) => text == 0 ? "" : Marshal.PtrToStringUTF8( Send( text, Sel( "UTF8String" ) ) ) ?? "";

	/// <summary>Gets an Objective-C class by name.</summary>
	private static nint Class( string name ) => objc_getClass( name );

	/// <summary>Gets a selector by name.</summary>
	private static nint Sel( string name ) => sel_registerName( name );

	/// <summary>Sends a message with no arguments.</summary>
	private static nint Send( nint receiver, nint selector ) => ((delegate* unmanaged<nint, nint, nint>)MsgSend)( receiver, selector );

	/// <summary>Sends a message with one pointer argument.</summary>
	private static nint SendPointer( nint receiver, nint selector, nint argument ) =>
		((delegate* unmanaged<nint, nint, nint, nint>)MsgSend)( receiver, selector, argument );

	/// <summary>Sends a message with one integer argument.</summary>
	private static nint SendLong( nint receiver, nint selector, long argument ) =>
		((delegate* unmanaged<nint, nint, long, nint>)MsgSend)( receiver, selector, argument );

	/// <summary>Finds a class.</summary>
	[DllImport( Runtime )]
	private static extern nint objc_getClass( [MarshalAs( UnmanagedType.LPUTF8Str )] string name );

	/// <summary>Finds or registers a selector.</summary>
	[DllImport( Runtime )]
	private static extern nint sel_registerName( [MarshalAs( UnmanagedType.LPUTF8Str )] string name );

	/// <summary>Starts a new class.</summary>
	[DllImport( Runtime )]
	private static extern nint objc_allocateClassPair( nint superclass, [MarshalAs( UnmanagedType.LPUTF8Str )] string name, nint extraBytes );

	/// <summary>Adds a method to a class being built.</summary>
	[DllImport( Runtime )]
	[return: MarshalAs( UnmanagedType.I1 )]
	private static extern bool class_addMethod( nint type, nint selector, nint implementation, [MarshalAs( UnmanagedType.LPUTF8Str )] string types );

	/// <summary>Finishes a class.</summary>
	[DllImport( Runtime )]
	private static extern void objc_registerClassPair( nint type );
}
