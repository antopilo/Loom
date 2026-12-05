namespace Lokn.Modules.Remote;

/// <summary>Computes the light the control bar draws on every system: the frame around the agent's window, the same light as the prompt's while the
/// agent works (<c>glow.slang</c>), and the mark around the pointer, as premultiplied BGRA pixels (<c>0xAARRGGBB</c> in memory order B, G, R, A).</summary>
/// <remarks>
/// The frame is a bright head that travels clockwise around the window's rounded edge with a fading tail, over a faint steady line and a soft halo
/// outside the edge, drawn in four strips around the window (<see cref="Arrange"/>). What depends only on the window's size (how far each pixel is
/// from the edge, and where it lies along it) is computed once per size (<see cref="Strip.Place"/>); each frame only moves the light, through a table of
/// the tail's falloff. Lengths are in units of the platform's logical pixel (96 DPI on Windows, a point on macOS) times the screen's scale.
/// </remarks>
internal static class ControlLight
{
	/// <summary>Defines, in logical pixels, how far the halo reaches out from the edge, and the line's half width.</summary>
	private const double Reach = 7, Line = 1.4;

	/// <summary>Defines the seconds per lap, as the prompt's light.</summary>
	private const double LapSeconds = 3.2;

	/// <summary>Defines the tail's length as a share of a lap, as the prompt's light.</summary>
	private const double Tail = 0.12;

	/// <summary>Defines the glow the whole edge keeps behind the light, so the frame shows the window in use even where the light is not.</summary>
	private const float Steady = 0.55f;

	/// <summary>Defines how many steps the tail's falloff table has.</summary>
	private const int TailSteps = 1024;

	/// <summary>Defines, in logical pixels, the pointer mark's size, its ring's radius and its glow's reach.</summary>
	internal const double PointerSize = 120, Ring = 12, Glow = 22;

	/// <summary>Defines how long a click's ripple spreads, and how far in logical pixels.</summary>
	internal const double RippleMilliseconds = 550, RippleGrowth = 34;

	/// <summary>Holds the tail's falloff by distance behind the head, as a share of a lap.</summary>
	private static readonly float[] TailTable = BuildTailTable();

	/// <summary>Splits a Windows COLORREF (<c>0x00BBGGRR</c>) into blue, green and red from 0 to 1.</summary>
	internal static (float B, float G, float R) ReadColor( uint color ) => (((color >> 16) & 0xFF) / 255f, ((color >> 8) & 0xFF) / 255f, (color & 0xFF) / 255f);

	/// <summary>Gets where the frame's head is, as a share of the way round, some seconds after the frame first showed.</summary>
	internal static double FindHead( double seconds ) => seconds / LapSeconds % 1.0;

	/// <summary>Places the four strips around a window, in screen pixels: top, bottom, left and right, reaching out by the halo and in a little.</summary>
	internal static (int Left, int Top, int Width, int Height)[] Arrange( Geometry geometry )
	{
		int outside = (int)Math.Ceiling( Reach * 5 * geometry.Scale ), inside = (int)Math.Ceiling( Reach * 1.5 * geometry.Scale );
		int width = geometry.Right - geometry.Left, height = geometry.Bottom - geometry.Top;
		return
		[
			(geometry.Left - outside, geometry.Top - outside, width + 2 * outside, outside + inside),
			(geometry.Left - outside, geometry.Bottom - inside, width + 2 * outside, outside + inside),
			(geometry.Left - outside, geometry.Top + inside, outside + inside, Math.Max( 0, height - 2 * inside )),
			(geometry.Right - inside, geometry.Top + inside, outside + inside, Math.Max( 0, height - 2 * inside )),
		];
	}

