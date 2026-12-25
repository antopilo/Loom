using CoreAnimation;
using CoreGraphics;
using Foundation;
using Goo;
using Lokn.Core;
using ObjCRuntime;
using UIKit;

namespace Lokn.iOS;

/// <summary>Shows a Goo window in a UIKit view: it draws on the view's Metal layer at the display's refresh rate while Goo asks for frames, and hands
/// the view's touches to Goo as touch pointers.</summary>
/// <remarks>Frames follow Goo's demand, as Goo.Android's view does: a display link runs while Goo wants the next frame at once, waits as long as Goo
/// asks, and stops while nothing changes, so an idle view costs the GPU nothing.</remarks>
internal sealed partial class GooView : UIView
{
	/// <summary>Holds every open view, so the scene can stop and resume them all.</summary>
	private static readonly List<WeakReference<GooView>> Open = [];

	/// <summary>Holds the window's host.</summary>
	private readonly GooHost _host;

	/// <summary>Drives frames while Goo asks for them; null while the view is off screen.</summary>
	private CADisplayLink? _link;

	/// <summary>Holds the time of the last frame, or zero before the first.</summary>
	private double _lastFrame;

	/// <summary>Is one while a frame request waits for the main thread, so requests from Goo's threads post it once.</summary>
	private int _wakePosted;

	/// <summary>Tracks whether the app is in the background, where nothing draws.</summary>
	private bool _isSuspended;

	/// <summary>Tracks whether the view was closed and released its window.</summary>
	private bool _isClosed;

	/// <summary>Identifies the touch pointer a trackpad or mouse wheel scroll drives; real touches use their own identity.</summary>
	private const long ScrollPointerId = -1;

	/// <summary>Defines how far a trackpad or wheel scroll moves, in points, before it starts its pan, so a tiny one never presses what is under it.</summary>
	private const double ScrollSlop = 4;

	/// <summary>Holds where the current trackpad or wheel scroll started, in points.</summary>
	private CGPoint _scrollStart;

	/// <summary>Tracks whether the current trackpad or wheel scroll has pressed its touch pointer.</summary>
	private bool _isScrolling;

	/// <summary>Attaches a Goo window to a new view.</summary>
	/// <param name="window">The window, not opened anywhere else.</param>
	public GooView( Goo.Window window ) : base( CGRect.Empty )
	{
		GooWindow = window;
		_host = new GooHost( this );
		MultipleTouchEnabled = true;
		MetalLayer.Opaque = true;
		// A trackpad, a mouse wheel and the simulator's scrolling arrive as indirect scroll gestures, not touches; they drive Goo's own touch pan, so
		// they scroll and fling as a finger does. Direct touches stay with the touch methods below.
		AddGestureRecognizer( new UIPanGestureRecognizer( Scroll ) { AllowedScrollTypesMask = UIScrollTypeMask.All, MaximumNumberOfTouches = 0 } );
		window.Attach( _host );
		window.Focus.EditorChanged += OnEditorChanged;
		ObserveKeyboard();
		Open.Add( new( this ) );
	}

	/// <summary>Gets the Goo window the view shows.</summary>
	public Goo.Window GooWindow { get; }

	/// <summary>Raised on the main thread after a layout or a safe area change, with the view's width and its safe area's insets in Goo's units.</summary>
	public event Action<double, UIEdgeInsets>? MetricsChanged;

	/// <summary>Defines how much larger Loom draws on a phone than on a desktop screen, which is read from further away: Goo's units are the view's
	/// points divided by it, so the theme's body text reads at iOS's 17 points (docs/proposals/mobile.md, Phone design rules).</summary>
	internal const double Zoom = CompactMetrics.Zoom;

	/// <summary>Gets the view's layer, a Metal layer Vulkan presents to.</summary>
	internal CAMetalLayer MetalLayer => (CAMetalLayer)Layer;

	/// <summary>Makes the view's layer a Metal layer.</summary>
	[Export( "layerClass" )]
	public static Class LayerClass() => new( typeof( CAMetalLayer ) );

