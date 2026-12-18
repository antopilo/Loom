using Goo;
using Goo.Embedding;
using Lokn.Core;

namespace Lokn.Modules.Browser;

/// <summary>Names the panel a page area belongs to.</summary>
/// <param name="Content">The panel that owns the page.</param>
/// <param name="PanelId">The panel's identifier, to tell whether the current layout shows it.</param>
internal sealed record BrowserViewInput( BrowserContent Content, Guid PanelId );

/// <summary>Reserves the page area and hosts the browser page: through a Goo <see cref="GpuSurface"/> fed by offscreen GPU capture
/// when available (giving full in-tree Z-order, rounded clipping, transforms, and readback), or via a child HWND fallback.</summary>
internal sealed class BrowserView : GuardedCell<BrowserViewInput>
{
	/// <summary>Defines how often the placement is checked in child-HWND fallback mode, in milliseconds.</summary>
	private const double SyncMs = 50;

	/// <summary>Retains the page area.</summary>
	private readonly ElementHandle _area = new();

	/// <summary>Tracks the active Goo GPU surface session, or null when using child-HWND fallback.</summary>
	private readonly State<GpuSurfaceSession?> _sessionState = new( null );

	/// <summary>Tracks the pointer cursor requested by the active GPU-surface page.</summary>
	private readonly State<Cursor> _cursor = new( Cursor.Default );

	/// <summary>Starts and stops the placement timer as the page area comes into and out of view.</summary>
	private readonly MotionSwitch _following;

	/// <summary>Holds the window placement timer while the page area is seen, or null; unlike a Cell timer it does not rebuild the view after each tick.</summary>
	private WindowTimer? _sync;

#if LOKN_WINDOWS
	/// <summary>Holds the offscreen WebView2 GPU capture bridge on Windows, or null when unsupported.</summary>
	private WebView2GpuBridge? _bridge;
#endif

	/// <summary>Stores Lokn's native window once borrowed.</summary>
	private nint _handle;

	/// <summary>Stores the last placement sent to the panel, to send only changes.</summary>
	private System.Drawing.Rectangle? _placed;

	/// <summary>Tracks whether any placement was sent yet.</summary>
	private bool _hasPlaced;

	/// <summary>Creates the view; a build that finds the page area seen starts following it.</summary>
	public BrowserView() => _following = new( UpdateFollowing );

	/// <summary>Builds the GPU surface when offscreen capture is available, or an empty container in child-HWND fallback mode.</summary>
	protected override Blob BuildView( BrowserViewInput input )
	{
		_following.Update( Host, LiveMotion.IsSeen( Host ) );
		if ( _sessionState.Value is { } session )
		{
			return new GpuSurface( session, ContentFit.Fill )
			{
				Handle = _area,
				FlexGrow = 1,
				MinHeight = 0,
				MinWidth = 0,
				Cursor = _cursor.Value,
				Focusable = true,
				OnPointerDown = e => ForwardPointer( e, BrowserPointerAction.Down ),
				OnPointerMove = e => ForwardPointer( e, BrowserPointerAction.Move ),
				OnPointerUp = e => ForwardPointer( e, BrowserPointerAction.Up ),
				OnPointerCancel = _ => Input.Content.Selected?.Page?.ForwardPointerLeave(),
				OnPointerLeave = _ => Input.Content.Selected?.Page?.ForwardPointerLeave(),
				OnWheel = ForwardWheel,
			};
		}

		return new Container
		{
			Handle = _area,
			FlexGrow = 1,
			MinHeight = 0,
			MinWidth = 0,
		};
	}

	/// <summary>Starts following the page area and opens the offscreen WebView2 GPU surface bridge when supported.</summary>
	protected override void Mounted()
	{
		_area.MetricsChanged += UpdateMetrics;
		Input.Content.Context.App.NativeSurfaceOcclusionChanged += UpdateOcclusion;
		Input.Content.Host.Changed += UpdateHost;
		Input.Content.CursorChanged += UpdateCursor;
		_handle = Host.NativeHandle.Handle;
		OpenBridge();
		UpdatePlacement();
	}

	/// <summary>Opens the Windows offscreen WebView2 GPU surface capture bridge when supported by the window.</summary>
	private void OpenBridge()
	{
#if LOKN_WINDOWS
		if ( !OperatingSystem.IsWindowsVersionAtLeast( 10, 0, 19041 ) || !Host.IsOpen )
			return;

		var bridge = WebView2GpuBridge.TryOpen( Host, action => Input.Content.Context.Post( action ) );
		if ( bridge is null )
			return;

		_bridge = bridge;
		bridge.Session.Invalidated += HandleBridgeInvalidated;
		_sessionState.Value = bridge.Session;
#endif
	}

	/// <summary>Clears the invalidated GPU surface session cleanly.</summary>
	private void HandleBridgeInvalidated()
	{
#if LOKN_WINDOWS
		if ( OperatingSystem.IsWindowsVersionAtLeast( 10, 0, 19041 ) && _bridge is { } old )
		{
			old.Session.Invalidated -= HandleBridgeInvalidated;
			_bridge = null;
			_sessionState.Value = null;
			Send( null );
			old.Dispose();
		}
#endif
	}

	/// <summary>Updates the cursor shown over the browser GPU surface.</summary>
	private void UpdateCursor( Cursor cursor )
	{
		if ( _cursor.Value != cursor )
			_cursor.Value = cursor;
	}

