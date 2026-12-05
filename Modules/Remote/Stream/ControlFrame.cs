using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Draws a frame around the window an agent uses: the same light as the prompt's while the agent works (<see cref="ControlLight"/>), a
/// bright head that travels clockwise around the window's rounded edge with a fading tail, over a faint steady line and a soft halo outside the edge.</summary>
/// <remarks>
/// The frame is four layered strips around the window, top-most, never activated, let clicks through and left out of captures, so the agent's own
/// captures never show it. It lives on the control bar's thread, which calls <see cref="Update"/> on every frame while the bar shows.
/// </remarks>
[SupportedOSPlatform( "windows" )]
internal sealed unsafe partial class ControlFrame : IDisposable
{
	/// <summary>Defines a window's corner radius at 96 DPI.</summary>
	private const double Radius = 8;

	/// <summary>Holds the four strips: top, bottom, left and right.</summary>
	private readonly Strip[] _strips = new Strip[4];

	/// <summary>Stores the light's color as blue, green and red from 0 to 1.</summary>
	private readonly (float B, float G, float R) _color;

	/// <summary>Stores the window's bounds and scale the strips' geometry was computed for.</summary>
	private (Rect Bounds, double Scale) _shape;

	/// <summary>Stores whether the strips show.</summary>
	private bool _isShown;

	/// <summary>Creates the four strips, hidden, on the calling thread.</summary>
	/// <param name="className">A registered window class whose procedure gives default handling.</param>
	/// <param name="instance">The module that registered it.</param>
	/// <param name="color">The light's color as 0x00BBGGRR.</param>
	internal ControlFrame( char* className, nint instance, uint color )
	{
		_color = ControlLight.ReadColor( color );
		for ( var index = 0; index < _strips.Length; index++ )
		{
			// Layered, click-through, top-most, not in the taskbar and never activated.
			var window = CreateWindowExW( 0x00080000 | 0x00000020 | 0x00000008 | 0x00000080 | 0x08000000, className, className, 0x80000000, 0, 0, 1, 1, 0, 0, instance, 0 );
			if ( window != 0 )
				SetWindowDisplayAffinity( window, 0x11 /* WDA_EXCLUDEFROMCAPTURE */ );
			_strips[index] = new Strip( window );
		}
	}

	/// <summary>Moves the frame to the window and draws the light where it is now, or hides the frame while the window is closed or minimized.</summary>
	/// <param name="target">The window the agent uses.</param>
	/// <param name="scale">The scale of the window's screen, 1 at 96 DPI.</param>
	/// <param name="seconds">The seconds since the frame first showed, which place the light.</param>
	internal void Update( nint target, double scale, double seconds )
	{
		if ( target == 0 || IsWindowVisible( target ) == 0 || IsIconic( target ) != 0 || !TryReadBounds( target, out var bounds ) )
		{
			Hide();
			return;
		}

		if ( _shape.Bounds.Left != bounds.Left || _shape.Bounds.Top != bounds.Top || _shape.Bounds.Right != bounds.Right || _shape.Bounds.Bottom != bounds.Bottom || _shape.Scale != scale )
		{
			_shape = (bounds, scale);
			Layout( bounds, scale );
		}

		var head = ControlLight.FindHead( seconds );
		foreach ( var strip in _strips )
			strip.Draw( head, _color );
		_isShown = true;
	}

	/// <summary>Hides the frame.</summary>
	internal void Hide()
	{
		if ( !_isShown )
			return;

		_isShown = false;
		foreach ( var strip in _strips )
			ShowWindow( strip.Window, 0 /* SW_HIDE */ );
	}

	/// <summary>Destroys the strips' windows and drawing surfaces; on the bar's thread.</summary>
	public void Dispose()
	{
		foreach ( var strip in _strips )
			strip.Dispose();
	}

