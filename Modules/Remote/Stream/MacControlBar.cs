using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Shows the control bar on macOS while an agent uses this Mac's windows, as <see cref="ControlBar"/> does on Windows: a bar at the top of the
/// screen of the window the agent uses, reading "Loom is using" and the window's title with a Stop button, Loom's glowing frame around that window
/// (<see cref="ControlLight"/>) and a mark around the pointer. Esc stops too, for as long as the bar shows.</summary>
/// <remarks>
/// <para>Each part is a borderless, transparent panel (<see cref="MacOverlay.CreateWindow"/>) above every app and on every Space, which never activates
/// Loom or takes the focus and is left out of captures; the frame's four strips and the pointer mark let clicks through. The window server lists the
/// panels above the application layer, so window lists and streams leave them out.</para>
/// <para>AppKit runs on the main thread, Goo's UI thread: <see cref="Show"/>, <see cref="Hide"/> and <see cref="Pulse"/> may be called from any thread
/// and queue their work there, and the stop callback runs there. The light is drawn on a thread of the bar's own, as on Windows, every 16 ms while the
/// bar shows; the main thread only moves the panels and hands their layers the drawn images.</para>
/// <para>Esc is watched with a global event monitor for the other apps, which macOS allows a process trusted in Accessibility, as input to other apps
/// already needs, and a local one for Loom's own windows, which also takes the Stop button's clicks. Unlike the Windows hot key, the global monitor
/// cannot keep Esc from the app that has the focus.</para>
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal sealed unsafe class MacControlBar : IControlBar
{
	/// <summary>Defines the bar's size in points.</summary>
	private const double BarWidth = 400, BarHeight = 40;

	/// <summary>Defines the Stop button's width and its inset from the bar's edge, in points.</summary>
	private const double ButtonWidth = 92, ButtonInset = 6;

	/// <summary>Defines a window's corner radius in points, which the frame follows.</summary>
	private const double Radius = 12;

	/// <summary>Defines the light's period in milliseconds.</summary>
	private const int FramePeriod = 16;

	/// <summary>Defines the Mac key code of Esc, <c>kVK_Escape</c>.</summary>
	private const ushort EscapeKey = 0x35;

	/// <summary>Defines the event types <c>NSEventTypeLeftMouseUp</c> and <c>NSEventTypeKeyDown</c>.</summary>
	private const nint MouseUpType = 2, KeyDownType = 10;

	/// <summary>Defines the event masks of the types the monitors watch.</summary>
	private const ulong MouseUpMask = 1UL << 2, KeyDownMask = 1UL << 10;

	/// <summary>Defines the modifier flags that make Esc another shortcut: Shift, Control, Option and Command.</summary>
	private const ulong Modifiers = 0x1E0000;

	/// <summary>Defines <c>NSFontWeightSemibold</c>.</summary>
	private const double Semibold = 0.3;

	/// <summary>Defines the bar's colors as Windows COLORREF values (0x00BBGGRR), as <see cref="ControlBar"/>'s: panel, border, text, muted text, accent.</summary>
	private const uint Panel = 0x00202122, Border = 0x00353B3B, Text = 0x00DFE6E8, Muted = 0x00969FA0, Accent = 0x0083A5D5;

	/// <summary>Defines the panels' places in <see cref="_overlays"/> and in a <see cref="Placement"/> list: the bar, the four strips, the pointer.</summary>
	private const int BarIndex = 0, PointerIndex = 5, OverlayCount = 6;

	/// <summary>Holds the bars of this load of the module by id, which the main thread's queued work finds them by: a bar's work queued before it closed
	/// finds nothing.</summary>
	private static readonly ConcurrentDictionary<nint, MacControlBar> Bars = new();

	/// <summary>Holds the handler block of the local event monitor, made once per load of the module.</summary>
	private static readonly nint LocalHandler = MacOverlay.CreateBlock( (nint)(delegate* unmanaged<nint, nint, nint>)&HandleLocal );

	/// <summary>Holds the handler block of the global event monitor, made once per load of the module.</summary>
	private static readonly nint GlobalHandler = MacOverlay.CreateBlock( (nint)(delegate* unmanaged<nint, nint, void>)&HandleGlobal );

	/// <summary>Stores the last id given to a bar.</summary>
	private static long s_lastId;

	/// <summary>Stores the bar whose monitors watch Esc and clicks, on the main thread; null while none does.</summary>
	private static MacControlBar? s_watching;

	/// <summary>Stores the bar's id, which queued work carries.</summary>
	private readonly nint _id = (nint)Interlocked.Increment( ref s_lastId );

	/// <summary>Runs when the user stops the agent, with the Stop button or Esc; on the main thread.</summary>
	private readonly Action _stop;

	/// <summary>Guards the fields the threads share: the title, the target, whether the bar shows, the clocks and the placements to present.</summary>
	private readonly Lock _lock = new();

	/// <summary>Wakes the drawing thread while the bar shows, or to end.</summary>
	private readonly ManualResetEventSlim _wake = new();

	/// <summary>Measures the time the frame's light has been moving since the bar showed.</summary>
	private readonly Stopwatch _clock = new();

	/// <summary>Measures time since the agent's last click, or is stopped when no ripple runs.</summary>
	private readonly Stopwatch _ripple = new();

	/// <summary>Holds the drawing thread's color space and accent of the display the frame is drawn for.</summary>
	private readonly Ink _frameInk = new();

	/// <summary>Holds the drawing thread's color space and accent of the display the pointer is on.</summary>
	private readonly Ink _pointerInk = new();

	/// <summary>Holds the drawing thread's four strips of the frame: top, bottom, left and right.</summary>
	private readonly ControlLight.Strip[] _strips = [new(), new(), new(), new()];

	/// <summary>Stores the drawing thread's bitmap of each strip, or 0 for an empty one.</summary>
	private readonly nint[] _stripBitmaps = new nint[4];

	/// <summary>Stores what the main thread shows next, which the drawing thread fills and the main thread takes.</summary>
	private readonly Placement[] _pending = new Placement[OverlayCount];

	/// <summary>Stores the title of the window the agent uses.</summary>
	private string _title = "";

	/// <summary>Stores the window the agent uses, by its window number.</summary>
	private long _target;

	/// <summary>Stores whether the bar shows.</summary>
	private bool _isShown;

	/// <summary>Stores whether the bar was disposed.</summary>
	private bool _isDisposed;

	/// <summary>Stores whether <see cref="_pending"/> holds what was not shown yet, and whether the main thread was asked to show it.</summary>
	private bool _hasPending;

	/// <summary>Stores the drawing thread's window bounds in points and scale the strips' geometry was computed for.</summary>
	private (MacRect Bounds, double Scale) _shape;

	/// <summary>Stores the drawing thread's pointer bitmap, and its side in pixels.</summary>
	private nint _pointerBitmap;

	/// <summary>Stores the side of <see cref="_pointerBitmap"/> in pixels.</summary>
	private int _pointerSide;

	/// <summary>Stores whether the last pointer mark the drawing thread drew had a ripple.</summary>
	private bool _wasRippling;

	/// <summary>Stores the main thread's panels: the bar, the frame's strips and the pointer mark; null before the bar first shows.</summary>
	private MacOverlayWindow[]? _overlays;

	/// <summary>Stores the main thread's text layer of the window's title.</summary>
	private nint _titleLayer;

	/// <summary>Stores the main thread's text layers, which follow the screen's scale.</summary>
	private nint[] _textLayers = [];

	/// <summary>Stores the main thread's event monitors while the bar shows, or 0.</summary>
	private nint _localMonitor, _globalMonitor;

	/// <summary>Creates the bar, hidden, with its drawing thread; its panels are made on the main thread when it first shows.</summary>
	/// <param name="stop">Runs when the user stops the agent; on the main thread.</param>
	internal MacControlBar( Action stop )
	{
		_stop = stop;
		Bars[_id] = this;
		new Thread( Run ) { IsBackground = true, Name = "Loom control bar" }.Start();
	}

	/// <summary>Shows the bar, or updates it, for an agent that uses a window.</summary>
	/// <param name="title">The window's title.</param>
	/// <param name="window">The window's number, whose screen the bar shows on.</param>
	public void Show( string title, long window )
	{
		lock ( _lock )
		{
			if ( _isDisposed )
				return;
			_title = title.Length > 0 ? title : "a window";
			_target = window;
			if ( !_isShown )
				_clock.Restart();
			_isShown = true;
		}
		MacOverlay.RunOnMain( &PlaceQueued, _id );
		_wake.Set();
	}

	/// <summary>Hides the bar and gives Esc back to the apps.</summary>
	public void Hide()
	{
		lock ( _lock )
		{
			if ( _isDisposed )
				return;
			_isShown = false;
		}
		_wake.Reset();
		MacOverlay.RunOnMain( &ConcealQueued, _id );
	}

	/// <summary>Starts a ripple at the pointer, for a click the agent made.</summary>
	public void Pulse()
	{
		lock ( _lock )
			_ripple.Restart();
	}

	/// <summary>Closes the bar's panels, at once on the main thread, and ends its drawing thread.</summary>
	public void Dispose()
	{
		lock ( _lock )
		{
			if ( _isDisposed )
				return;
			_isDisposed = true;
			_isShown = false;
		}
		_wake.Set();
		if ( MacOverlay.IsMainThread )
			Close();
		else
			MacOverlay.RunOnMain( &CloseQueued, _id );
	}

	/// <summary>Places and shows the bar, queued on the main thread by <see cref="Show"/>.</summary>
	[UnmanagedCallersOnly]
	private static void PlaceQueued( nint id ) => RunQueued( id, static bar => bar.Place() );

	/// <summary>Hides the bar, queued on the main thread by <see cref="Hide"/>.</summary>
	[UnmanagedCallersOnly]
	private static void ConcealQueued( nint id ) => RunQueued( id, static bar => bar.Conceal() );

	/// <summary>Shows what the drawing thread drew last, queued on the main thread by it.</summary>
	[UnmanagedCallersOnly]
	private static void PresentQueued( nint id ) => RunQueued( id, static bar => bar.Present() );

	/// <summary>Closes the bar, queued on the main thread by <see cref="Dispose"/> called on another thread.</summary>
	[UnmanagedCallersOnly]
	private static void CloseQueued( nint id ) => RunQueued( id, static bar => bar.Close() );

	/// <summary>Stops the agent, queued on the main thread by the event monitors, so their handlers never remove the monitors that run them.</summary>
	[UnmanagedCallersOnly]
	private static void StopQueued( nint id ) => RunQueued( id, static bar => bar.Stop() );

	/// <summary>Runs queued work for a bar that is still open, in an autorelease pool.</summary>
	private static void RunQueued( nint id, Action<MacControlBar> work )
	{
		if ( !Bars.TryGetValue( id, out var bar ) )
			return;

		var pool = MacOverlay.StartPool();
		try
		{
			work( bar );
		}
		finally
		{
			MacOverlay.EndPool( pool );
		}
	}

	/// <summary>Handles an event of Loom's own: Esc stops and is kept from Loom, as the Windows hot key is, and a click released on the Stop button stops.</summary>
	[UnmanagedCallersOnly]
	private static nint HandleLocal( nint block, nint value )
	{
		if ( s_watching is not { _overlays: { } overlays } bar )
			return value;

		var type = MacOverlay.Send( value, "type" );
		if ( type == KeyDownType && IsEscape( value ) )
		{
			MacOverlay.RunOnMain( &StopQueued, bar._id );
			return 0;
		}
		if ( type == MouseUpType && MacOverlay.Send( value, "window" ) == overlays[BarIndex].Window && IsOnButton( MacOverlay.ReadPoint( value, "locationInWindow" ) ) )
			MacOverlay.RunOnMain( &StopQueued, bar._id );
		return value;
	}

	/// <summary>Handles a key another app received: Esc stops.</summary>
	[UnmanagedCallersOnly]
	private static void HandleGlobal( nint block, nint value )
	{
		if ( s_watching is { } bar && IsEscape( value ) )
			MacOverlay.RunOnMain( &StopQueued, bar._id );
	}

	/// <summary>Reports whether a key event is Esc pressed alone, not repeated.</summary>
	private static bool IsEscape( nint value ) => MacOverlay.ReadShort( value, "keyCode" ) == EscapeKey
		&& ((ulong)MacOverlay.Send( value, "modifierFlags" ) & Modifiers) == 0 && !MacOverlay.ReadBool( value, "isARepeat" );

	/// <summary>Reports whether a point of the bar, from its bottom left in points, is on the Stop button.</summary>
	private static bool IsOnButton( MacPoint point ) => point.X >= BarWidth - ButtonInset - ButtonWidth && point.X < BarWidth - ButtonInset
		&& point.Y >= ButtonInset && point.Y < BarHeight - ButtonInset;

	/// <summary>Draws the frame and the pointer mark every <see cref="FramePeriod"/> milliseconds while the bar shows, until it is disposed.</summary>
	private void Run()
	{
		while ( true )
		{
			_wake.Wait();
			lock ( _lock )
			{
				if ( _isDisposed )
					break;
			}

			var started = Stopwatch.GetTimestamp();
			Draw();
			Thread.Sleep( Math.Max( 1, FramePeriod - (int)Stopwatch.GetElapsedTime( started ).TotalMilliseconds ) );
		}

		foreach ( var bitmap in _stripBitmaps )
			MacOverlay.ReleaseBitmap( bitmap );
		MacOverlay.ReleaseBitmap( _pointerBitmap );
		_frameInk.Release();
		_pointerInk.Release();
	}

	/// <summary>Draws the frame's light where it is now around the agent's window, which may have moved, or hides the frame while the window is closed,
	/// minimized or on another Space, and the mark around the pointer; then asks the main thread to show them.</summary>
	private void Draw()
	{
		long target;
		double seconds, ripple;
		lock ( _lock )
		{
			if ( !_isShown )
				return;
			target = _target;
			seconds = _clock.Elapsed.TotalSeconds;
			ripple = _ripple.IsRunning ? _ripple.Elapsed.TotalMilliseconds / ControlLight.RippleMilliseconds : 2;
			if ( ripple > 1 )
				_ripple.Reset();
		}

		Span<Placement> drawn = stackalloc Placement[OverlayCount];
		if ( !ScreenCatalog.IsScreen( target ) && MacDesktop.FindWindow( target ) is { IsOnscreen: true } window )
			DrawFrame( window.Bounds, seconds, drawn );
		DrawPointer( ripple, drawn );

		lock ( _lock )
		{
			var isQueued = _hasPending;
			for ( var index = 0; index < OverlayCount; index++ )
			{
				// An image the main thread has not taken yet stays when nothing newer replaces it.
				if ( drawn[index].Image == 0 )
					drawn[index].Image = _pending[index].Image;
				else
					MacOverlay.ReleaseImage( _pending[index].Image );
				_pending[index] = drawn[index];
			}
			_hasPending = true;
			if ( !_isShown || isQueued )
				return;
		}
		MacOverlay.RunOnMain( &PresentQueued, _id );
	}

	/// <summary>Draws the frame's four strips around a window's bounds in points.</summary>
	private void DrawFrame( MacRect bounds, double seconds, Span<Placement> drawn )
	{
		var (display, scale) = MacOverlay.FindDisplay( new() { X = bounds.X + bounds.Width / 2, Y = bounds.Y + bounds.Height / 2 } );
		if ( _frameInk.Follow( display ) )
		{
			for ( var index = 0; index < _stripBitmaps.Length; index++ )
			{
				MacOverlay.ReleaseBitmap( _stripBitmaps[index] );
				_stripBitmaps[index] = 0;
			}
			_shape = default;
		}
		if ( bounds.X != _shape.Bounds.X || bounds.Y != _shape.Bounds.Y || bounds.Width != _shape.Bounds.Width || bounds.Height != _shape.Bounds.Height || scale != _shape.Scale )
		{
			_shape = (bounds, scale);
			Layout( bounds, scale );
		}

		var head = ControlLight.FindHead( seconds );
		for ( var index = 0; index < _strips.Length; index++ )
		{
			var strip = _strips[index];
			if ( _stripBitmaps[index] == 0 )
				continue;

			strip.Paint( MacOverlay.ReadPixels( _stripBitmaps[index] ), head, _frameInk.Color );
			var frame = new MacRect { X = strip.Left / scale, Y = strip.Top / scale, Width = strip.Width / scale, Height = strip.Height / scale };
			drawn[1 + index] = new( MacOverlay.ToAppKit( frame ), MacOverlay.CreateImage( _stripBitmaps[index] ), scale, true );
		}
	}

	/// <summary>Places the four strips around the window's bounds in the pixels of its screen, making a new bitmap for a strip whose size changed or that
	/// has none.</summary>
	private void Layout( MacRect bounds, double scale )
	{
		var geometry = new ControlLight.Geometry( (int)Math.Round( bounds.X * scale ), (int)Math.Round( bounds.Y * scale ), (int)Math.Round( (bounds.X + bounds.Width) * scale ),
			(int)Math.Round( (bounds.Y + bounds.Height) * scale ), scale, Radius );
		var places = ControlLight.Arrange( geometry );
		for ( var index = 0; index < _strips.Length; index++ )
		{
			var (left, top, width, height) = places[index];
			if ( width != _strips[index].Width || height != _strips[index].Height || _stripBitmaps[index] == 0 )
			{
				MacOverlay.ReleaseBitmap( _stripBitmaps[index] );
				_stripBitmaps[index] = width > 0 && height > 0 ? MacOverlay.CreateBitmap( width, height, _frameInk.Space ) : 0;
			}
			_strips[index].Place( left, top, width, height, geometry );
		}
	}

	/// <summary>Places the mark around the pointer, drawing it again only for a new display or scale, or while a click's ripple spreads.</summary>
	private void DrawPointer( double ripple, Span<Placement> drawn )
	{
		var cursor = MacOverlay.ReadPointer();
		var (display, scale) = MacOverlay.FindDisplay( cursor );
		var side = (int)Math.Ceiling( ControlLight.PointerSize * scale );
		var isNew = _pointerInk.Follow( display ) | side != _pointerSide;
		if ( isNew )
		{
			MacOverlay.ReleaseBitmap( _pointerBitmap );
			_pointerBitmap = MacOverlay.CreateBitmap( side, side, _pointerInk.Space );
			_pointerSide = side;
		}
		if ( _pointerBitmap == 0 )
			return;

		nint image = 0;
		var isRippling = ripple <= 1;
		if ( isNew || isRippling || _wasRippling )
		{
			ControlLight.PaintPointer( MacOverlay.ReadPixels( _pointerBitmap ), side, scale, ripple, _pointerInk.Color );
			image = MacOverlay.CreateImage( _pointerBitmap );
		}
		_wasRippling = isRippling;

		// The pointer's position is its tip; the arrow's body hangs down and right of it, so the ring centers on the body, not on the tip.
		var size = side / scale;
		var frame = new MacRect { X = cursor.X + 5 - size / 2, Y = cursor.Y + 8 - size / 2, Width = size, Height = size };
		drawn[PointerIndex] = new( MacOverlay.ToAppKit( frame ), image, scale, true );
	}

	/// <summary>Shows what the drawing thread drew last: moves the strips and the pointer mark and hands their layers the new images; on the main thread.</summary>
	private void Present()
	{
		Span<Placement> taken = stackalloc Placement[OverlayCount];
		bool isShown;
		lock ( _lock )
		{
			_pending.CopyTo( taken );
			for ( var index = 0; index < OverlayCount; index++ )
				_pending[index].Image = 0;
			_hasPending = false;
			isShown = _isShown;
		}

		if ( !isShown || _overlays is not { } overlays )
		{
			foreach ( var placement in taken )
				MacOverlay.ReleaseImage( placement.Image );
			return;
		}

		MacOverlay.StartChanges();
		for ( var index = 1; index < OverlayCount; index++ )
		{
			var placement = taken[index];
			var overlay = overlays[index];
			if ( placement.Image != 0 )
			{
				MacOverlay.SendDouble( overlay.Layer, "setContentsScale:", placement.Scale );
				MacOverlay.Send( overlay.Layer, "setContents:", placement.Image );
				MacOverlay.ReleaseImage( placement.Image );
			}
			if ( placement.IsVisible )
				overlay.Show( placement.Frame );
			else
				overlay.Hide();
		}
		MacOverlay.EndChanges();
	}

	/// <summary>Moves the bar to the top middle of the visible area of the agent's window's screen, at that screen's scale, shows it without activating
	/// Loom and watches Esc; on the main thread.</summary>
	private void Place()
	{
		string title;
		long target;
		lock ( _lock )
		{
			if ( !_isShown )
				return;
			(title, target) = (_title, _target);
		}
		var overlays = _overlays ??= Create();

		var (visible, scale) = FindScreen( target );
		MacOverlay.StartChanges();
		MacOverlay.SetText( _titleLayer, title );
		foreach ( var layer in _textLayers )
			MacOverlay.SendDouble( layer, "setContentsScale:", scale );
		MacOverlay.EndChanges();
		overlays[BarIndex].Show( new() { X = visible.X + (visible.Width - BarWidth) / 2, Y = visible.Y + visible.Height - 10 - BarHeight, Width = BarWidth, Height = BarHeight } );

		if ( _localMonitor != 0 )
			return;
		s_watching = this;
		var events = MacOverlay.Class( "NSEvent" );
		_localMonitor = MacOverlay.Send( MacOverlay.Send( events, "addLocalMonitorForEventsMatchingMask:handler:", KeyDownMask | MouseUpMask, LocalHandler ), "retain" );
		_globalMonitor = MacOverlay.Send( MacOverlay.Send( events, "addGlobalMonitorForEventsMatchingMask:handler:", KeyDownMask, GlobalHandler ), "retain" );
	}

	/// <summary>Finds the visible area, without the menu bar and the Dock, in AppKit's points, and the scale of the screen that holds the agent's window,
	/// else of the screen with the menu bar.</summary>
	private static (MacRect Visible, double Scale) FindScreen( long target )
	{
		MacRect? bounds = null;
		if ( ScreenCatalog.IsScreen( target ) )
		{
			var screens = MacDesktop.ListScreens();
			var index = (int)(-target - 1);
			if ( index < screens.Count )
				bounds = screens[index].Bounds;
		}
		else if ( MacDesktop.FindWindow( target ) is { } window )
			bounds = window.Bounds;

		var all = MacOverlay.Send( MacOverlay.Class( "NSScreen" ), "screens" );
		var count = MacOverlay.Send( all, "count" );
		var chosen = count > 0 ? MacOverlay.Send( all, "objectAtIndex:", 0 ) : MacOverlay.Send( MacOverlay.Class( "NSScreen" ), "mainScreen" );
		if ( bounds is { } area )
		{
			var place = MacOverlay.ToAppKit( area );
			double x = place.X + place.Width / 2, y = place.Y + place.Height / 2;
			for ( nint index = 0; index < count; index++ )
			{
				var screen = MacOverlay.Send( all, "objectAtIndex:", index );
				var frame = MacOverlay.ReadRect( screen, "frame" );
				if ( x >= frame.X && x < frame.X + frame.Width && y >= frame.Y && y < frame.Y + frame.Height )
				{
					chosen = screen;
					break;
				}
			}
		}
		return (MacOverlay.ReadRect( chosen, "visibleFrame" ), MacOverlay.ReadDouble( chosen, "backingScaleFactor" ));
	}

	/// <summary>Makes the panels: the bar, a dark rounded panel with a hairline border, an accent dot, "Loom is using" and the window's title, then the
	/// Stop button with its Esc hint; the frame's four strips and the pointer mark; on the main thread.</summary>
	private MacOverlayWindow[] Create()
	{
		var overlays = new MacOverlayWindow[OverlayCount];
		for ( var index = 0; index < OverlayCount; index++ )
			overlays[index] = MacOverlay.CreateWindow( isClickThrough: index != BarIndex );

		MacOverlay.StartChanges();
		var bar = overlays[BarIndex].Layer;
		MacOverlay.SetColor( bar, "setBackgroundColor:", Panel );
		MacOverlay.SetColor( bar, "setBorderColor:", Border );
		MacOverlay.SendDouble( bar, "setBorderWidth:", 1 );
		MacOverlay.SendDouble( bar, "setCornerRadius:", 7 );
		MacOverlay.SendBool( bar, "setMasksToBounds:", true );

		var dot = MacOverlay.AddLayer( bar, "CALayer" );
		MacOverlay.SendRect( dot, "setFrame:", new() { X = 16, Y = (BarHeight - 8) / 2, Width = 8, Height = 8 } );
		MacOverlay.SendDouble( dot, "setCornerRadius:", 4 );
		MacOverlay.SetColor( dot, "setBackgroundColor:", Accent );

		var regular = MacOverlay.CreateFont( 13, 0 );
		var semibold = MacOverlay.CreateFont( 13, Semibold );
		var button = new MacRect { X = BarWidth - ButtonInset - ButtonWidth, Y = ButtonInset, Width = ButtonWidth, Height = BarHeight - 2 * ButtonInset };
		var prefix = AddText( bar, "Loom is using ", regular, Muted );
		var prefixSize = MacOverlay.ReadPoint( prefix, "preferredFrameSize" );
		MacOverlay.SendRect( prefix, "setFrame:", new() { X = 32, Y = (BarHeight - prefixSize.Y) / 2, Width = prefixSize.X, Height = prefixSize.Y } );
		_titleLayer = AddText( bar, "", semibold, Text );
		MacOverlay.Send( _titleLayer, "setTruncationMode:", MacOverlay.ReadAnimationConstant( "kCATruncationEnd" ) );
		MacOverlay.SendRect( _titleLayer, "setFrame:", new() { X = 32 + prefixSize.X, Y = (BarHeight - prefixSize.Y) / 2, Width = button.X - 10 - 32 - prefixSize.X, Height = prefixSize.Y } );

		var stop = MacOverlay.AddLayer( bar, "CALayer" );
		MacOverlay.SendRect( stop, "setFrame:", button );
		MacOverlay.SendDouble( stop, "setCornerRadius:", 5 );
		MacOverlay.SetColor( stop, "setBackgroundColor:", Accent );
		var label = AddText( stop, "Stop  \u00B7  Esc", semibold, Panel );
		MacOverlay.Send( label, "setAlignmentMode:", MacOverlay.ReadAnimationConstant( "kCAAlignmentCenter" ) );
		MacOverlay.SendRect( label, "setFrame:", new() { Y = (button.Height - prefixSize.Y) / 2, Width = button.Width, Height = prefixSize.Y } );
		MacOverlay.EndChanges();

		_textLayers = [prefix, _titleLayer, label];
		return overlays;
	}

	/// <summary>Adds a single-line text layer in a font and color to a layer.</summary>
	private static nint AddText( nint parent, string text, nint font, uint color )
	{
		var layer = MacOverlay.AddLayer( parent, "CATextLayer" );
		MacOverlay.Send( layer, "setFont:", font );
		MacOverlay.SendDouble( layer, "setFontSize:", 13 );
		MacOverlay.SetColor( layer, "setForegroundColor:", color );
		MacOverlay.SetText( layer, text );
		return layer;
	}

	/// <summary>Hides the bar, the frame and the pointer mark, and stops watching Esc; on the main thread.</summary>
	private void Conceal()
	{
		if ( _overlays is { } overlays )
		{
			foreach ( var overlay in overlays )
				overlay.Hide();
		}
		if ( _localMonitor == 0 )
			return;

		var events = MacOverlay.Class( "NSEvent" );
		MacOverlay.Send( events, "removeMonitor:", _localMonitor );
		MacOverlay.Send( events, "removeMonitor:", _globalMonitor );
		MacOverlay.Send( _localMonitor, "release" );
		MacOverlay.Send( _globalMonitor, "release" );
		(_localMonitor, _globalMonitor) = (0, 0);
		if ( s_watching == this )
			s_watching = null;
	}

	/// <summary>Hides the bar and tells the owner the user stopped the agent; on the main thread.</summary>
	private void Stop()
	{
		lock ( _lock )
		{
			if ( !_isShown )
				return;
			_isShown = false;
		}
		_wake.Reset();
		Conceal();
		_stop();
	}

	/// <summary>Hides and closes the panels and drops what the drawing thread left to show; on the main thread.</summary>
	private void Close()
	{
		Bars.TryRemove( _id, out _ );
		var pool = MacOverlay.StartPool();
		try
		{
			Conceal();
			foreach ( var overlay in _overlays ?? [] )
				overlay.Close();
			_overlays = null;
		}
		finally
		{
			MacOverlay.EndPool( pool );
		}

		lock ( _lock )
		{
			for ( var index = 0; index < OverlayCount; index++ )
			{
				MacOverlay.ReleaseImage( _pending[index].Image );
				_pending[index].Image = 0;
			}
		}
	}

	/// <summary>Describes where a panel goes and what it shows next.</summary>
	/// <param name="Frame">Its frame in AppKit's points.</param>
	/// <param name="Image">The image its layer shows next, owned until shown, or 0 to keep the one it shows.</param>
	/// <param name="Scale">The image's pixels per point.</param>
	/// <param name="IsVisible">Whether it shows.</param>
	private record struct Placement( MacRect Frame, nint Image, double Scale, bool IsVisible );

	/// <summary>Holds the color space of the display a part of the bar is drawn for, and the accent in it, so its images need no conversion on the main
	/// thread; on the drawing thread.</summary>
	private sealed class Ink
	{
		/// <summary>Gets the display.</summary>
		internal uint Display { get; private set; }

		/// <summary>Gets the display's color space, or 0 before the first display.</summary>
		internal nint Space { get; private set; }

		/// <summary>Gets the accent in the display's color space, as blue, green and red from 0 to 1.</summary>
		internal (float B, float G, float R) Color { get; private set; }

		/// <summary>Follows a display, reporting whether it changed, which makes the bitmaps of the old one wrong.</summary>
		internal bool Follow( uint display )
		{
			if ( display == Display && Space != 0 )
				return false;

			MacOverlay.ReleaseSpace( Space );
			Display = display;
			Space = MacOverlay.CopySpace( display );
			Color = MacOverlay.MatchColor( Accent, Space );
			return true;
		}

		/// <summary>Releases the color space.</summary>
		internal void Release()
		{
			MacOverlay.ReleaseSpace( Space );
			Space = 0;
		}
	}
}
