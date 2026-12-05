using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Holds one window of the control bar on macOS and the Core Animation layer it shows; on the main thread.</summary>
/// <param name="window">The panel.</param>
/// <param name="layer">The layer its content view hosts, which this holds a reference to.</param>
[SupportedOSPlatform( "macos" )]
internal sealed class MacOverlayWindow( nint window, nint layer )
{
	/// <summary>Gets the panel.</summary>
	internal nint Window { get; } = window;

	/// <summary>Gets the layer its content view hosts.</summary>
	internal nint Layer { get; } = layer;

	/// <summary>Stores the frame the panel was last moved to.</summary>
	private MacRect _frame;

	/// <summary>Gets whether the panel is on screen.</summary>
	internal bool IsOrdered { get; private set; }

	/// <summary>Moves the panel to a frame in screen points from the bottom left of the main display, as AppKit counts, and shows it.</summary>
	internal void Show( MacRect frame )
	{
		if ( frame.X != _frame.X || frame.Y != _frame.Y || frame.Width != _frame.Width || frame.Height != _frame.Height )
		{
			_frame = frame;
			MacOverlay.SetFrame( Window, frame );
		}
		if ( IsOrdered )
			return;

		MacOverlay.Send( Window, "orderFrontRegardless" );
		IsOrdered = true;
	}

	/// <summary>Takes the panel off screen.</summary>
	internal void Hide()
	{
		if ( !IsOrdered )
			return;

		MacOverlay.Send( Window, "orderOut:", 0 );
		IsOrdered = false;
	}

	/// <summary>Closes the panel and releases it and its layer.</summary>
	internal void Close()
	{
		Hide();
		MacOverlay.Send( Window, "close" );
		MacOverlay.Send( Window, "release" );
		MacOverlay.Send( Layer, "release" );
	}
}