	/// <summary>Places the four strips around the window's bounds and computes, for each of their pixels, how lit the edge leaves it and where it
	/// lies along the edge.</summary>
	private void Layout( Rect bounds, double scale )
	{
		var geometry = new ControlLight.Geometry( bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, scale, Radius );
		var places = ControlLight.Arrange( geometry );
		for ( var index = 0; index < _strips.Length; index++ )
			_strips[index].Place( places[index].Left, places[index].Top, places[index].Width, places[index].Height, geometry );
	}

	/// <summary>Reads a window's visible bounds in screen pixels, without the invisible resize borders Windows adds around it.</summary>
	private static bool TryReadBounds( nint window, out Rect bounds )
	{
		fixed ( Rect* pointer = &bounds )
		{
			if ( DwmGetWindowAttribute( window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, pointer, sizeof( Rect ) ) == 0 )
				return bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
			return GetWindowRect( window, pointer ) != 0 && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
		}
	}

	/// <summary>Holds one strip: its window, its drawing surface and the geometry of its pixels.</summary>
	private sealed class Strip( nint window ) : IDisposable
	{
		/// <summary>Gets the strip's window.</summary>
		internal nint Window { get; } = window;

		/// <summary>Holds the strip's place and the geometry of its pixels.</summary>
		private readonly ControlLight.Strip _light = new();

		/// <summary>Stores the memory device context the surface is selected into, its bitmap, and its pixels.</summary>
		private nint _dc, _bitmap;

		/// <summary>Stores the surface's pixels, premultiplied BGRA, top-down.</summary>
		private uint* _pixels;

		/// <summary>Places the strip and computes its pixels' geometry, making a new surface when its size changed.</summary>
		internal void Place( int left, int top, int width, int height, ControlLight.Geometry geometry )
		{
			if ( width != _light.Width || height != _light.Height )
			{
				ReleaseSurface();
				if ( width > 0 && height > 0 )
				{
					var info = new BitmapInfo { Size = (uint)sizeof( BitmapInfo ), Width = width, Height = -height, Planes = 1, BitCount = 32 };
					_dc = CreateCompatibleDC( 0 );
					void* bits;
					_bitmap = CreateDIBSection( _dc, &info, 0, &bits, 0, 0 );
					_pixels = (uint*)bits;
					SelectObject( _dc, _bitmap );
				}
			}
			_light.Place( left, top, width, height, geometry );
		}

		/// <summary>Draws the light with its head at a share of the way round, and shows the strip over every window.</summary>
		internal void Draw( double head, (float B, float G, float R) color )
		{
			if ( _pixels is null || Window == 0 )
				return;

			_light.Paint( _pixels, head, color );

			var position = new Point { X = _light.Left, Y = _light.Top };
			var size = new Size { Width = _light.Width, Height = _light.Height };
			var origin = new Point();
			var blend = new Blend { Operation = 0 /* AC_SRC_OVER */, Alpha = 255, Format = 1 /* AC_SRC_ALPHA */ };
			UpdateLayeredWindow( Window, 0, &position, &size, _dc, &origin, 0, &blend, 2 /* ULW_ALPHA */ );
			SetWindowPos( Window, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040 /* NOSIZE | NOMOVE | NOACTIVATE | SHOWWINDOW */ );
		}

		/// <summary>Frees the drawing surface.</summary>
		private void ReleaseSurface()
		{
			if ( _dc != 0 )
				DeleteDC( _dc );
			if ( _bitmap != 0 )
				DeleteObject( _bitmap );
			(_dc, _bitmap) = (0, 0);
			_pixels = null;
		}

		/// <summary>Destroys the window and frees the surface.</summary>
		public void Dispose()
		{
			ReleaseSurface();
			if ( Window != 0 )
				DestroyWindow( Window );
		}
	}

	/// <summary>Mirrors <c>RECT</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct Rect
	{
		/// <summary>The left edge.</summary>
		public int Left;

		/// <summary>The top edge.</summary>
		public int Top;

		/// <summary>The right edge.</summary>
		public int Right;

		/// <summary>The bottom edge.</summary>
		public int Bottom;
	}