	/// <summary>Stops drawing in every open view, as the app goes to the background.</summary>
	internal static void SuspendAll()
	{
		foreach ( var view in Live() )
			view.Suspend();
	}

	/// <summary>Draws again in every open view, as the app comes back.</summary>
	internal static void ResumeAll()
	{
		foreach ( var view in Live() )
			view.Resume();
	}

	/// <summary>Sizes the swapchain to the view's new bounds and reports them, and what of them the keyboard covers.</summary>
	public override void LayoutSubviews()
	{
		base.LayoutSubviews();
		UpdateSize();
		ReportMetrics();
		UpdateKeyboardOverlap();
	}

	/// <summary>Reports the new safe area, such as after the device turned.</summary>
	public override void SafeAreaInsetsDidChange()
	{
		base.SafeAreaInsetsDidChange();
		ReportMetrics();
	}

	/// <summary>Reports the view's width and its safe area in Goo's units.</summary>
	private void ReportMetrics()
	{
		var safe = SafeAreaInsets;
		MetricsChanged?.Invoke( Bounds.Width / Zoom, new UIEdgeInsets( (nfloat)(safe.Top / Zoom), (nfloat)(safe.Left / Zoom), (nfloat)(safe.Bottom / Zoom),
			(nfloat)(safe.Right / Zoom) ) );
	}

	/// <summary>Starts frames once the view is in a window, at that screen's scale, and takes the keyboard if Goo edits a field; stops them once it
	/// leaves.</summary>
	public override void MovedToWindow()
	{
		base.MovedToWindow();
		if ( Window is { } window && !_isClosed )
		{
			ContentScaleFactor = window.Screen.Scale;
			UpdateSize();
			_link ??= CreateLink();
			RequestFrame();
			PostResponderUpdate();
		}
		else
		{
			StopLink();
		}
	}

	/// <summary>Asks for a frame; safe from any thread.</summary>
	internal void RequestFrame()
	{
		if ( Interlocked.Exchange( ref _wakePosted, 1 ) != 0 )
			return;

		BeginInvokeOnMainThread( () =>
		{
			Interlocked.Exchange( ref _wakePosted, 0 );
			if ( _isClosed || _isSuspended || !_host.IsPresentationAttached )
				return;
			_host.ServicePendingSubmission();
			if ( _link is { } link )
				link.Paused = false;
		} );
	}

	/// <summary>Releases the window and its GPU resources, once the view's screen is gone for good, and gives up the keyboard.</summary>
	internal void Close()
	{
		if ( _isClosed )
			return;

		ReleaseKeys();
		GooWindow.Focus.EditorChanged -= OnEditorChanged;
		_isClosed = true;
		StopObservingKeyboard();
		if ( IsFirstResponder )
			ResignFirstResponder();
		StopLink();
		Open.RemoveAll( reference => !reference.TryGetTarget( out var view ) || view == this );
		if ( _host.IsPresentationAttached )
			_host.DetachPresentation();
		_host.Dispose();
	}

	/// <summary>Hands new touches to Goo as pressed touch pointers.</summary>
	public override void TouchesBegan( NSSet touches, UIEvent? evt ) => Forward( touches, TouchPhase.Began );

	/// <summary>Hands moved touches to Goo.</summary>
	public override void TouchesMoved( NSSet touches, UIEvent? evt ) => Forward( touches, TouchPhase.Moved );

	/// <summary>Hands lifted touches to Goo as released pointers.</summary>
	public override void TouchesEnded( NSSet touches, UIEvent? evt ) => Forward( touches, TouchPhase.Ended );

	/// <summary>Cancels touches the system took over, such as the home indicator's swipe or an incoming call, so Goo clicks nothing.</summary>
	public override void TouchesCancelled( NSSet touches, UIEvent? evt ) => Forward( touches, TouchPhase.Cancelled );