/// <summary>Calls the Objective-C runtime, AppKit, Core Animation, Core Graphics and Grand Central Dispatch for the control bar on macOS: borderless,
/// transparent panels above every app that never take the focus, each showing one Core Animation layer drawn from Core Graphics bitmaps.</summary>
/// <remarks>Apple silicon only, as all of Loom on macOS: there <c>objc_msgSend</c> returns structures itself, with no <c>_stret</c> variant. AppKit and
/// Core Animation calls run on the main thread, Goo's UI thread (<see cref="RunOnMain"/>); the Core Graphics ones run on any thread.</remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe partial class MacOverlay
{
	/// <summary>Defines the Objective-C runtime.</summary>
	private const string Runtime = "/usr/lib/libobjc.A.dylib";

	/// <summary>Defines the C library, which holds Grand Central Dispatch and the block runtime.</summary>
	private const string System = "/usr/lib/libSystem.B.dylib";

	/// <summary>Defines AppKit.</summary>
	private const string AppKit = "/System/Library/Frameworks/AppKit.framework/AppKit";

	/// <summary>Defines Core Animation.</summary>
	private const string QuartzCore = "/System/Library/Frameworks/QuartzCore.framework/QuartzCore";

	/// <summary>Defines Core Graphics.</summary>
	private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

	/// <summary>Defines <c>NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel</c>: no title bar, and clicks never activate Loom.</summary>
	private const ulong PanelStyle = 1 << 7;

	/// <summary>Defines <c>NSBackingStoreBuffered</c>.</summary>
	private const ulong Buffered = 2;

	/// <summary>Defines <c>NSStatusWindowLevel</c>: above application windows, the Dock and the menu bar. The window server lists the panels in this
	/// layer, which window lists and captures leave out, as they keep application windows (layer 0) only.</summary>
	private const long StatusLevel = 25;

	/// <summary>Defines the panels' collection behavior: on every Space and beside full-screen windows, never moved by Mission Control and never in the
	/// window cycle (<c>CanJoinAllSpaces | Stationary | IgnoresCycle | FullScreenAuxiliary</c>).</summary>
	private const long EverySpace = 1 | 16 | 64 | 256;

	/// <summary>Defines <c>NSWindowSharingNone</c>, which leaves a window out of screen captures.</summary>
	private const long NoSharing = 0;

	/// <summary>Defines <c>NSWindowAnimationBehaviorNone</c>.</summary>
	private const long NoAnimation = 2;

	/// <summary>Defines premultiplied BGRA pixels, as <see cref="ControlLight"/> draws them: <c>kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little</c>.</summary>
	private const uint BgraPixels = 2 | (2 << 12);

	/// <summary>Stores <c>objc_msgSend</c>, which every message goes through, cast to each call's shape.</summary>
	private static readonly nint MsgSend = NativeLibrary.GetExport( NativeLibrary.Load( Runtime ), "objc_msgSend" );

	/// <summary>Stores the main dispatch queue, <c>_dispatch_main_q</c>, which the main thread's run loop drains.</summary>
	private static readonly nint MainQueue = NativeLibrary.GetExport( NativeLibrary.Load( System ), "_dispatch_main_q" );

	/// <summary>Stores the class global blocks point to, <c>_NSConcreteGlobalBlock</c>.</summary>
	private static readonly nint GlobalBlockClass = NativeLibrary.GetExport( NativeLibrary.Load( System ), "_NSConcreteGlobalBlock" );

	/// <summary>Loads AppKit, so its classes exist for a process that has not loaded it yet.</summary>
	static MacOverlay() => NativeLibrary.Load( AppKit );

	/// <summary>Gets whether the calling thread is the main thread.</summary>
	internal static bool IsMainThread => pthread_main_np() != 0;

	/// <summary>Runs a function on the main thread, after what was queued before it.</summary>
	/// <param name="work">The function, which gets <paramref name="context"/>.</param>
	/// <param name="context">The value the function gets.</param>
	internal static void RunOnMain( delegate* unmanaged<nint, void> work, nint context ) => dispatch_async_f( MainQueue, context, work );

	/// <summary>Starts an autorelease pool; <see cref="EndPool"/> drains it.</summary>
	internal static nint StartPool() => objc_autoreleasePoolPush();

	/// <summary>Drains an autorelease pool.</summary>
	internal static void EndPool( nint pool ) => objc_autoreleasePoolPop( pool );

	/// <summary>Reads an exported Objective-C or Core Foundation constant of Core Animation, such as <c>kCATruncationEnd</c>.</summary>
	internal static nint ReadAnimationConstant( string name ) => ReadConstant( QuartzCore, name );

	/// <summary>Gets a class by name.</summary>
	internal static nint Class( string name ) => objc_getClass( name );

	/// <summary>Sends a message without arguments that returns an object, an integer or nothing.</summary>
	internal static nint Send( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, nint>)MsgSend)( receiver, sel_registerName( selector ) );

	/// <summary>Sends a message with one object or integer argument.</summary>
	internal static nint Send( nint receiver, string selector, nint argument ) =>
		((delegate* unmanaged<nint, nint, nint, nint>)MsgSend)( receiver, sel_registerName( selector ), argument );

	/// <summary>Sends a message with a mask and a block, which adds an event monitor.</summary>
	internal static nint Send( nint receiver, string selector, ulong mask, nint block ) =>
		((delegate* unmanaged<nint, nint, ulong, nint, nint>)MsgSend)( receiver, sel_registerName( selector ), mask, block );

	/// <summary>Sends a message with one boolean argument.</summary>
	internal static void SendBool( nint receiver, string selector, bool value ) =>
		((delegate* unmanaged<nint, nint, byte, void>)MsgSend)( receiver, sel_registerName( selector ), value ? (byte)1 : (byte)0 );

	/// <summary>Sends a message with one floating-point argument.</summary>
	internal static void SendDouble( nint receiver, string selector, double value ) =>
		((delegate* unmanaged<nint, nint, double, void>)MsgSend)( receiver, sel_registerName( selector ), value );

	/// <summary>Sends a message with one rectangle argument, such as a layer's frame.</summary>
	internal static void SendRect( nint receiver, string selector, MacRect value ) =>
		((delegate* unmanaged<nint, nint, MacRect, void>)MsgSend)( receiver, sel_registerName( selector ), value );

	/// <summary>Sends a message that returns a rectangle.</summary>
	internal static MacRect ReadRect( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, MacRect>)MsgSend)( receiver, sel_registerName( selector ) );

	/// <summary>Sends a message that returns a point or a size.</summary>
	internal static MacPoint ReadPoint( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, MacPoint>)MsgSend)( receiver, sel_registerName( selector ) );

	/// <summary>Sends a message that returns a floating-point number.</summary>
	internal static double ReadDouble( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, double>)MsgSend)( receiver, sel_registerName( selector ) );

	/// <summary>Sends a message that returns a 16-bit number, such as a key code.</summary>
	internal static ushort ReadShort( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, ushort>)MsgSend)( receiver, sel_registerName( selector ) );

	/// <summary>Sends a message that returns a boolean.</summary>
	internal static bool ReadBool( nint receiver, string selector ) => ((delegate* unmanaged<nint, nint, byte>)MsgSend)( receiver, sel_registerName( selector ) ) != 0;

	/// <summary>Gets the system font of a size and weight (<c>NSFontWeight</c>, 0 regular).</summary>
	internal static nint CreateFont( double size, double weight ) =>
		((delegate* unmanaged<nint, nint, double, double, nint>)MsgSend)( Class( "NSFont" ), sel_registerName( "systemFontOfSize:weight:" ), size, weight );

	/// <summary>Moves a window to a frame in screen points from the bottom left of the main display, without drawing it at once.</summary>
	internal static void SetFrame( nint window, MacRect frame ) =>
		((delegate* unmanaged<nint, nint, MacRect, byte, void>)MsgSend)( window, sel_registerName( "setFrame:display:" ), frame, 0 );

	/// <summary>Creates a panel for the control bar, off screen: borderless, transparent, without a shadow, above every app and on every Space, never
	/// activating Loom or taking the focus, left out of captures, and hosting one layer. Click-through unless it takes clicks.</summary>
	internal static MacOverlayWindow CreateWindow( bool isClickThrough )
	{
		var window = ((delegate* unmanaged<nint, nint, MacRect, ulong, ulong, byte, nint>)MsgSend)( Send( Class( "NSPanel" ), "alloc" ),
			sel_registerName( "initWithContentRect:styleMask:backing:defer:" ), new() { Width = 1, Height = 1 }, PanelStyle, Buffered, 0 );
		SendBool( window, "setReleasedWhenClosed:", false );
		SendBool( window, "setOpaque:", false );
		Send( window, "setBackgroundColor:", Send( Class( "NSColor" ), "clearColor" ) );
		SendBool( window, "setHasShadow:", false );
		SendBool( window, "setIgnoresMouseEvents:", isClickThrough );
		// A panel hides while its app is inactive, which Loom is while the agent uses another app.
		SendBool( window, "setHidesOnDeactivate:", false );
		SendBool( window, "setCanHide:", false );
		Send( window, "setLevel:", (nint)StatusLevel );
		Send( window, "setCollectionBehavior:", (nint)EverySpace );
		Send( window, "setSharingType:", (nint)NoSharing );
		Send( window, "setAnimationBehavior:", (nint)NoAnimation );

		// Setting the layer before asking for one makes the view host it, so AppKit never draws over its contents.
		var layer = Send( Send( Class( "CALayer" ), "alloc" ), "init" );
		var view = Send( window, "contentView" );
		Send( view, "setLayer:", layer );
		SendBool( view, "setWantsLayer:", true );
		return new( window, layer );
	}

	/// <summary>Starts a Core Animation transaction whose changes show at once, without implicit animations; <see cref="EndChanges"/> commits it.</summary>
	internal static void StartChanges()
	{
		var transaction = Class( "CATransaction" );
		Send( transaction, "begin" );
		SendBool( transaction, "setDisableActions:", true );
	}

	/// <summary>Commits the transaction <see cref="StartChanges"/> started.</summary>
	internal static void EndChanges() => Send( Class( "CATransaction" ), "commit" );

	/// <summary>Creates a layer of a class, such as <c>CALayer</c> or <c>CATextLayer</c>, as a sublayer of another; the parent holds it.</summary>
	internal static nint AddLayer( nint parent, string type )
	{
		var layer = Send( Send( Class( type ), "alloc" ), "init" );
		Send( parent, "addSublayer:", layer );
		Send( layer, "release" );
		return layer;
	}

	/// <summary>Sets a color property of a layer, such as <c>setBackgroundColor:</c>, to a Windows COLORREF (<c>0x00BBGGRR</c>).</summary>
	internal static void SetColor( nint layer, string selector, uint color )
	{
		var value = ColorCreateSrgb( (color & 0xFF) / 255.0, ((color >> 8) & 0xFF) / 255.0, ((color >> 16) & 0xFF) / 255.0, 1 );
		Send( layer, selector, value );
		ColorRelease( value );
	}

	/// <summary>Sets a text layer's text.</summary>
	internal static void SetText( nint layer, string text )
	{
		var value = MacDesktop.CreateString( text );
		Send( layer, "setString:", value );
		MacDesktop.Release( value );
	}

	/// <summary>Creates a bitmap of premultiplied BGRA pixels, top-down, in a color space, whose memory Core Graphics owns; <see cref="ReleaseBitmap"/>
	/// frees it. A bitmap in the color space of the display it shows on reaches the screen as is, where any other would be converted on the main thread
	/// for every image.</summary>
	internal static nint CreateBitmap( int width, int height, nint space ) => BitmapContextCreate( null, width, height, 8, width * 4, space, BgraPixels );

	/// <summary>Copies a display's color space; <see cref="ReleaseSpace"/> releases it.</summary>
	internal static nint CopySpace( uint display ) => DisplayCopyColorSpace( display );

	/// <summary>Releases a color space, ignoring none.</summary>
	internal static void ReleaseSpace( nint space )
	{
		if ( space != 0 )
			ColorSpaceRelease( space );
	}

	/// <summary>Converts a Windows COLORREF (<c>0x00BBGGRR</c>) in sRGB into blue, green and red from 0 to 1 in a color space with three components.</summary>
	internal static (float B, float G, float R) MatchColor( uint color, nint space )
	{
		var source = ColorCreateSrgb( (color & 0xFF) / 255.0, ((color >> 8) & 0xFF) / 255.0, ((color >> 16) & 0xFF) / 255.0, 1 );
		var matched = ColorCreateCopyByMatchingToColorSpace( space, 0 /* kCGRenderingIntentDefault */, source, 0 );
		try
		{
			if ( matched == 0 || ColorGetNumberOfComponents( matched ) < 3 )
				return ControlLight.ReadColor( color );
			var components = ColorGetComponents( matched );
			return ((float)Math.Clamp( components[2], 0, 1 ), (float)Math.Clamp( components[1], 0, 1 ), (float)Math.Clamp( components[0], 0, 1 ));
		}
		finally
		{
			ColorRelease( source );
			if ( matched != 0 )
				ColorRelease( matched );
		}
	}

	/// <summary>Gets a bitmap's pixels.</summary>
	internal static uint* ReadPixels( nint bitmap ) => (uint*)BitmapContextGetData( bitmap );

	/// <summary>Copies a bitmap's pixels into an image, which a layer shows; the caller releases it.</summary>
	internal static nint CreateImage( nint bitmap ) => BitmapContextCreateImage( bitmap );

	/// <summary>Frees a bitmap, ignoring none.</summary>
	internal static void ReleaseBitmap( nint bitmap )
	{
		if ( bitmap != 0 )
			ContextRelease( bitmap );
	}

	/// <summary>Releases an image, ignoring none.</summary>
	internal static void ReleaseImage( nint image )
	{
		if ( image != 0 )
			MacDesktop.ReleaseImage( image );
	}

	/// <summary>Reads the pointer's position in screen points from the top left of the main display.</summary>
	internal static MacPoint ReadPointer()
	{
		var current = EventCreate( 0 );
		try
		{
			return current == 0 ? default : EventGetLocation( current );
		}
		finally
		{
			MacDesktop.Release( current );
		}
	}

	/// <summary>Finds the display that holds a point in screen points from the top left of the main display, else the main display, and its pixels per
	/// point, else 1.</summary>
	internal static (uint Display, double Scale) FindDisplay( MacPoint point )
	{
		uint display;
		if ( GetDisplaysWithPoint( point, 1, &display, out var count ) != 0 || count == 0 )
			display = MacDesktop.MainDisplayId();
		var bounds = MacDesktop.DisplayBounds( display );
		return (display, MacDesktop.ReadPixelSize( display ) is { Width: > 0 } size && bounds.Width > 0 ? size.Width / bounds.Width : 1);
	}

	/// <summary>Turns a rectangle in screen points from the top left of the main display, as the window server counts, into one from its bottom left,
	/// as AppKit counts.</summary>
	internal static MacRect ToAppKit( MacRect rect ) => rect with { Y = MacDesktop.DisplayBounds( MacDesktop.MainDisplayId() ).Height - rect.Y - rect.Height };

	/// <summary>Creates a block that Objective-C code calls with one argument, such as an event monitor's handler. It claims to be global, so the
	/// runtime never copies or frees it; it lives for as long as the process.</summary>
	/// <param name="invoke">The block's invoke function; its first argument is the block.</param>
	internal static nint CreateBlock( nint invoke )
	{
		var block = (BlockLiteral*)NativeMemory.AllocZeroed( (nuint)sizeof( BlockLiteral ) );
		block->Isa = GlobalBlockClass;
		block->Flags = 1 << 28;
		block->Invoke = invoke;
		block->Descriptor = (nint)(&block->Reserved);
		block->Size = (nuint)sizeof( BlockLiteral );
		return (nint)block;
	}

	/// <summary>Reads an exported constant of a framework.</summary>
	private static nint ReadConstant( string library, string name ) => Marshal.ReadIntPtr( NativeLibrary.GetExport( NativeLibrary.Load( library ), name ) );

	/// <summary>Mirrors a block literal with its descriptor inline.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct BlockLiteral
	{
		/// <summary>The block's class.</summary>
		public nint Isa;

		/// <summary>The block flags.</summary>
		public int Flags;

		/// <summary>Reserved.</summary>
		public int Reserved2;

		/// <summary>The invoke function.</summary>
		public nint Invoke;

		/// <summary>The descriptor, which points at <see cref="Reserved"/>.</summary>
		public nint Descriptor;

		/// <summary>The descriptor's reserved field.</summary>
		public nuint Reserved;

		/// <summary>The descriptor's size field.</summary>
		public nuint Size;
	}

	/// <summary>Finds a class.</summary>
	[LibraryImport( Runtime, StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint objc_getClass( string name );

	/// <summary>Registers a selector, or finds a registered one.</summary>
	[LibraryImport( Runtime, StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint sel_registerName( string name );

	/// <summary>Starts an autorelease pool.</summary>
	[LibraryImport( Runtime )]
	private static partial nint objc_autoreleasePoolPush();

	/// <summary>Drains an autorelease pool.</summary>
	[LibraryImport( Runtime )]
	private static partial void objc_autoreleasePoolPop( nint pool );

	/// <summary>Queues a function on a dispatch queue.</summary>
	[LibraryImport( System )]
	private static partial void dispatch_async_f( nint queue, nint context, delegate* unmanaged<nint, void> work );

	/// <summary>Reports whether the calling thread is the main thread.</summary>
	[LibraryImport( System )]
	private static partial int pthread_main_np();

	/// <summary>Creates a named color space.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGColorSpaceCreateWithName" )]
	private static partial nint ColorSpaceCreateWithName( nint name );

	/// <summary>Creates an sRGB color.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGColorCreateSRGB" )]
	private static partial nint ColorCreateSrgb( double red, double green, double blue, double alpha );

	/// <summary>Releases a color.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGColorRelease" )]
	private static partial void ColorRelease( nint color );

	/// <summary>Converts a color into a color space.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGColorCreateCopyByMatchingToColorSpace" )]
	private static partial nint ColorCreateCopyByMatchingToColorSpace( nint space, int intent, nint color, nint options );

	/// <summary>Counts a color's components, alpha included.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGColorGetNumberOfComponents" )]
	private static partial nint ColorGetNumberOfComponents( nint color );

	/// <summary>Reads a color's components.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGColorGetComponents" )]
	private static partial double* ColorGetComponents( nint color );

	/// <summary>Copies a display's color space.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGDisplayCopyColorSpace" )]
	private static partial nint DisplayCopyColorSpace( uint display );

	/// <summary>Releases a color space.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGColorSpaceRelease" )]
	private static partial void ColorSpaceRelease( nint space );

	/// <summary>Creates a bitmap context.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGBitmapContextCreate" )]
	private static partial nint BitmapContextCreate( void* data, nint width, nint height, nint bitsPerComponent, nint bytesPerRow, nint space, uint bitmapInfo );

	/// <summary>Gets a bitmap context's pixels.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGBitmapContextGetData" )]
	private static partial void* BitmapContextGetData( nint context );

	/// <summary>Copies a bitmap context into an image.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGBitmapContextCreateImage" )]
	private static partial nint BitmapContextCreateImage( nint context );

	/// <summary>Releases a context.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGContextRelease" )]
	private static partial void ContextRelease( nint context );

	/// <summary>Creates an empty event, which carries the pointer's position.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGEventCreate" )]
	private static partial nint EventCreate( nint source );

	/// <summary>Reads an event's position.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGEventGetLocation" )]
	private static partial MacPoint EventGetLocation( nint value );

	/// <summary>Lists the displays that hold a point.</summary>
	[LibraryImport( CoreGraphics, EntryPoint = "CGGetDisplaysWithPoint" )]
	private static partial int GetDisplaysWithPoint( MacPoint point, uint max, uint* displays, out uint count );
}
