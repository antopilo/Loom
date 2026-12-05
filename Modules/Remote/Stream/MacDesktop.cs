using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Describes one window of the macOS window server.</summary>
/// <param name="Id">The window number, the <c>hwnd</c> a client passes to <c>cap.start</c>.</param>
/// <param name="ProcessId">The owning process.</param>
/// <param name="Owner">The owning application's name.</param>
/// <param name="Name">The window's title; macOS gives it only with the Screen Recording permission, so it may be empty.</param>
/// <param name="Bounds">The window's frame in points, from the top left of the main display.</param>
/// <param name="IsOnscreen">Whether the window shows on the current Space, not minimized or hidden.</param>
internal readonly record struct MacWindow( uint Id, int ProcessId, string Owner, string Name, MacRect Bounds, bool IsOnscreen );

/// <summary>Mirrors <c>CGRect</c>: an origin and a size in points.</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MacRect
{
	/// <summary>The left edge.</summary>
	public double X;

	/// <summary>The top edge.</summary>
	public double Y;

	/// <summary>The width.</summary>
	public double Width;

	/// <summary>The height.</summary>
	public double Height;
}

/// <summary>Mirrors <c>CGPoint</c>.</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MacPoint
{
	/// <summary>The horizontal position.</summary>
	public double X;

	/// <summary>The vertical position.</summary>
	public double Y;
}

