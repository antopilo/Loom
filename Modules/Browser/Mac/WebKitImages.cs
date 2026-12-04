using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Browser;

/// <summary>Turns what WebKit captures into PNG: a snapshot's image as it is, and a part of a page's PDF drawn on white at a scale, through Core Graphics and Image I/O.</summary>
[SupportedOSPlatform( "macos" )]
internal static partial class WebKitImages
{
	/// <summary>Defines Core Graphics.</summary>
	private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

	/// <summary>Defines Image I/O.</summary>
	private const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";

	/// <summary>Defines Core Foundation.</summary>
	private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

	/// <summary>Defines the largest image side drawn, in pixels, so a huge page stays an image Core Graphics can hold.</summary>
	private const double MaxSide = 32_000;

	/// <summary>Encodes an NSImage as PNG at its largest representation, the screen's pixels.</summary>
	internal static byte[] EncodePng( nint image )
	{
		var bitmap = ObjC.Send( ObjC.Class( "NSBitmapImageRep" ), "imageRepWithData:", ObjC.Send( image, "TIFFRepresentation" ) );
		// NSBitmapImageFileTypePNG.
		var png = ObjC.Send( bitmap, "representationUsingType:properties:", 4, ObjC.Send( ObjC.Class( "NSDictionary" ), "dictionary" ) );
		return ObjC.ReadData( png );
	}

	/// <summary>Draws a part of a page, given in CSS pixels from the page's top left, from WebKit's PDF of the whole page, as PNG at the part's scale.</summary>
	/// <exception cref="InvalidOperationException">The PDF has no page or cannot be drawn.</exception>
	internal static byte[] DrawPdf( nint data, BrowserClip clip )
	{
		var provider = CGDataProviderCreateWithCFData( data );
		var document = CGPDFDocumentCreateWithProvider( provider );
		CGDataProviderRelease( provider );
		try
		{
			var page = document == 0 ? 0 : CGPDFDocumentGetPage( document, 1 );
			if ( page == 0 )
				throw new InvalidOperationException( "The page's capture has nothing to draw." );

			var box = CGPDFPageGetBoxRect( page, 0 );
			var scale = Math.Min( clip.Scale, MaxSide / Math.Max( clip.Width, clip.Height ) );
			var width = Math.Max( 1, (int)Math.Round( clip.Width * scale ) );
			var height = Math.Max( 1, (int)Math.Round( clip.Height * scale ) );
			var space = CGColorSpaceCreateDeviceRGB();
			// Premultiplied alpha last, in big-endian byte order: RGBA.
			var context = CGBitmapContextCreate( 0, (nuint)width, (nuint)height, 8, 0, space, 1 | (4 << 12) );
			CGColorSpaceRelease( space );
			if ( context == 0 )
				throw new InvalidOperationException( "The page's capture is too large to draw." );

			try
			{
				CGContextSetRGBFillColor( context, 1, 1, 1, 1 );
				CGContextFillRect( context, new CGRect( 0, 0, width, height ) );
				// The PDF's origin is its bottom left; the clip's top edge sits clip.Y below the page's top.
				CGContextScaleCTM( context, scale, scale );
				CGContextTranslateCTM( context, -clip.X - box.Origin.X, clip.Y + clip.Height - box.Size.Height - box.Origin.Y );
				CGContextDrawPDFPage( context, page );
				var image = CGBitmapContextCreateImage( context );
				try
				{
					return Encode( image );
				}
				finally
				{
					CGImageRelease( image );
				}
			}
			finally
			{
				CGContextRelease( context );
			}
		}
		finally
		{
			CGPDFDocumentRelease( document );
		}
	}

	/// <summary>Encodes a CGImage as PNG.</summary>
	private static byte[] Encode( nint image )
	{
		var data = CFDataCreateMutable( 0, 0 );
		try
		{
			var destination = CGImageDestinationCreateWithData( data, ObjC.String( "public.png" ), 1, 0 );
			CGImageDestinationAddImage( destination, image, 0 );
			var isWritten = CGImageDestinationFinalize( destination );
			CFRelease( destination );
			if ( !isWritten )
				throw new InvalidOperationException( "The page's capture could not be encoded." );

			return ObjC.ReadData( data );
		}
		finally
		{
			CFRelease( data );
		}
	}

	/// <summary>Creates a data provider over a CFData, such as an NSData.</summary>
	[LibraryImport( Graphics )]
	private static partial nint CGDataProviderCreateWithCFData( nint data );

	/// <summary>Releases a data provider.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGDataProviderRelease( nint provider );

	/// <summary>Opens a PDF document.</summary>
	[LibraryImport( Graphics )]
	private static partial nint CGPDFDocumentCreateWithProvider( nint provider );

	/// <summary>Releases a PDF document.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGPDFDocumentRelease( nint document );

	/// <summary>Gets a PDF page by its number, from 1.</summary>
	[LibraryImport( Graphics )]
	private static partial nint CGPDFDocumentGetPage( nint document, nuint number );

	/// <summary>Gets a PDF page's box, such as its media box (0).</summary>
	[LibraryImport( Graphics )]
	private static partial CGRect CGPDFPageGetBoxRect( nint page, int box );

	/// <summary>Creates the device RGB color space.</summary>
	[LibraryImport( Graphics )]
	private static partial nint CGColorSpaceCreateDeviceRGB();

	/// <summary>Releases a color space.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGColorSpaceRelease( nint space );

	/// <summary>Creates a bitmap context.</summary>
	[LibraryImport( Graphics )]
	private static partial nint CGBitmapContextCreate( nint data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint info );

	/// <summary>Releases a context.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGContextRelease( nint context );

	/// <summary>Sets the fill color.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGContextSetRGBFillColor( nint context, double red, double green, double blue, double alpha );

	/// <summary>Fills a rectangle.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGContextFillRect( nint context, CGRect rect );

	/// <summary>Scales the context's drawing.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGContextScaleCTM( nint context, double x, double y );

	/// <summary>Moves the context's drawing.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGContextTranslateCTM( nint context, double x, double y );

	/// <summary>Draws a PDF page.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGContextDrawPDFPage( nint context, nint page );

	/// <summary>Copies a bitmap context's pixels as an image.</summary>
	[LibraryImport( Graphics )]
	private static partial nint CGBitmapContextCreateImage( nint context );

	/// <summary>Releases an image.</summary>
	[LibraryImport( Graphics )]
	private static partial void CGImageRelease( nint image );

	/// <summary>Creates an image destination writing to a CFData.</summary>
	[LibraryImport( ImageIO )]
	private static partial nint CGImageDestinationCreateWithData( nint data, nint type, nuint count, nint options );

	/// <summary>Adds an image to a destination.</summary>
	[LibraryImport( ImageIO )]
	private static partial void CGImageDestinationAddImage( nint destination, nint image, nint properties );

	/// <summary>Writes a destination's images.</summary>
	[LibraryImport( ImageIO )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static partial bool CGImageDestinationFinalize( nint destination );

	/// <summary>Creates an empty growable CFData.</summary>
	[LibraryImport( Foundation )]
	private static partial nint CFDataCreateMutable( nint allocator, nint capacity );

	/// <summary>Releases a Core Foundation object.</summary>
	[LibraryImport( Foundation )]
	private static partial void CFRelease( nint instance );
}