	/// <summary>Lists the open views still alive.</summary>
	private static List<GooView> Live()
	{
		Open.RemoveAll( reference => !reference.TryGetTarget( out _ ) );
		return [.. Open.Select( reference => reference.TryGetTarget( out var view ) ? view : null ).OfType<GooView>()];
	}

	/// <summary>Creates the display link on the main run loop, paused until Goo asks for a frame, at up to 120 Hz.</summary>
	private CADisplayLink CreateLink()
	{
		var link = CADisplayLink.Create( DrawFrame );
		link.PreferredFrameRateRange = CAFrameRateRange.Create( 60, 120, 120 );
		link.Paused = true;
		link.AddToRunLoop( NSRunLoop.Main, NSRunLoopMode.Common );
		return link;
	}

	/// <summary>Stops and releases the display link.</summary>
	private void StopLink()
	{
		_link?.Invalidate();
		_link = null;
		_lastFrame = 0;
	}

	/// <summary>Sizes the Metal layer and the swapchain to the view's bounds in pixels, and Goo's window to them in its units, and attaches presentation
	/// the first time.</summary>
	private void UpdateSize()
	{
		var bounds = Bounds;
		if ( _isClosed || bounds.Width <= 0 || bounds.Height <= 0 )
			return;

		var scale = ContentScaleFactor;
		var pixelWidth = (int)Math.Round( bounds.Width * scale );
		var pixelHeight = (int)Math.Round( bounds.Height * scale );
		MetalLayer.ContentsScale = scale;
		MetalLayer.DrawableSize = new CGSize( pixelWidth, pixelHeight );
		_host.Resize( (int)Math.Round( bounds.Width / Zoom ), (int)Math.Round( bounds.Height / Zoom ), pixelWidth, pixelHeight );
		if ( !_host.IsPresentationAttached && !_isSuspended )
			_host.AttachPresentation();
		RequestFrame();
	}

	/// <summary>Draws a frame, then keeps the link running while Goo wants the next one at once, or pauses it until Goo's delay passes or it asks.</summary>
	private void DrawFrame()
	{
		if ( _link is not { } link || _isClosed || _isSuspended || !_host.IsPresentationAttached )
			return;

		var now = link.Timestamp;
		var elapsed = _lastFrame == 0 ? 0 : Math.Max( 0, now - _lastFrame );
		_lastFrame = now;
		_host.RenderFrame( elapsed );
		if ( _afterFrame is { } after )
		{
			_afterFrame = null;
			after();
		}
		var delay = _host.NextFrameDelaySeconds;
		if ( delay <= 0 )
			return;

		link.Paused = true;
		if ( !double.IsPositiveInfinity( delay ) )
			NSTimer.CreateScheduledTimer( delay, false, _ => RequestFrame() );
	}

	/// <summary>Holds what runs once the next frame is drawn, or null.</summary>
	private Action? _afterFrame;

	/// <summary>Runs an action once Goo has drawn its next frame, such as starting a slide once the screen it moves is drawn, and asks for that frame.</summary>
	/// <param name="action">What runs; it replaces one still waiting.</param>
	internal void AfterNextFrame( Action action )
	{
		_afterFrame = action;
		RequestFrame();
	}

	/// <summary>Stops drawing while the app is in the background.</summary>
	private void Suspend()
	{
		if ( _isSuspended || _isClosed )
			return;

		_isSuspended = true;
		if ( _link is { } link )
			link.Paused = true;
		_host.Suspend();
	}

	/// <summary>Draws and takes input again as the app comes back. A new display link replaces the one paused for the background, which never fired
	/// again, and the window takes back the focus <see cref="EmbeddedWindowHost.Suspend"/> took: Goo drops presses and keys while it is unfocused.</summary>
	private void Resume()
	{
		if ( !_isSuspended || _isClosed )
			return;

		_isSuspended = false;
		_host.Resume();
		_host.SetFocused( true );
		if ( _link is not null )
		{
			StopLink();
			_link = CreateLink();
		}
		UpdateSize();
	}

