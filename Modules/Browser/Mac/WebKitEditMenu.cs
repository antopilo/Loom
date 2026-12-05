using System.Runtime.Versioning;

namespace Lokn.Modules.Browser;

/// <summary>Adds the standard Edit menu to the application's menu bar while pages are open, which a web page's Cut, Copy, Paste, Select All, Undo and
/// Redo shortcuts go through on macOS, as they do in Safari; SDL's menu bar has none.</summary>
/// <remarks>The items act on whatever holds the keyboard. While Goo does, they have nothing to act on and stay disabled, so Goo handles its own shortcuts
/// as before. A menu bar that has an Edit menu already keeps it.</remarks>
[SupportedOSPlatform( "macos" )]
internal static class WebKitEditMenu
{
	/// <summary>Stores the Edit item this module added to the menu bar, retained, or zero.</summary>
	private static nint _item;

	/// <summary>Adds the Edit menu unless the menu bar has one.</summary>
	internal static void Add()
	{
		using var pool = ObjC.StartPool();
		var bar = ObjC.Send( ObjC.Send( ObjC.Class( "NSApplication" ), "sharedApplication" ), "mainMenu" );
		if ( _item != 0 || bar == 0 || ObjC.Send( bar, "itemWithTitle:", ObjC.String( "Edit" ) ) != 0 )
			return;

		var menu = ObjC.Send( ObjC.Send( ObjC.Class( "NSMenu" ), "alloc" ), "initWithTitle:", ObjC.String( "Edit" ) );
		AddItem( menu, "Undo", "undo:", "z" );
		AddItem( menu, "Redo", "redo:", "Z" );
		ObjC.Send( menu, "addItem:", ObjC.Send( ObjC.Class( "NSMenuItem" ), "separatorItem" ) );
		AddItem( menu, "Cut", "cut:", "x" );
		AddItem( menu, "Copy", "copy:", "c" );
		AddItem( menu, "Paste", "paste:", "v" );
		AddItem( menu, "Select All", "selectAll:", "a" );
		_item = ObjC.Send( ObjC.Send( ObjC.Class( "NSMenuItem" ), "alloc" ), "initWithTitle:action:keyEquivalent:", ObjC.String( "Edit" ), 0, ObjC.String( "" ) );
		ObjC.Send( _item, "setSubmenu:", menu );
		ObjC.Release( menu );
		// After the application menu, where macOS apps keep Edit.
		ObjC.Send( bar, "insertItem:atIndex:", _item, Math.Min( 1, (int)ObjC.Send( bar, "numberOfItems" ) ) );
	}

	/// <summary>Removes the Edit menu this module added, such as when it unloads.</summary>
	internal static void Remove()
	{
		if ( _item == 0 )
			return;

		using var pool = ObjC.StartPool();
		var bar = ObjC.Send( ObjC.Send( ObjC.Class( "NSApplication" ), "sharedApplication" ), "mainMenu" );
		if ( bar != 0 && ObjC.Send( bar, "indexOfItem:", _item ) >= 0 )
			ObjC.Send( bar, "removeItem:", _item );
		ObjC.Release( _item );
		_item = 0;
	}

	/// <summary>Adds an item that sends an action to whatever holds the keyboard, with a Command shortcut; an uppercase key adds Shift.</summary>
	private static void AddItem( nint menu, string title, string action, string key )
	{
		var item = ObjC.Send( ObjC.Send( ObjC.Class( "NSMenuItem" ), "alloc" ), "initWithTitle:action:keyEquivalent:", ObjC.String( title ), ObjC.Sel( action ), ObjC.String( key ) );
		ObjC.Send( menu, "addItem:", item );
		ObjC.Release( item );
	}
}