/// <summary>Reads this Mac's windows and screens from the window server, captures them and encodes JPEG, with Core Graphics, Core Foundation and Image I/O.</summary>
/// <remarks>
/// Listing windows and screens needs no permission, though macOS hides other apps' window titles without Screen Recording, so a window is then named
/// after its app. Capturing needs Screen Recording (<see cref="EnsureCapture"/>): without it macOS returns only the desktop, so Loom refuses with a
/// message saying where to allow it, and asks macOS to prompt once. Sizes are physical pixels, as on Windows: points times the display's scale.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal static unsafe class MacDesktop
{
	/// <summary>Defines the message when Loom may not capture the screen.</summary>
	internal const string CaptureDenied = "macOS does not let Loom capture windows yet. Allow Loom in System Settings › Privacy & Security › Screen Recording, then try again.";

	/// <summary>Defines Core Graphics.</summary>
	private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

	/// <summary>Defines Core Foundation.</summary>
	internal const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

	/// <summary>Defines Image I/O.</summary>
	private const string ImageIo = "/System/Library/Frameworks/ImageIO.framework/ImageIO";

	/// <summary>Defines <c>kCGWindowListOptionAll</c>: every window, on screen or not.</summary>
	private const uint AllWindows = 0;

	/// <summary>Defines <c>kCGWindowListOptionOnScreenOnly</c>.</summary>
	private const uint OnScreenOnly = 1;

	/// <summary>Defines <c>kCGWindowListOptionIncludingWindow</c>.</summary>
	private const uint IncludingWindow = 8;

	/// <summary>Defines <c>kCGWindowListExcludeDesktopElements</c>.</summary>
	private const uint ExcludeDesktopElements = 16;

	/// <summary>Defines <c>kCGWindowImageBoundsIgnoreFraming</c>, which leaves the window's shadow out.</summary>
	private const uint IgnoreFraming = 1;

	/// <summary>Defines <c>kCGNumberSInt64Type</c>.</summary>
	private const int Int64Number = 4;

	/// <summary>Defines <c>kCFNumberFloat64Type</c>.</summary>
	private const int DoubleNumber = 6;

	/// <summary>Defines BGRA pixels with an ignored alpha byte: <c>kCGImageAlphaNoneSkipFirst | kCGBitmapByteOrder32Little</c>.</summary>
	private const uint BgrxPixels = 6 | (2 << 12);

	/// <summary>Defines premultiplied RGBA pixels: <c>kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big</c>.</summary>
	private const uint PremultipliedRgba = 1 | (4 << 12);

	/// <summary>Defines <c>kCGInterpolationHigh</c>.</summary>
	private const int HighInterpolation = 3;

	/// <summary>Holds the window server's dictionary keys and Image I/O's options, read once.</summary>
	private static readonly Lazy<Keys> Names = new( Keys.Load );

	/// <summary>Gets whether macOS lets Loom capture windows and screens: the Screen Recording permission.</summary>
	internal static bool CanCapture => PreflightScreenCaptureAccess();

	/// <summary>Refuses a capture macOS would not allow, asking it to prompt the user once.</summary>
	/// <exception cref="NotSupportedException">Loom lacks the Screen Recording permission.</exception>
	internal static void EnsureCapture()
	{
		if ( CanCapture )
			return;

		_ = RequestScreenCaptureAccess();
		throw new NotSupportedException( CaptureDenied );
	}

	/// <summary>Lists the normal application windows with an area: the ones on the current Space, front first, as Command-Tab's apps show them, then
	/// the minimized ones.</summary>
	/// <remarks>Only Accessibility tells a minimized window from the other windows off screen, such as an app's hidden or closed ones
	/// (<see cref="MacWindows.FindMinimized"/>), so without that permission the list has the current Space's windows alone. Loom's own windows off
	/// screen are its overlays and hidden helpers, never listed.</remarks>
	internal static IReadOnlyList<MacWindow> ListWindows()
	{
		var windows = ReadWindows( WindowListCopyWindowInfo( OnScreenOnly | ExcludeDesktopElements, 0 ) ).Where( HasArea ).ToList();
		var shown = windows.Select( window => window.Id ).ToHashSet();
		var hidden = ReadWindows( WindowListCopyWindowInfo( AllWindows | ExcludeDesktopElements, 0 ) )
			.Where( window => !window.IsOnscreen && !shown.Contains( window.Id ) && window.ProcessId != Environment.ProcessId && HasArea( window ) ).ToList();
		var minimized = MacWindows.FindMinimized( hidden );
		windows.AddRange( hidden.Where( window => minimized.Contains( window.Id ) ) );
		return windows;
	}

	/// <summary>Finds a window by its number, on screen or not, or null when it closed.</summary>
	/// <remarks>A window-list query that includes one window answers only while the window is on screen, so this reads its description instead.</remarks>
	internal static MacWindow? FindWindow( long id )
	{
		if ( id is <= 0 or > uint.MaxValue )
			return null;

		// The array holds the window number itself in place of an object, as CGWindowListCreateDescriptionFromArray takes it.
		var number = (nint)id;
		var ids = ArrayCreate( 0, &number, 1, 0 );
		try
		{
			return ReadWindows( WindowListCreateDescriptionFromArray( ids ) ).Cast<MacWindow?>().FirstOrDefault( window => window!.Value.Id == id );
		}
		finally
		{
			Release( ids );
		}
	}

	/// <summary>Lists the active displays, the main one first: their ids and bounds in points.</summary>
	internal static IReadOnlyList<(uint Display, MacRect Bounds)> ListScreens()
	{
		var ids = new uint[16];
		if ( GetActiveDisplayList( (uint)ids.Length, ids, out var count ) != 0 )
			return [];
		var main = MainDisplayId();
		return [.. ids.Take( (int)count ).OrderByDescending( id => id == main ).Select( id => (id, DisplayBounds( id )) )];
	}

	/// <summary>Converts a rectangle in points to physical pixels at the scale of the display that holds its centre.</summary>
	internal static (int Width, int Height) ToPixels( MacRect bounds )
	{
		var scale = ReadScale( new() { X = bounds.X + bounds.Width / 2, Y = bounds.Y + bounds.Height / 2 } );
		return ((int)Math.Round( bounds.Width * scale ), (int)Math.Round( bounds.Height * scale ));
	}

	/// <summary>Reads a display's pixel size from its current mode, or null.</summary>
	internal static (int Width, int Height)? ReadPixelSize( uint display )
	{
		var mode = DisplayCopyDisplayMode( display );
		if ( mode == 0 )
			return null;
		try
		{
			return ((int)DisplayModeGetPixelWidth( mode ), (int)DisplayModeGetPixelHeight( mode ));
		}
		finally
		{
			DisplayModeRelease( mode );
		}
	}

	/// <summary>Captures a window's image without its shadow, or returns 0 when macOS has none for it; the caller releases it.</summary>
	internal static nint CaptureWindowImage( uint window ) =>
		WindowListCreateImage( new() { X = double.PositiveInfinity, Y = double.PositiveInfinity }, IncludingWindow, window, IgnoreFraming );

	/// <summary>Captures a display's image, or returns 0; the caller releases it.</summary>
	internal static nint CaptureDisplayImage( uint display ) => DisplayCreateImage( display );

	/// <summary>Gets an image's size in pixels.</summary>
	internal static (int Width, int Height) ReadImageSize( nint image ) => ((int)ImageGetWidth( image ), (int)ImageGetHeight( image ));

	/// <summary>Draws an image scaled into BGRA pixels of a size.</summary>
	/// <param name="image">The image.</param>
	/// <param name="pixels">The destination, <paramref name="width"/> × <paramref name="height"/> × 4 bytes.</param>
	/// <param name="width">The destination width.</param>
	/// <param name="height">The destination height.</param>
	internal static void DrawImage( nint image, byte[] pixels, int width, int height )
	{
		Array.Clear( pixels );
		fixed ( byte* data = pixels )
		{
			var context = CreateBitmapContext( data, width, height );
			try
			{
				ContextSetInterpolationQuality( context, HighInterpolation );
				ContextDrawImage( context, new() { Width = width, Height = height }, image );
			}
			finally
			{
				ContextRelease( context );
			}
		}
	}

	/// <summary>Releases an image.</summary>
	internal static void ReleaseImage( nint image ) => ImageRelease( image );

	/// <summary>Draws an image scaled into a square of premultiplied RGBA pixels.</summary>
	/// <param name="image">The image.</param>
	/// <param name="size">The side of the square in pixels.</param>
	internal static byte[] DrawRgba( nint image, int size )
	{
		var pixels = new byte[size * size * 4];
		fixed ( byte* data = pixels )
		{
			var context = CreateBitmapContext( data, size, size, PremultipliedRgba );
			try
			{
				ContextSetInterpolationQuality( context, HighInterpolation );
				ContextDrawImage( context, new() { Width = size, Height = size }, image );
			}
			finally
			{
				ContextRelease( context );
			}
		}
		return pixels;
	}

	/// <summary>Encodes a frame as a baseline JPEG with Image I/O.</summary>
	/// <param name="frame">The BGRA pixels; alpha is ignored.</param>
	/// <param name="quality">The quality from 0 to 1.</param>
	/// <exception cref="InvalidOperationException">Image I/O failed.</exception>
	internal static byte[] EncodeJpeg( BgraFrame frame, double quality )
	{
		var names = Names.Value;
		nint image;
		fixed ( byte* data = frame.Pixels )
		{
			var context = CreateBitmapContext( data, frame.Width, frame.Height );
			image = BitmapContextCreateImage( context );
			ContextRelease( context );
		}
		if ( image == 0 )
			throw new InvalidOperationException( "macOS could not read the frame to encode it." );

		var output = DataCreateMutable( 0, 0 );
		var type = CreateString( "public.jpeg" );
		var number = NumberCreate( 0, DoubleNumber, &quality );
		var key = names.LossyQuality;
		var options = DictionaryCreate( 0, &key, &number, 1, names.KeyCallbacks, names.ValueCallbacks );
		var destination = ImageDestinationCreateWithData( output, type, 1, 0 );
		try
		{
			if ( destination == 0 )
				throw new InvalidOperationException( "macOS has no JPEG encoder." );
			ImageDestinationAddImage( destination, image, options );
			if ( !ImageDestinationFinalize( destination ) )
				throw new InvalidOperationException( "macOS could not encode the frame as JPEG." );
			return new ReadOnlySpan<byte>( DataGetBytePtr( output ), (int)DataGetLength( output ) ).ToArray();
		}
		finally
		{
			Release( destination );
			Release( options );
			Release( number );
			Release( type );
			Release( output );
			ImageRelease( image );
		}
	}

	/// <summary>Decodes a JPEG, or any image Image I/O reads, to BGRA pixels.</summary>
	/// <exception cref="InvalidOperationException">The data is no image.</exception>
	internal static BgraFrame DecodeImage( byte[] encoded )
	{
		nint data;
		fixed ( byte* bytes = encoded )
			data = DataCreate( 0, bytes, encoded.Length );
		var source = ImageSourceCreateWithData( data, 0 );
		var image = source == 0 ? 0 : ImageSourceCreateImageAtIndex( source, 0, 0 );
		try
		{
			if ( image == 0 )
				throw new InvalidOperationException( "The data is not an image macOS can read." );
			var (width, height) = ReadImageSize( image );
			var pixels = new byte[width * height * 4];
			DrawImage( image, pixels, width, height );
			return new( width, height, pixels );
		}
		finally
		{
			if ( image != 0 )
				ImageRelease( image );
			Release( source );
			Release( data );
		}
	}

	/// <summary>Creates a Core Foundation string; the caller releases it.</summary>
	internal static nint CreateString( string text )
	{
		fixed ( char* characters = text )
			return StringCreateWithCharacters( 0, characters, text.Length );
	}

	/// <summary>Reads a Core Foundation string, or empty for none.</summary>
	internal static string ReadString( nint text )
	{
		if ( text == 0 )
			return "";
		var length = StringGetLength( text );
		var buffer = new char[length];
		fixed ( char* characters = buffer )
			StringGetCharacters( text, new() { Location = 0, Length = length }, characters );
		return new string( buffer );
	}

	/// <summary>Releases a Core Foundation object, ignoring none.</summary>
	internal static void Release( nint value )
	{
		if ( value != 0 )
			CFRelease( value );
	}

	/// <summary>Reads the windows of a window list, then releases it.</summary>
	private static List<MacWindow> ReadWindows( nint list )
	{
		var names = Names.Value;
		var windows = new List<MacWindow>();
		if ( list == 0 )
			return windows;
		try
		{
			var count = ArrayGetCount( list );
			for ( nint index = 0; index < count; index++ )
			{
				var entry = ArrayGetValueAtIndex( list, index );
				// Layer 0 holds application windows; menus, the Dock and status items sit above it.
				if ( ReadNumber( entry, names.Layer ) != 0 || ReadNumber( entry, names.Alpha, isDouble: true ) <= 0 )
					continue;
				if ( !RectMakeWithDictionaryRepresentation( DictionaryGetValue( entry, names.Bounds ), out var bounds ) )
					continue;
				var isOnscreen = DictionaryGetValue( entry, names.IsOnscreen ) is var flag && flag != 0 && BooleanGetValue( flag );
				windows.Add( new( (uint)ReadNumber( entry, names.Number ), (int)ReadNumber( entry, names.OwnerProcess ), ReadString( DictionaryGetValue( entry, names.OwnerName ) ).Trim(),
					ReadString( DictionaryGetValue( entry, names.Name ) ).Trim(), bounds, isOnscreen ) );
			}
		}
		finally
		{
			CFRelease( list );
		}
		return windows;
	}

	/// <summary>Reads a number of a window's dictionary, or 0 when it is missing.</summary>
	private static double ReadNumber( nint entry, nint key, bool isDouble = false )
	{
		var value = DictionaryGetValue( entry, key );
		if ( value == 0 )
			return 0;
		if ( isDouble )
		{
			double number = 0;
			return NumberGetValue( value, DoubleNumber, &number ) ? number : 0;
		}
		long integer = 0;
		return NumberGetValue( value, Int64Number, &integer ) ? integer : 0;
	}

	/// <summary>Reads the pixels per point of the display that holds a point, else the main display's, else 1.</summary>
	private static double ReadScale( MacPoint point )
	{
		uint display;
		if ( GetDisplaysWithPoint( point, 1, &display, out var count ) != 0 || count == 0 )
			display = MainDisplayId();
		var bounds = DisplayBounds( display );
		return ReadPixelSize( display ) is { Width: > 0 } size && bounds.Width > 0 ? size.Width / bounds.Width : 1;
	}

	/// <summary>Reports whether a window has an area, unlike the one-point windows apps keep for their own use.</summary>
	private static bool HasArea( MacWindow window ) => window.Bounds.Width > 1 && window.Bounds.Height > 1;

	/// <summary>Creates a bitmap context over pixels, BGRX unless another layout is asked for; the caller releases it.</summary>
	private static nint CreateBitmapContext( byte* data, int width, int height, uint layout = BgrxPixels )
	{
		var space = ColorSpaceCreateDeviceRgb();
		try
		{
			return BitmapContextCreate( data, width, height, 8, width * 4, space, layout );
		}
		finally
		{
			ColorSpaceRelease( space );
		}
	}

	/// <summary>Holds the exported constants Loom reads.</summary>
	private sealed record Keys( nint Number, nint Layer, nint Alpha, nint Bounds, nint OwnerProcess, nint OwnerName, nint Name, nint IsOnscreen, nint LossyQuality,
		nint KeyCallbacks, nint ValueCallbacks )
	{
		/// <summary>Reads the constants from the frameworks.</summary>
		public static Keys Load()
		{
			var graphics = NativeLibrary.Load( CoreGraphics );
			var imageIo = NativeLibrary.Load( ImageIo );
			var foundation = NativeLibrary.Load( CoreFoundation );
			nint Read( nint library, string name ) => Marshal.ReadIntPtr( NativeLibrary.GetExport( library, name ) );
			return new( Read( graphics, "kCGWindowNumber" ), Read( graphics, "kCGWindowLayer" ), Read( graphics, "kCGWindowAlpha" ), Read( graphics, "kCGWindowBounds" ),
				Read( graphics, "kCGWindowOwnerPID" ), Read( graphics, "kCGWindowOwnerName" ), Read( graphics, "kCGWindowName" ), Read( graphics, "kCGWindowIsOnscreen" ),
				Read( imageIo, "kCGImageDestinationLossyCompressionQuality" ),
				NativeLibrary.GetExport( foundation, "kCFTypeDictionaryKeyCallBacks" ), NativeLibrary.GetExport( foundation, "kCFTypeDictionaryValueCallBacks" ) );
		}
	}

	/// <summary>Mirrors <c>CFRange</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct Range
	{
		/// <summary>The first index.</summary>
		public nint Location;

		/// <summary>The count.</summary>
		public nint Length;
	}

	/// <summary>Reports whether this process may capture the screen, without prompting.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGPreflightScreenCaptureAccess" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool PreflightScreenCaptureAccess();

	/// <summary>Asks macOS to prompt the user for screen capture once.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGRequestScreenCaptureAccess" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool RequestScreenCaptureAccess();

	/// <summary>Lists windows as dictionaries.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGWindowListCopyWindowInfo" )]
	private static extern nint WindowListCopyWindowInfo( uint options, uint relativeTo );

	/// <summary>Describes windows by their numbers, on screen or not, as dictionaries.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGWindowListCreateDescriptionFromArray" )]
	private static extern nint WindowListCreateDescriptionFromArray( nint windows );

	/// <summary>Captures windows as an image.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGWindowListCreateImage" )]
	private static extern nint WindowListCreateImage( MacRect bounds, uint options, uint window, uint imageOptions );

	/// <summary>Captures a display as an image.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayCreateImage" )]
	private static extern nint DisplayCreateImage( uint display );

	/// <summary>Reads a rectangle from its dictionary form.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGRectMakeWithDictionaryRepresentation" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool RectMakeWithDictionaryRepresentation( nint dictionary, out MacRect rect );

	/// <summary>Lists the active displays.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGGetActiveDisplayList" )]
	private static extern int GetActiveDisplayList( uint max, [Out] uint[] displays, out uint count );

	/// <summary>Lists the displays that hold a point.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGGetDisplaysWithPoint" )]
	private static extern int GetDisplaysWithPoint( MacPoint point, uint max, uint* displays, out uint count );

	/// <summary>Gets the main display.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGMainDisplayID" )]
	internal static extern uint MainDisplayId();

	/// <summary>Gets a display's bounds in points.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayBounds" )]
	internal static extern MacRect DisplayBounds( uint display );

	/// <summary>Copies a display's current mode.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayCopyDisplayMode" )]
	internal static extern nint DisplayCopyDisplayMode( uint display );

	/// <summary>Gets a mode's width in pixels.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayModeGetPixelWidth" )]
	internal static extern nuint DisplayModeGetPixelWidth( nint mode );

	/// <summary>Gets a mode's height in pixels.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayModeGetPixelHeight" )]
	internal static extern nuint DisplayModeGetPixelHeight( nint mode );

	/// <summary>Releases a display mode.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayModeRelease" )]
	internal static extern void DisplayModeRelease( nint mode );

	/// <summary>Gets an image's width.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGImageGetWidth" )]
	private static extern nuint ImageGetWidth( nint image );

	/// <summary>Gets an image's height.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGImageGetHeight" )]
	private static extern nuint ImageGetHeight( nint image );

	/// <summary>Releases an image.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGImageRelease" )]
	private static extern void ImageRelease( nint image );

	/// <summary>Creates the device RGB color space.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGColorSpaceCreateDeviceRGB" )]
	private static extern nint ColorSpaceCreateDeviceRgb();

	/// <summary>Releases a color space.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGColorSpaceRelease" )]
	private static extern void ColorSpaceRelease( nint space );

	/// <summary>Creates a bitmap context over memory.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGBitmapContextCreate" )]
	private static extern nint BitmapContextCreate( byte* data, nint width, nint height, nint bitsPerComponent, nint bytesPerRow, nint space, uint bitmapInfo );

	/// <summary>Copies a bitmap context into an image.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGBitmapContextCreateImage" )]
	private static extern nint BitmapContextCreateImage( nint context );

	/// <summary>Sets how a context scales images.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGContextSetInterpolationQuality" )]
	private static extern void ContextSetInterpolationQuality( nint context, int quality );

	/// <summary>Draws an image into a rectangle of a context.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGContextDrawImage" )]
	private static extern void ContextDrawImage( nint context, MacRect rect, nint image );

	/// <summary>Releases a context.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGContextRelease" )]
	private static extern void ContextRelease( nint context );

	/// <summary>Creates an image destination that writes into data.</summary>
	[DllImport( ImageIo, EntryPoint = "CGImageDestinationCreateWithData" )]
	private static extern nint ImageDestinationCreateWithData( nint data, nint type, nint count, nint options );

	/// <summary>Adds an image to a destination.</summary>
	[DllImport( ImageIo, EntryPoint = "CGImageDestinationAddImage" )]
	private static extern void ImageDestinationAddImage( nint destination, nint image, nint properties );

	/// <summary>Writes a destination's data.</summary>
	[DllImport( ImageIo, EntryPoint = "CGImageDestinationFinalize" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool ImageDestinationFinalize( nint destination );

	/// <summary>Creates an image source over data.</summary>
	[DllImport( ImageIo, EntryPoint = "CGImageSourceCreateWithData" )]
	private static extern nint ImageSourceCreateWithData( nint data, nint options );

	/// <summary>Decodes one image of a source.</summary>
	[DllImport( ImageIo, EntryPoint = "CGImageSourceCreateImageAtIndex" )]
	private static extern nint ImageSourceCreateImageAtIndex( nint source, nint index, nint options );

	/// <summary>Creates an array.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFArrayCreate" )]
	private static extern nint ArrayCreate( nint allocator, nint* values, nint count, nint callbacks );

	/// <summary>Counts an array.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFArrayGetCount" )]
	internal static extern nint ArrayGetCount( nint array );

	/// <summary>Reads an array's item.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFArrayGetValueAtIndex" )]
	internal static extern nint ArrayGetValueAtIndex( nint array, nint index );

	/// <summary>Reads a dictionary's value.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDictionaryGetValue" )]
	private static extern nint DictionaryGetValue( nint dictionary, nint key );

	/// <summary>Creates a dictionary.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDictionaryCreate" )]
	internal static extern nint DictionaryCreate( nint allocator, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks );

	/// <summary>Reads a number.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFNumberGetValue" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool NumberGetValue( nint number, int type, void* value );

	/// <summary>Creates a number.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFNumberCreate" )]
	private static extern nint NumberCreate( nint allocator, int type, void* value );

	/// <summary>Reads a boolean.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFBooleanGetValue" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool BooleanGetValue( nint boolean );

	/// <summary>Counts a string's UTF-16 units.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFStringGetLength" )]
	private static extern nint StringGetLength( nint text );

	/// <summary>Copies a string's UTF-16 units.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFStringGetCharacters" )]
	private static extern void StringGetCharacters( nint text, Range range, char* buffer );

	/// <summary>Creates a string from UTF-16 units.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFStringCreateWithCharacters" )]
	private static extern nint StringCreateWithCharacters( nint allocator, char* characters, nint length );

	/// <summary>Creates growable data.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDataCreateMutable" )]
	private static extern nint DataCreateMutable( nint allocator, nint capacity );

	/// <summary>Creates data from bytes.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDataCreate" )]
	private static extern nint DataCreate( nint allocator, byte* bytes, nint length );

	/// <summary>Counts data's bytes.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDataGetLength" )]
	private static extern nint DataGetLength( nint data );

	/// <summary>Points at data's bytes.</summary>
	[DllImport( CoreFoundation, EntryPoint = "CFDataGetBytePtr" )]
	private static extern byte* DataGetBytePtr( nint data );

	/// <summary>Releases a Core Foundation object.</summary>
	[DllImport( CoreFoundation )]
	private static extern void CFRelease( nint value );
}

/// <summary>Captures one macOS window, or a display, with Core Graphics, as BGRA frames scaled to the width asked for.</summary>
/// <remarks>Uses one thread at a time. Two output buffers alternate, so the previous frame stays readable. A minimized window is restored when the
/// capture opens, as on Windows; a window that does not show on the current Space soon after fails the capture, since macOS captures only windows
/// shown there.</remarks>
[SupportedOSPlatform( "macos" )]
internal sealed class MacWindowCapture : IWindowCapturer
{
	/// <summary>Defines how long a window may take to show on the current Space after the capture opens, such as a minimized one being restored.</summary>
	private const long ShowMilliseconds = 2_000;

	/// <summary>Stores the window number, or 0 for a display.</summary>
	private readonly uint _window;

	/// <summary>Stores the display, for a screen.</summary>
	private readonly uint _display;

	/// <summary>Stores when a window that has not shown yet fails the capture, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
	private readonly long _showDeadline = Environment.TickCount64 + ShowMilliseconds;

	/// <summary>Stores whether the window has shown on the current Space since the capture opened.</summary>
	private bool _hasShown;

	/// <summary>Stores the two output buffers captures alternate between.</summary>
	private readonly byte[]?[] _buffers = new byte[2][];

	/// <summary>Stores which output buffer the next capture fills.</summary>
	private int _next;

	/// <summary>Opens a capture of a window, restoring it when it is minimized, or of a screen by its negative id (<see cref="ScreenCatalog"/>).</summary>
	/// <exception cref="NotSupportedException">Loom lacks the Screen Recording permission.</exception>
	/// <exception cref="InvalidOperationException">The window or screen is gone.</exception>
	public MacWindowCapture( long source )
	{
		MacDesktop.EnsureCapture();
		if ( ScreenCatalog.IsScreen( source ) )
		{
			var screens = MacDesktop.ListScreens();
			var index = (int)(-source - 1);
			_display = index < screens.Count ? screens[index].Display : throw new InvalidOperationException( "The screen was disconnected." );
			return;
		}

		var window = MacDesktop.FindWindow( source ) ?? throw new InvalidOperationException( "The window was closed." );
		_window = window.Id;
		// A minimized window has nothing to capture until it is restored.
		if ( !window.IsOnscreen )
			_ = MacWindows.Restore( window );
	}

	/// <summary>Gets the window's or screen's size in physical pixels, or (0, 0) when it is gone or not on screen.</summary>
	public (int Width, int Height) SourceSize
	{
		get
		{
			if ( _window == 0 )
				return MacDesktop.ReadPixelSize( _display ) ?? (0, 0);
			return MacDesktop.FindWindow( _window ) is { IsOnscreen: true } window ? MacDesktop.ToPixels( window.Bounds ) : (0, 0);
		}
	}

	/// <summary>Captures the window or screen, scaled down to <paramref name="maxWidth"/>, or null while a window that has shown is minimized or on
	/// another Space.</summary>
	/// <exception cref="InvalidOperationException">The window closed, or did not show on the current Space after the capture opened.</exception>
	public BgraFrame? Capture( int maxWidth )
	{
		if ( _window != 0 )
		{
			if ( MacDesktop.FindWindow( _window ) is not { } window )
				throw new InvalidOperationException( "The window was closed." );
			if ( !window.IsOnscreen )
			{
				// Once shown, the window comes back when the user restores it or returns to its Space; never shown, it is not coming.
				if ( _hasShown || Environment.TickCount64 < _showDeadline )
					return null;
				throw new InvalidOperationException( MacWindows.DescribeUnseen( window ) );
			}
			_hasShown = true;
		}

		var image = _window != 0 ? MacDesktop.CaptureWindowImage( _window ) : MacDesktop.CaptureDisplayImage( _display );
		if ( image == 0 )
			return null;
		try
		{
			var (width, height) = MacDesktop.ReadImageSize( image );
			if ( width <= 1 || height <= 1 )
				return null;

			var (frameWidth, frameHeight) = WindowCapture.ComputeScaledSize( width, height, maxWidth );
			var length = frameWidth * frameHeight * 4;
			var pixels = _buffers[_next] is { } buffer && buffer.Length == length ? buffer : new byte[length];
			_buffers[_next] = pixels;
			_next = 1 - _next;
			MacDesktop.DrawImage( image, pixels, frameWidth, frameHeight );
			return new( frameWidth, frameHeight, pixels );
		}
		finally
		{
			MacDesktop.ReleaseImage( image );
		}
	}

	/// <summary>Holds nothing to release between captures.</summary>
	public void Dispose()
	{
	}
}
