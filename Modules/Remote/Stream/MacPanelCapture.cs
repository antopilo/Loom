using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Goo;
using Lokn.Core;

namespace Lokn.Modules.Remote;

/// <summary>Captures one region of Loom's own macOS window from the window server, so native child surfaces such as WebKit browser pages appear in it.</summary>
/// <remarks>
/// The window server composites the whole window, Goo's Metal layer and the WebKit views alike, so its image holds everything the user sees, without
/// other apps' windows that overlap it. macOS lets an app capture its own windows without the Screen Recording permission, so this never prompts.
/// The image has the window's backing scale: two pixels per point on a Retina display.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal static partial class MacPanelCapture
{
	/// <summary>Defines Core Graphics.</summary>
	private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

	/// <summary>Defines <c>kCGWindowListOptionIncludingWindow</c>, which captures only the window named.</summary>
	private const uint IncludingWindow = 8;

	/// <summary>Defines <c>kCGWindowImageBoundsIgnoreFraming | kCGWindowImageBestResolution</c>: no shadow, at the backing scale.</summary>
	private const uint ImageOptions = 1 | 8;

	/// <summary>Defines the JPEG quality, the one the Windows capture uses.</summary>
	private const double Quality = 0.9;

	/// <summary>Stores <c>objc_msgSend</c>, cast to each call's shape; on Apple silicon it returns structures itself.</summary>
	private static readonly nint MsgSend = NativeLibrary.GetExport( NativeLibrary.Load( "/usr/lib/libobjc.A.dylib" ), "objc_msgSend" );

	/// <summary>Captures a region of Loom's window and encodes it as JPEG, like the Windows capture.</summary>
	/// <param name="window">Loom's window; call on the UI thread, which reads its native window.</param>
	/// <param name="region">The region as fractions of the window's client area.</param>
	/// <param name="cancellation">Cancels the capture.</param>
	/// <returns>The encoded region.</returns>
	/// <exception cref="InvalidOperationException">The window is not on screen, or macOS gave no image of it.</exception>
	internal static async Task<PanelCaptureImage> CaptureAsync( Window window, PanelCaptureRegion region, CancellationToken cancellation )
	{
		var handle = window.NativeHandle;
		if ( handle.Kind != NativeWindowKind.Cocoa || handle.Handle == 0 )
			throw new InvalidOperationException( "macOS did not provide Loom's native window for capture." );

		var surface = Locate( handle.Handle );
		var frame = await Task.Run( () => Capture( surface, region ), cancellation );
		var image = await JpegEncoder.EncodeAsync( frame, Quality, cancellation );
		return new( ".jpg", frame.Width, frame.Height, image );
	}

	/// <summary>Reads, on the UI thread, which window-server window an NSWindow is and where its content view sits in it.</summary>
	/// <param name="window">The NSWindow.</param>
	/// <exception cref="InvalidOperationException">The window is minimized or hidden.</exception>
	private static unsafe Surface Locate( nint window )
	{
		var send = (delegate* unmanaged<nint, nint, nint>)MsgSend;
		var sendBool = (delegate* unmanaged<nint, nint, byte>)MsgSend;
		var sendRect = (delegate* unmanaged<nint, nint, MacRect>)MsgSend;
		var convertRect = (delegate* unmanaged<nint, nint, MacRect, nint, MacRect>)MsgSend;
		if ( sendBool( window, Sel( "isMiniaturized" ) ) != 0 || sendBool( window, Sel( "isVisible" ) ) == 0 )
			throw new InvalidOperationException( "Loom's window is minimized or hidden; show it before capturing a panel." );

		var number = send( window, Sel( "windowNumber" ) );
		var frame = sendRect( window, Sel( "frame" ) );
		var view = send( window, Sel( "contentView" ) );
		// The content view's rectangle in window coordinates, whose origin is the window's bottom left.
		var content = convertRect( view, Sel( "convertRect:toView:" ), sendRect( view, Sel( "bounds" ) ), 0 );
		return new( (uint)number, frame.Width, frame.Height, new()
		{
			X = content.X,
			Y = frame.Height - content.Y - content.Height,
			Width = content.Width,
			Height = content.Height,
		} );
	}

	/// <summary>Captures the window and crops it to the region of its content.</summary>
	/// <param name="surface">The window and its content view's place.</param>
	/// <param name="region">The region as fractions of the content.</param>
	/// <exception cref="InvalidOperationException">macOS gave no image of the window.</exception>
	private static BgraFrame Capture( Surface surface, PanelCaptureRegion region )
	{
		var image = WindowListCreateImage( new() { X = double.PositiveInfinity, Y = double.PositiveInfinity }, IncludingWindow, surface.Window, ImageOptions );
		if ( image == 0 )
			throw new InvalidOperationException( "Loom's window has nothing to capture now." );
		try
		{
			var (imageWidth, imageHeight) = MacDesktop.ReadImageSize( image );
			if ( imageWidth <= 1 || imageHeight <= 1 || surface.Width <= 0 || surface.Height <= 0 )
				throw new InvalidOperationException( "Loom's window has nothing to capture now." );

			// Pixels per point, from the image itself, so the crop follows whatever scale macOS captured at.
			var scaleX = imageWidth / surface.Width;
			var scaleY = imageHeight / surface.Height;
			var left = Math.Clamp( (int)Math.Round( surface.Content.X * scaleX ), 0, imageWidth - 1 );
			var top = Math.Clamp( (int)Math.Round( surface.Content.Y * scaleY ), 0, imageHeight - 1 );
			var contentWidth = Math.Clamp( (int)Math.Round( surface.Content.Width * scaleX ), 1, imageWidth - left );
			var contentHeight = Math.Clamp( (int)Math.Round( surface.Content.Height * scaleY ), 1, imageHeight - top );
			var (x, y, width, height) = region.ToPixels( contentWidth, contentHeight );

			var crop = ImageCreateWithImageInRect( image, new() { X = left + x, Y = top + y, Width = width, Height = height } );
			if ( crop == 0 )
				throw new InvalidOperationException( "macOS could not crop Loom's window to the panel." );
			try
			{
				var pixels = new byte[checked(width * height * 4)];
				MacDesktop.DrawImage( crop, pixels, width, height );
				return new( width, height, pixels );
			}
			finally
			{
				MacDesktop.ReleaseImage( crop );
			}
		}
		finally
		{
			MacDesktop.ReleaseImage( image );
		}
	}

	/// <summary>Returns a registered selector.</summary>
	private static nint Sel( string name ) => sel_registerName( name );

	/// <summary>Describes Loom's window for one capture.</summary>
	/// <param name="Window">The window number.</param>
	/// <param name="Width">The window's frame width in points.</param>
	/// <param name="Height">The window's frame height in points.</param>
	/// <param name="Content">The content view's rectangle in points, from the window's top left.</param>
	private readonly record struct Surface( uint Window, double Width, double Height, MacRect Content );

	/// <summary>Registers a selector.</summary>
	[LibraryImport( "/usr/lib/libobjc.A.dylib", StringMarshalling = StringMarshalling.Utf8 )]
	private static partial nint sel_registerName( string name );

	/// <summary>Captures windows as an image.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGWindowListCreateImage" )]
	private static extern nint WindowListCreateImage( MacRect bounds, uint options, uint window, uint imageOptions );

	/// <summary>Creates an image of a rectangle of another, in its pixels from the top left.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGImageCreateWithImageInRect" )]
	private static extern nint ImageCreateWithImageInRect( nint image, MacRect rect );
}