	/// <summary>Hands touches to Goo's input in Goo's units.</summary>
	private void Forward( NSSet touches, TouchPhase phase )
	{
		if ( _isClosed )
			return;

		var input = GooWindow.PlatformInput;
		foreach ( var touch in touches.ToArray<UITouch>() )
		{
			var point = ToGoo( touch.LocationInView( this ) );
			var id = (long)(nint)touch.Handle;
			var pressure = touch.MaximumPossibleForce > 0 ? (float)(touch.Force / touch.MaximumPossibleForce) : 1f;
			switch ( phase )
			{
				case TouchPhase.Began:
					input.PointerPress( id, PointerDevice.Touch, point.X, point.Y, PointerButton.Primary, default, pressure );
					break;
				case TouchPhase.Moved:
					input.PointerMove( id, PointerDevice.Touch, point.X, point.Y, default, pressure );
					break;
				case TouchPhase.Ended:
					input.PointerRelease( id, PointerDevice.Touch, point.X, point.Y, PointerButton.Primary, default, 0f );
					break;
				case TouchPhase.Cancelled:
					input.PointerCancel( id, PointerDevice.Touch );
					break;
			}
		}
		RequestFrame();
	}

	/// <summary>Hands a trackpad or mouse wheel scroll to Goo as a touch drag from where it started, pressed once it moved past
	/// <see cref="ScrollSlop"/>.</summary>
	private void Scroll( UIPanGestureRecognizer gesture )
	{
		if ( _isClosed )
			return;

		var input = GooWindow.PlatformInput;
		var moved = gesture.TranslationInView( this );
		var to = ToGoo( new CGPoint( _scrollStart.X + moved.X, _scrollStart.Y + moved.Y ) );
		switch ( gesture.State )
		{
			case UIGestureRecognizerState.Began:
				// UIKit begins the gesture once it has moved a little, so its start is where the pointer is less what it moved.
				var at = gesture.LocationInView( this );
				_scrollStart = new CGPoint( at.X - moved.X, at.Y - moved.Y );
				_isScrolling = false;
				break;
			case UIGestureRecognizerState.Changed:
				if ( !_isScrolling )
				{
					if ( Math.Abs( moved.X ) + Math.Abs( moved.Y ) < ScrollSlop )
						break;
					var start = ToGoo( _scrollStart );
					input.PointerPress( ScrollPointerId, PointerDevice.Touch, start.X, start.Y, PointerButton.Primary, default, 1f );
					_isScrolling = true;
				}
				input.PointerMove( ScrollPointerId, PointerDevice.Touch, to.X, to.Y, default, 1f );
				break;
			case UIGestureRecognizerState.Ended when _isScrolling:
				input.PointerRelease( ScrollPointerId, PointerDevice.Touch, to.X, to.Y, PointerButton.Primary, default, 0f );
				_isScrolling = false;
				break;
			case UIGestureRecognizerState.Cancelled or UIGestureRecognizerState.Failed when _isScrolling:
				input.PointerCancel( ScrollPointerId, PointerDevice.Touch );
				_isScrolling = false;
				break;
		}
		RequestFrame();
	}

	/// <summary>Converts a point in the view's points to Goo's units.</summary>
	/// <param name="point">The point.</param>
	private static CGPoint ToGoo( CGPoint point ) => new( point.X / Zoom, point.Y / Zoom );

	/// <summary>Converts a rectangle in Goo's units to the view's points.</summary>
	/// <param name="x">The left edge.</param>
	/// <param name="y">The top edge.</param>
	/// <param name="width">The width.</param>
	/// <param name="height">The height.</param>
	private static CGRect ToPoints( double x, double y, double width, double height ) => new( x * Zoom, y * Zoom, width * Zoom, height * Zoom );

	/// <summary>Names the touch phases <see cref="Forward"/> hands on.</summary>
	private enum TouchPhase
	{
		/// <summary>A finger touched down.</summary>
		Began,

		/// <summary>A finger moved.</summary>
		Moved,

		/// <summary>A finger lifted.</summary>
		Ended,

		/// <summary>The system took the touch over.</summary>
		Cancelled,
	}
}