	/// <summary>Forwards a Goo pointer event in element-local physical pixels to the active WebView2 composition controller.</summary>
	private void ForwardPointer( PointerEvent e, BrowserPointerAction action )
	{
		if ( action == BrowserPointerAction.Down )
			e.Capture();
		var scaleX = Host.Metrics.DisplayScaleX * Host.UiScale;
		var scaleY = Host.Metrics.DisplayScaleY * Host.UiScale;
		Input.Content.Selected?.Page?.ForwardPointer( e, action, scaleX > 0 ? scaleX : Host.PixelScale, scaleY > 0 ? scaleY : Host.PixelScale );
		if ( action == BrowserPointerAction.Up )
			e.ReleaseCapture();
	}

	/// <summary>Forwards a Goo mouse wheel event in element-local physical pixels to the active WebView2 composition controller.</summary>
	private void ForwardWheel( WheelEvent e )
	{
		var scaleX = Host.Metrics.DisplayScaleX * Host.UiScale;
		var scaleY = Host.Metrics.DisplayScaleY * Host.UiScale;
		Input.Content.Selected?.Page?.ForwardWheel( e, scaleX > 0 ? scaleX : Host.PixelScale, scaleY > 0 ? scaleY : Host.PixelScale );
	}

	/// <summary>Places the page at once, then checks its placement on the timer while the area is seen; otherwise the placement settles and the timer stops.</summary>
	private void UpdateFollowing( bool isSeen )
	{
		_sync?.Dispose();
		_sync = null;
		if ( Lifetime.IsCancellationRequested )
			return;
		_sync = isSeen ? Host.Every( TimeSpan.FromMilliseconds( SyncMs ), UpdatePlacement ) : null;
		UpdatePlacement();
	}

	/// <summary>Hides the page and releases the GPU capture bridge when its area leaves the screen.</summary>
	protected override void Unmounting()
	{
		_area.MetricsChanged -= UpdateMetrics;
		Input.Content.Context.App.NativeSurfaceOcclusionChanged -= UpdateOcclusion;
		Input.Content.Host.Changed -= UpdateHost;
		Input.Content.CursorChanged -= UpdateCursor;
		_sync?.Dispose();
		Send( null );
#if LOKN_WINDOWS
		if ( OperatingSystem.IsWindowsVersionAtLeast( 10, 0, 19041 ) && _bridge is { } bridge )
		{
			bridge.Session.Invalidated -= HandleBridgeInvalidated;
			_bridge = null;
			_sessionState.Value = null;
			bridge.Dispose();
		}
#endif
		_handle = 0;
	}

	/// <summary>Follows a layout change of the page area at once, between timer ticks.</summary>
	private void UpdateMetrics( ElementMetrics metrics ) => UpdatePlacement();

	/// <summary>Hides the native page before a shell overlay opens in child-HWND fallback mode; GPU surface mode composites overlays directly above it.</summary>
	private void UpdateOcclusion()
	{
#if LOKN_WINDOWS
		if ( _bridge is not null )
			return;
#endif
		if ( Input.Content.Context.App.NativeSurfacesOccluded )
			Send( null );
	}

	/// <summary>Hides the native page at once when the panel's host goes offline or is removed, and shows it again when it reconnects.</summary>
	private void UpdateHost() => UpdatePlacement();

	/// <summary>Sends the area in physical pixels, or null when the panel is hidden or has no room.</summary>
	private void UpdatePlacement()
	{
		if ( _handle == 0 )
			_handle = Host.NativeHandle.Handle;
		if ( _handle == 0 || !Host.IsOpen )
			return;

		var input = Input;
		var box = _area.BorderBox;
#if LOKN_WINDOWS
		if ( OperatingSystem.IsWindowsVersionAtLeast( 10, 0, 19041 ) && _bridge is { } bridge )
		{
			if ( !_area.IsMounted || box.Width < 1 || box.Height < 1
				|| !input.Content.IsShown( input.PanelId ) || !input.Content.Host.IsOnline )
			{
				Send( null );
				return;
			}

			var sx = Host.Metrics.DisplayScaleX * Host.UiScale;
			var sy = Host.Metrics.DisplayScaleY * Host.UiScale;
			var w = Math.Max( 1, (int)Math.Round( box.Width * (sx > 0 ? sx : Host.PixelScale) ) );
			var h = Math.Max( 1, (int)Math.Round( box.Height * (sy > 0 ? sy : Host.PixelScale) ) );
			bridge.Resize( w, h );
			Send( new System.Drawing.Rectangle( 0, 0, w, h ) );
			return;
		}
#endif

		if ( !_area.IsMounted || box.Width < 1 || box.Height < 1 || !input.Content.IsShown( input.PanelId ) || input.Content.Context.App.NativeSurfacesOccluded
			|| !input.Content.Host.IsOnline )
		{
			Send( null );
			return;
		}

		// Goo lays out in scaled logical units; the page is placed in the window's physical pixels on Windows, and in its points on macOS.
		var nativeWidth = Host.Metrics.NativeWidth;
		var scale = nativeWidth > 0 && BrowserEngine.TryReadClientWidth( _handle, out var width ) ? Host.UiScale * width / nativeWidth : Host.UiScale;
		var left = (int)Math.Round( box.X * scale );
		var top = (int)Math.Round( box.Y * scale );
		Send( new System.Drawing.Rectangle( left, top, (int)Math.Round( (box.X + box.Width) * scale ) - left, (int)Math.Round( (box.Y + box.Height) * scale ) - top ) );
	}

	/// <summary>Sends a placement when it changed.</summary>
	private void Send( System.Drawing.Rectangle? placement )
	{
		if ( _hasPlaced && placement == _placed )
			return;

		_hasPlaced = true;
		_placed = placement;
#if LOKN_WINDOWS
		Input.Content.Place( Host, _handle, placement, OperatingSystem.IsWindowsVersionAtLeast( 10, 0, 19041 ) ? _bridge?.VisualTarget : null );
#else
		Input.Content.Place( Host, _handle, placement );
#endif
	}
}