	/// <summary>Draws the pointer mark: a soft glow with a ring around its centre, and a click's ripple spreading from the ring.</summary>
	/// <param name="pixels">The square surface, <paramref name="side"/> × <paramref name="side"/> pixels, top-down.</param>
	/// <param name="side">The surface's side in pixels.</param>
	/// <param name="scale">The screen's scale, 1 per logical pixel.</param>
	/// <param name="ripple">How far the last click's ripple went, from 0 to 1, or above 1 when none runs.</param>
	/// <param name="color">The light's color.</param>
	internal static unsafe void PaintPointer( uint* pixels, int side, double scale, double ripple, (float B, float G, float R) color )
	{
		double center = side / 2.0, ring = Ring * scale, glow = Glow * scale, line = 1.6 * scale;
		var eased = 1 - Math.Pow( 1 - Math.Min( ripple, 1 ), 3 );
		var rippleRadius = ring + RippleGrowth * scale * eased;
		var rippleAlpha = ripple <= 1 ? (1 - ripple) * 0.9 : 0;
		for ( var y = 0; y < side; y++ )
		{
			for ( var x = 0; x < side; x++ )
			{
				var distance = Math.Sqrt( Math.Pow( x + 0.5 - center, 2 ) + Math.Pow( y + 0.5 - center, 2 ) );
				var spread = distance / glow;
				var alpha = Math.Exp( -spread * spread ) * 0.32;
				alpha = Math.Max( alpha, Math.Max( 0, 1 - Math.Abs( distance - ring ) / line ) * 0.95 );
				if ( rippleAlpha > 0 )
					alpha = Math.Max( alpha, Math.Max( 0, 1 - Math.Abs( distance - rippleRadius ) / (line * 1.3) ) * rippleAlpha );
				var a = (uint)(Math.Min( 1, alpha ) * 255);
				pixels[y * side + x] = (a << 24) | ((uint)(color.R * a) << 16) | ((uint)(color.G * a) << 8) | (uint)(color.B * a);
			}
		}
	}

	/// <summary>Builds the tail's falloff: full at the head, fading behind it, with a short soft front ahead of it, as the prompt's light.</summary>
	private static float[] BuildTailTable()
	{
		var table = new float[TailSteps];
		for ( var step = 0; step < TailSteps; step++ )
		{
			var behind = (double)step / TailSteps;
			// A window is far bigger than the prompt, so the soft front ahead of the head is a little longer than the prompt's, or it reads as a hard cut.
			table[step] = (float)Math.Max( Math.Exp( -behind / Tail ), Math.Exp( -(1 - behind) / 0.02 ) );
		}
		return table;
	}

	/// <summary>Computes how a point relates to the window's rounded edge, as the prompt's shader does.</summary>
	/// <param name="Left">The window's left edge in screen pixels.</param>
	/// <param name="Top">The window's top edge in screen pixels.</param>
	/// <param name="Right">The window's right edge in screen pixels.</param>
	/// <param name="Bottom">The window's bottom edge in screen pixels.</param>
	/// <param name="Scale">The screen's scale, 1 per logical pixel.</param>
	/// <param name="Radius">The window's corner radius in logical pixels.</param>
	internal readonly record struct Geometry( int Left, int Top, int Right, int Bottom, double Scale, double Radius )
	{
		/// <summary>Computes, for a screen pixel, how lit the edge leaves it, how much of the head's bloom reaches it, and where it lies along the edge
		/// as a share of the way round, clockwise from the top left corner.</summary>
		internal (float Edge, float Bloom, float Along) Measure( int x, int y )
		{
			double halfWidth = (Right - Left) / 2.0, halfHeight = (Bottom - Top) / 2.0;
			double px = x + 0.5 - (Left + halfWidth), py = y + 0.5 - (Top + halfHeight);
			var radius = Math.Min( Radius * Scale, Math.Min( halfWidth, halfHeight ) );
			double qx = Math.Abs( px ) - halfWidth + radius, qy = Math.Abs( py ) - halfHeight + radius;
			var distance = Math.Sqrt( Math.Pow( Math.Max( qx, 0 ), 2 ) + Math.Pow( Math.Max( qy, 0 ), 2 ) ) + Math.Min( Math.Max( qx, qy ), 0 ) - radius;

			// A crisp line on the edge, a halo fading outward and a short one inward, so a maximized window still shows its frame.
			var reach = Reach * Scale;
			var line = Math.Max( 0, 1 - Math.Abs( distance ) / (Line * Scale) );
			var halo = distance > 0 ? Math.Exp( -distance / reach ) * 0.45 : Math.Exp( distance / (reach * 0.5) ) * 0.25;
			// The head's bloom falls off as a bell, so it is gone well before the strips end, outward and inward, and leaves no hard edge.
			var spread = distance / (reach * (distance > 0 ? 1.4 : 0.5));
			var bloom = Math.Exp( -spread * spread ) * 0.9;

			double w = halfWidth * 2, h = halfHeight * 2, along;
			if ( halfHeight - Math.Abs( py ) < halfWidth - Math.Abs( px ) )
				along = py < 0 ? px + halfWidth : w + h + (halfWidth - px);
			else
				along = px > 0 ? w + (py + halfHeight) : 2 * w + h + (halfHeight - py);
			// Pixels beyond a corner, outside the window, fall just before or after the way round; wrap them onto it.
			var share = along / (2 * (w + h));
			share -= Math.Floor( share );
			return ((float)Math.Max( line, halo ), (float)bloom, (float)share);
		}
	}