	/// <summary>Mirrors <c>POINT</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct Point
	{
		/// <summary>The horizontal coordinate.</summary>
		public int X;

		/// <summary>The vertical coordinate.</summary>
		public int Y;
	}

	/// <summary>Mirrors <c>SIZE</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct Size
	{
		/// <summary>The width.</summary>
		public int Width;

		/// <summary>The height.</summary>
		public int Height;
	}

	/// <summary>Mirrors <c>BLENDFUNCTION</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct Blend
	{
		/// <summary>The blend operation.</summary>
		public byte Operation;

		/// <summary>Reserved.</summary>
		public byte Flags;

		/// <summary>The constant alpha.</summary>
		public byte Alpha;

		/// <summary>Whether the source has per-pixel alpha.</summary>
		public byte Format;
	}

	/// <summary>Mirrors <c>BITMAPINFOHEADER</c>, all <c>BITMAPINFO</c> needs for 32-bit pixels.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private struct BitmapInfo
	{
		/// <summary>The header's size.</summary>
		public uint Size;

		/// <summary>The width.</summary>
		public int Width;

		/// <summary>The height, negative for top-down.</summary>
		public int Height;

		/// <summary>The planes, 1.</summary>
		public ushort Planes;

		/// <summary>The bits per pixel.</summary>
		public ushort BitCount;

		/// <summary>The compression, none.</summary>
		public uint Compression;

		/// <summary>The image size, 0 for uncompressed.</summary>
		public uint SizeImage;

		/// <summary>The horizontal resolution.</summary>
		public int XPixelsPerMeter;

		/// <summary>The vertical resolution.</summary>
		public int YPixelsPerMeter;

		/// <summary>The colors used.</summary>
		public uint ColorsUsed;

		/// <summary>The important colors.</summary>
		public uint ColorsImportant;
	}

	/// <summary>Creates a window.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial nint CreateWindowExW( uint extendedStyle, char* className, char* title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter );

	/// <summary>Destroys a window.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int DestroyWindow( nint window );

	/// <summary>Keeps a window out of screen captures.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int SetWindowDisplayAffinity( nint window, uint affinity );

	/// <summary>Shows or hides a window.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int ShowWindow( nint window, int command );

	/// <summary>Moves, sizes and orders a window.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int SetWindowPos( nint window, nint after, int x, int y, int width, int height, uint flags );

	/// <summary>Reports whether a window is visible.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int IsWindowVisible( nint window );

	/// <summary>Reports whether a window is minimized.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int IsIconic( nint window );

	/// <summary>Reads a window's rectangle.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int GetWindowRect( nint window, Rect* rect );

	/// <summary>Reads a window attribute from the compositor.</summary>
	[LibraryImport( "dwmapi.dll" )]
	private static partial int DwmGetWindowAttribute( nint window, uint attribute, void* value, int size );

	/// <summary>Updates a layered window's picture and place.</summary>
	[LibraryImport( "user32.dll" )]
	private static partial int UpdateLayeredWindow( nint window, nint screenDc, Point* position, Size* size, nint sourceDc, Point* sourcePosition, uint key, Blend* blend, uint flags );

	/// <summary>Makes a memory device context.</summary>
	[LibraryImport( "gdi32.dll" )]
	private static partial nint CreateCompatibleDC( nint dc );

	/// <summary>Deletes a memory device context.</summary>
	[LibraryImport( "gdi32.dll" )]
	private static partial int DeleteDC( nint dc );

	/// <summary>Makes a bitmap whose pixels this process writes.</summary>
	[LibraryImport( "gdi32.dll" )]
	private static partial nint CreateDIBSection( nint dc, BitmapInfo* info, uint usage, void** bits, nint section, uint offset );

	/// <summary>Selects an object into a device context.</summary>
	[LibraryImport( "gdi32.dll" )]
	private static partial nint SelectObject( nint dc, nint item );

	/// <summary>Deletes a GDI object.</summary>
	[LibraryImport( "gdi32.dll" )]
	private static partial int DeleteObject( nint item );
}
