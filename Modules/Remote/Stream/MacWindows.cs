using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Reaches macOS windows through their apps: whether one is minimized, restoring it with Accessibility, and the app's icon.</summary>
/// <remarks>The window server does not tell a minimized window from an app's hidden or closed ones; only Accessibility does, so without that
/// permission no window reads as minimized and none is restored. Loom's own windows are never asked about: they answer on its UI thread, which may be
/// the one waiting.</remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe class MacWindows
{
	/// <summary>Defines Application Services, which holds Accessibility.</summary>
	private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

	/// <summary>Defines AppKit, which holds <c>NSRunningApplication</c>.</summary>
	private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";

	/// <summary>Defines the Objective-C runtime.</summary>
	private const string Runtime = "/usr/lib/libobjc.A.dylib";

	/// <summary>Defines <c>kAXValueCGPointType</c>.</summary>
	private const int PointValue = 1;

	/// <summary>Defines <c>kAXValueCGSizeType</c>.</summary>
	private const int SizeValue = 2;

	/// <summary>Defines how long an app may take to answer Accessibility, in seconds, so a hung app does not stall the window list.</summary>
	private const float AnswerSeconds = 0.5f;

	/// <summary>Holds the exported functions, constants and classes these helpers use, read once.</summary>
	private static readonly Lazy<Exports> Native = new( Exports.Load );

	/// <summary>Finds which of some windows off screen are minimized, or none when Loom may not use Accessibility.</summary>
	/// <param name="windows">The windows, none of them Loom's own.</param>
	internal static HashSet<uint> FindMinimized( IReadOnlyCollection<MacWindow> windows )
	{
		var minimized = new HashSet<uint>();
		if ( windows.Count == 0 || !IsProcessTrusted() )
			return minimized;

		foreach ( var app in windows.GroupBy( window => window.ProcessId ) )
		{
			_ = VisitWindows( app.Key, element =>
			{
				if ( IsMinimized( element ) && Identify( element, app ) is var id && id != 0 )
					minimized.Add( id );
				return false;
			} );
		}
		return minimized;
	}

	/// <summary>Reports whether Accessibility says a window is minimized; false when Loom may not ask or the window is Loom's own.</summary>
	internal static bool IsMinimized( MacWindow window ) =>
		CanReach( window ) && VisitWindows( window.ProcessId, element => IsMinimized( element ) && Identify( element, [window] ) != 0 );

	/// <summary>Restores a minimized window and raises it above its app's others, without bringing the app to the front.</summary>
	/// <returns>Whether the window was minimized and asked to restore; false when Loom may not use Accessibility or the window is Loom's own.</returns>
	internal static bool Restore( MacWindow window ) => CanReach( window ) && VisitWindows( window.ProcessId, element =>
	{
		if ( !IsMinimized( element ) || Identify( element, [window] ) == 0 )
			return false;

		_ = SetAttribute( element, "AXMinimized", Native.Value.False );
		_ = PerformAction( element, "AXRaise" );
		return true;
	} );

	/// <summary>Explains why a window has nothing to capture: it does not show on the current Space.</summary>
	internal static string DescribeUnseen( MacWindow window )
	{
		var name = window.Name.Length > 0 ? window.Name : window.Owner;
		var reason = $"\"{name}\" is not shown on this Mac's current Space, and macOS captures only windows shown there. ";
		return IsProcessTrusted()
			? reason + "Show it, or switch to its Space, then start the stream again."
			: reason + "Show it, then start the stream again; allow Loom in System Settings › Privacy & Security › Accessibility so it can restore minimized windows itself.";
	}

	/// <summary>Draws the icon of a window's app as a square of premultiplied RGBA pixels, or returns null when the app is gone or has none.</summary>
	/// <param name="processId">The app's process.</param>
	/// <param name="size">The side of the square in pixels.</param>
	internal static byte[]? ReadIcon( int processId, int size )
	{
		var exports = Native.Value;
		var pool = PushPool();
		try
		{
			var app = exports.RunningApplication == 0 ? 0 : Send( exports.RunningApplication, RegisterSelector( "runningApplicationWithProcessIdentifier:" ), processId );
			var icon = app == 0 ? 0 : Send( app, RegisterSelector( "icon" ) );
			if ( icon == 0 )
				return null;

			// Proposing the size lets the icon pick its closest representation; the image belongs to the icon.
			var rect = new MacRect { Width = size, Height = size };
			var image = Send( icon, RegisterSelector( "CGImageForProposedRect:context:hints:" ), &rect, 0, 0 );
			return image == 0 ? null : MacDesktop.DrawRgba( image, size );
		}
		finally
		{
			PopPool( pool );
		}
	}

	/// <summary>Reports whether Loom may ask Accessibility about a window: it trusts Loom, and the window is another app's.</summary>
	private static bool CanReach( MacWindow window ) => window.ProcessId != Environment.ProcessId && IsProcessTrusted();

	/// <summary>Calls a visitor on each of an app's Accessibility windows until it returns true.</summary>
	/// <returns>Whether the visitor returned true.</returns>
	private static bool VisitWindows( int processId, Func<nint, bool> visit )
	{
		var app = CreateApplication( processId );
		if ( app == 0 )
			return false;
		try
		{
			_ = SetMessagingTimeout( app, AnswerSeconds );
			var windows = CopyAttribute( app, "AXWindows" );
			if ( windows == 0 )
				return false;
			try
			{
				var count = MacDesktop.ArrayGetCount( windows );
				for ( nint index = 0; index < count; index++ )
				{
					if ( visit( MacDesktop.ArrayGetValueAtIndex( windows, index ) ) )
						return true;
				}
				return false;
			}
			finally
			{
				MacDesktop.Release( windows );
			}
		}
		finally
		{
			MacDesktop.Release( app );
		}
	}

	/// <summary>Reports whether an Accessibility window is minimized.</summary>
	private static bool IsMinimized( nint element )
	{
		var value = CopyAttribute( element, "AXMinimized" );
		try
		{
			return value != 0 && value == Native.Value.True;
		}
		finally
		{
			MacDesktop.Release( value );
		}
	}

	/// <summary>Finds which of some windows an Accessibility window is: by its window number, else by its frame; 0 when none.</summary>
	private static uint Identify( nint element, IEnumerable<MacWindow> windows )
	{
		if ( Native.Value.GetWindow is var read && read != 0 )
		{
			uint answer;
			if ( ((delegate* unmanaged<nint, uint*, int>)read)( element, &answer ) == 0 )
			{
				var number = answer;
				return windows.Any( window => window.Id == number ) ? number : 0;
			}
		}

		MacPoint position = default;
		MacPoint size = default;
		if ( !ReadValue( element, "AXPosition", PointValue, &position ) || !ReadValue( element, "AXSize", SizeValue, &size ) )
			return 0;
		foreach ( var window in windows )
		{
			var bounds = window.Bounds;
			if ( Math.Abs( position.X - bounds.X ) < 2 && Math.Abs( position.Y - bounds.Y ) < 2 && Math.Abs( size.X - bounds.Width ) < 2 && Math.Abs( size.Y - bounds.Height ) < 2 )
				return window.Id;
		}
		return 0;
	}

	/// <summary>Copies an Accessibility attribute, or returns 0; the caller releases it.</summary>
	private static nint CopyAttribute( nint element, string attribute )
	{
		var name = MacDesktop.CreateString( attribute );
		try
		{
			return CopyAttributeValue( element, name, out var value ) == 0 ? value : 0;
		}
		finally
		{
			MacDesktop.Release( name );
		}
	}

	/// <summary>Sets an Accessibility attribute.</summary>
	private static int SetAttribute( nint element, string attribute, nint value )
	{
		var name = MacDesktop.CreateString( attribute );
		try
		{
			return SetAttributeValue( element, name, value );
		}
		finally
		{
			MacDesktop.Release( name );
		}
	}

	/// <summary>Performs an Accessibility action.</summary>
	private static int PerformAction( nint element, string action )
	{
		var name = MacDesktop.CreateString( action );
		try
		{
			return PerformActionNative( element, name );
		}
		finally
		{
			MacDesktop.Release( name );
		}
	}

	/// <summary>Reads a point or size attribute.</summary>
	private static bool ReadValue( nint element, string attribute, int type, MacPoint* value )
	{
		var wrapped = CopyAttribute( element, attribute );
		try
		{
			return wrapped != 0 && ValueGetValue( wrapped, type, value );
		}
		finally
		{
			MacDesktop.Release( wrapped );
		}
	}

	/// <summary>Holds what these helpers read from the frameworks.</summary>
	/// <param name="GetWindow"><c>_AXUIElementGetWindow</c>, which reads an Accessibility window's number, or 0 when macOS lacks it.</param>
	/// <param name="True"><c>kCFBooleanTrue</c>.</param>
	/// <param name="False"><c>kCFBooleanFalse</c>.</param>
	/// <param name="RunningApplication">The <c>NSRunningApplication</c> class, or 0.</param>
	private sealed record Exports( nint GetWindow, nint True, nint False, nint RunningApplication )
	{
		/// <summary>Reads the exports, loading AppKit for its classes.</summary>
		public static Exports Load()
		{
			var services = NativeLibrary.Load( ApplicationServices );
			var foundation = NativeLibrary.Load( MacDesktop.CoreFoundation );
			_ = NativeLibrary.Load( AppKit );
			return new( NativeLibrary.TryGetExport( services, "_AXUIElementGetWindow", out var getWindow ) ? getWindow : 0,
				Marshal.ReadIntPtr( NativeLibrary.GetExport( foundation, "kCFBooleanTrue" ) ), Marshal.ReadIntPtr( NativeLibrary.GetExport( foundation, "kCFBooleanFalse" ) ),
				GetClass( "NSRunningApplication" ) );
		}
	}

	/// <summary>Reports whether the user trusts this process in Accessibility.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXIsProcessTrusted" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool IsProcessTrusted();

	/// <summary>Creates the Accessibility element of an app.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementCreateApplication" )]
	private static extern nint CreateApplication( int processId );

	/// <summary>Sets how long an element's app may take to answer.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementSetMessagingTimeout" )]
	private static extern int SetMessagingTimeout( nint element, float seconds );

	/// <summary>Copies an element's attribute.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementCopyAttributeValue" )]
	private static extern int CopyAttributeValue( nint element, nint attribute, out nint value );

	/// <summary>Sets an element's attribute.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementSetAttributeValue" )]
	private static extern int SetAttributeValue( nint element, nint attribute, nint value );

	/// <summary>Performs an element's action.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementPerformAction" )]
	private static extern int PerformActionNative( nint element, nint action );

	/// <summary>Reads a wrapped point or size.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXValueGetValue" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool ValueGetValue( nint value, int type, void* result );

	/// <summary>Finds an Objective-C class by name, or 0.</summary>
	[DllImport( Runtime, EntryPoint = "objc_getClass" )]
	private static extern nint GetClass( [MarshalAs( UnmanagedType.LPUTF8Str )] string name );

	/// <summary>Finds an Objective-C selector by name.</summary>
	[DllImport( Runtime, EntryPoint = "sel_registerName" )]
	private static extern nint RegisterSelector( [MarshalAs( UnmanagedType.LPUTF8Str )] string name );

	/// <summary>Sends a message without arguments.</summary>
	[DllImport( Runtime, EntryPoint = "objc_msgSend" )]
	private static extern nint Send( nint receiver, nint selector );

	/// <summary>Sends a message with one 32-bit integer.</summary>
	[DllImport( Runtime, EntryPoint = "objc_msgSend" )]
	private static extern nint Send( nint receiver, nint selector, int value );

	/// <summary>Sends a message with a rectangle pointer and two objects, as <c>CGImageForProposedRect:context:hints:</c> takes.</summary>
	[DllImport( Runtime, EntryPoint = "objc_msgSend" )]
	private static extern nint Send( nint receiver, nint selector, MacRect* rect, nint context, nint hints );

	/// <summary>Opens an autorelease pool, so objects the messages return are freed on this thread.</summary>
	[DllImport( Runtime, EntryPoint = "objc_autoreleasePoolPush" )]
	private static extern nint PushPool();

	/// <summary>Frees an autorelease pool and what it holds.</summary>
	[DllImport( Runtime, EntryPoint = "objc_autoreleasePoolPop" )]
	private static extern void PopPool( nint pool );
}