	/// <summary>Holds one strip's place and the geometry of its pixels, and paints the light into its surface.</summary>
	internal sealed class Strip
	{
		/// <summary>Stores how lit the edge leaves each pixel.</summary>
		private float[] _edge = [];

		/// <summary>Stores how much of the head's bloom reaches each pixel.</summary>
		private float[] _bloom = [];

		/// <summary>Stores where each pixel lies along the edge, as a share of the way round.</summary>
		private float[] _along = [];

		/// <summary>Gets the strip's left edge in screen pixels.</summary>
		internal int Left { get; private set; }

		/// <summary>Gets the strip's top edge in screen pixels.</summary>
		internal int Top { get; private set; }

		/// <summary>Gets the strip's width in pixels.</summary>
		internal int Width { get; private set; }

		/// <summary>Gets the strip's height in pixels.</summary>
		internal int Height { get; private set; }

		/// <summary>Places the strip and computes its pixels' geometry.</summary>
		internal void Place( int left, int top, int width, int height, Geometry geometry )
		{
			(Left, Top, Width, Height) = (left, top, width, height);
			var count = Math.Max( 0, width * height );
			_edge = new float[count];
			_bloom = new float[count];
			_along = new float[count];
			for ( var y = 0; y < height; y++ )
			{
				for ( var x = 0; x < width; x++ )
				{
					var (edge, bloom, along) = geometry.Measure( left + x, top + y );
					var index = y * width + x;
					(_edge[index], _bloom[index], _along[index]) = (edge, bloom, along);
				}
			}
		}

		/// <summary>Paints the light with its head at a share of the way round into the strip's surface, <see cref="Width"/> × <see cref="Height"/>
		/// pixels, top-down.</summary>
		internal unsafe void Paint( uint* pixels, double head, (float B, float G, float R) color )
		{
			var count = Width * Height;
			for ( var index = 0; index < count; index++ )
			{
				var behind = head - _along[index];
				if ( behind < 0 )
					behind += 1;
				var tail = TailTable[Math.Clamp( (int)(behind * TailSteps), 0, TailSteps - 1 )];
				var alpha = Math.Min( 1f, Math.Max( _edge[index] * (Steady + (1 - Steady) * tail), _bloom[index] * tail ) );
				var a = (uint)(alpha * 255);
				pixels[index] = (a << 24) | ((uint)(color.R * a) << 16) | ((uint)(color.G * a) << 8) | (uint)(color.B * a);
			}
		}
	}
}
