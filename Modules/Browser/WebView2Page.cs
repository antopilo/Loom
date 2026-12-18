using System.Runtime.InteropServices;
using System.Text.Json;
using Goo;
using Microsoft.Web.WebView2.Core;

namespace Lokn.Modules.Browser;

/// <summary>Shows a page with a WebView2 controller, either hosted via composition for a Goo <see cref="GpuSurface"/> or as a native child window of Lokn's window,
/// and drives it for agents through the Chrome DevTools Protocol: scripts, real pointer and keyboard input, and screenshots.</summary>
internal sealed class WebView2Page : BrowserPage
{
	/// <summary>Stores the page's controller.</summary>
	private readonly CoreWebView2Controller _controller;

	/// <summary>Stores the composition controller when hosted in a Goo <see cref="GpuSurface"/>, or null in child-HWND mode.</summary>
	private readonly CoreWebView2CompositionController? _composition;

	/// <summary>Stores the page's web view.</summary>
	private readonly CoreWebView2 _web;

	/// <summary>Stores Lokn's window, which takes the keyboard back from the page.</summary>
	private readonly nint _parent;

	/// <summary>Stores the composition visual target currently bound to <see cref="CoreWebView2CompositionController.RootVisualTarget"/>.</summary>
	private object? _attachedTarget;

	/// <summary>Wraps a controller and forwards its events.</summary>
	internal WebView2Page( CoreWebView2Controller controller )
	{
		_controller = controller;
		_composition = controller as CoreWebView2CompositionController;
		_parent = controller.ParentWindow;
		_web = controller.CoreWebView2;
		if ( _composition is not null )
			_composition.CursorChanged += ( _, _ ) => OnCursorChanged( MapCursor( _composition.SystemCursorId ) );
		controller.AcceleratorKeyPressed += ( _, e ) => UpdateAccelerator( e );
		controller.GotFocus += ( _, _ ) => OnGotFocus();
		controller.LostFocus += ( _, _ ) => OnLostFocus();
		_web.SourceChanged += ( _, e ) => OnSourceChanged( e.IsNewDocument );
		_web.DocumentTitleChanged += ( _, _ ) => OnTitleChanged();
		_web.HistoryChanged += ( _, _ ) => OnHistoryChanged();
		_web.NavigationStarting += ( _, e ) =>
		{
			var start = new BrowserNavigationStart( e.Uri, e.IsRedirected, e.IsUserInitiated, e.NavigationId );
			OnNavigationStarting( start );
			if ( start.Cancel )
				e.Cancel = true;
		};
		_web.ContentLoading += ( _, _ ) => OnContentLoading();
		_web.DOMContentLoaded += ( _, _ ) => OnDomContentLoaded();
		_web.NavigationCompleted += ( _, e ) => OnNavigationCompleted( new( e.NavigationId, e.IsSuccess, e.HttpStatusCode, e.WebErrorStatus.ToString() ) );
		_web.WebMessageReceived += ( _, e ) => OnMessageReceived( e.WebMessageAsJson );
		_web.NewWindowRequested += ( _, e ) =>
		{
			var request = new BrowserNewWindow( e.Uri );
			OnNewWindowRequested( request );
			if ( request.Handled )
				e.Handled = true;
		};
	}

	/// <inheritdoc/>
	internal override string Source => _web.Source;

	/// <inheritdoc/>
	internal override string DocumentTitle => _web.DocumentTitle;

	/// <inheritdoc/>
	internal override bool CanGoBack => _web.CanGoBack;

	/// <inheritdoc/>
	internal override bool CanGoForward => _web.CanGoForward;

	/// <inheritdoc/>
	internal override void SetBackground( Color color ) =>
		_controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb( color.R, color.G, color.B );

	/// <inheritdoc/>
	internal override void Navigate( string address ) => _web.Navigate( address );

	/// <inheritdoc/>
	internal override void GoBack() => _web.GoBack();

	/// <inheritdoc/>
	internal override void GoForward() => _web.GoForward();

	/// <inheritdoc/>
	internal override void Reload() => _web.Reload();

	/// <inheritdoc/>
	internal override void Stop() => _web.Stop();

	/// <inheritdoc/>
	internal override bool UsesGpuSurface => _composition is not null;

	/// <inheritdoc/>
	internal override void AttachVisualTarget( object? visualTarget )
	{
		if ( _composition is null || ReferenceEquals( _attachedTarget, visualTarget ) )
			return;

		try
		{
			_composition.RootVisualTarget = visualTarget;
			_attachedTarget = visualTarget;
		}
		catch ( COMException )
		{
			_attachedTarget = null;
		}
	}

	/// <inheritdoc/>
	internal override void ForwardPointer( PointerEvent e, BrowserPointerAction action, double scaleX, double scaleY )
	{
		if ( _composition is null )
			return;

		var point = new System.Drawing.Point( (int)Math.Round( e.Position.X * scaleX ), (int)Math.Round( e.Position.Y * scaleY ) );
		var virtualKeys = MapVirtualKeys( e.Buttons, e.Modifiers );
		var (kind, mouseData) = action switch
		{
			BrowserPointerAction.Move => (CoreWebView2MouseEventKind.Move, 0u),
			BrowserPointerAction.Leave => (CoreWebView2MouseEventKind.Leave, 0u),
			BrowserPointerAction.Down => e.Button switch
			{
				PointerButton.Primary => (e.ClickCount == 2 ? CoreWebView2MouseEventKind.LeftButtonDoubleClick : CoreWebView2MouseEventKind.LeftButtonDown, 0u),
				PointerButton.Secondary => (e.ClickCount == 2 ? CoreWebView2MouseEventKind.RightButtonDoubleClick : CoreWebView2MouseEventKind.RightButtonDown, 0u),
				PointerButton.Middle => (e.ClickCount == 2 ? CoreWebView2MouseEventKind.MiddleButtonDoubleClick : CoreWebView2MouseEventKind.MiddleButtonDown, 0u),
				PointerButton.Back => (CoreWebView2MouseEventKind.XButtonDown, 1u),
				PointerButton.Forward => (CoreWebView2MouseEventKind.XButtonDown, 2u),
				_ => (CoreWebView2MouseEventKind.Move, 0u),
			},
			BrowserPointerAction.Up => e.Button switch
			{
				PointerButton.Primary => (CoreWebView2MouseEventKind.LeftButtonUp, 0u),
				PointerButton.Secondary => (CoreWebView2MouseEventKind.RightButtonUp, 0u),
				PointerButton.Middle => (CoreWebView2MouseEventKind.MiddleButtonUp, 0u),
				PointerButton.Back => (CoreWebView2MouseEventKind.XButtonUp, 1u),
				PointerButton.Forward => (CoreWebView2MouseEventKind.XButtonUp, 2u),
				_ => (CoreWebView2MouseEventKind.Move, 0u),
			},
			_ => (CoreWebView2MouseEventKind.Move, 0u),
		};
		try
		{
			_composition.SendMouseInput( kind, virtualKeys, mouseData, point );
		}
		catch ( COMException )
		{
		}
		if ( action == BrowserPointerAction.Up )
			Focus();
	}

	/// <inheritdoc/>
	internal override void ForwardPointerLeave()
	{
		if ( _composition is null )
			return;
		try
		{
			_composition.SendMouseInput( CoreWebView2MouseEventKind.Leave, CoreWebView2MouseEventVirtualKeys.None, 0u, default );
		}
		catch ( COMException )
		{
		}
	}

	/// <inheritdoc/>
	internal override void ForwardWheel( WheelEvent e, double scaleX, double scaleY )
	{
		if ( _composition is null )
			return;
		var point = new System.Drawing.Point( (int)Math.Round( e.Position.X * scaleX ), (int)Math.Round( e.Position.Y * scaleY ) );
		var virtualKeys = MapVirtualKeys( PointerButtons.None, e.Modifiers );
		try
		{
			if ( e.Delta.Y != 0 )
			{
				var deltaY = unchecked((uint)(int)Math.Round( e.Delta.Y * 120.0 ));
				_composition.SendMouseInput( CoreWebView2MouseEventKind.Wheel, virtualKeys, deltaY, point );
			}
			if ( e.Delta.X != 0 )
			{
				var deltaX = unchecked((uint)(int)Math.Round( e.Delta.X * 120.0 ));
				_composition.SendMouseInput( CoreWebView2MouseEventKind.HorizontalWheel, virtualKeys, deltaX, point );
			}
		}
		catch ( COMException )
		{
		}
	}

	private static CoreWebView2MouseEventVirtualKeys MapVirtualKeys( PointerButtons buttons, KeyModifiers modifiers )
	{
		var keys = CoreWebView2MouseEventVirtualKeys.None;
		if ( buttons.HasFlag( PointerButtons.Primary ) )
			keys |= CoreWebView2MouseEventVirtualKeys.LeftButton;
		if ( buttons.HasFlag( PointerButtons.Secondary ) )
			keys |= CoreWebView2MouseEventVirtualKeys.RightButton;
		if ( buttons.HasFlag( PointerButtons.Middle ) )
			keys |= CoreWebView2MouseEventVirtualKeys.MiddleButton;
		if ( buttons.HasFlag( PointerButtons.Back ) )
			keys |= CoreWebView2MouseEventVirtualKeys.XButton1;
		if ( buttons.HasFlag( PointerButtons.Forward ) )
			keys |= CoreWebView2MouseEventVirtualKeys.XButton2;
		if ( modifiers.HasShift )
			keys |= CoreWebView2MouseEventVirtualKeys.Shift;
		if ( modifiers.HasCtrl )
			keys |= CoreWebView2MouseEventVirtualKeys.Control;
		return keys;
	}

	private static Cursor MapCursor( uint systemCursorId ) => systemCursorId switch
	{
		32513 => Cursor.Text,
		32649 => Cursor.Pointer,
		32644 => Cursor.ResizeHorizontal,
		32645 => Cursor.ResizeVertical,
		32642 => Cursor.ResizeNorthwestSoutheast,
		32643 => Cursor.ResizeNortheastSouthwest,
		32646 => Cursor.Move,
		32648 => Cursor.NotAllowed,
		32514 => Cursor.Wait,
		32650 => Cursor.Progress,
		32515 => Cursor.Crosshair,
		_ => Cursor.Default,
	};

	/// <inheritdoc/>
	internal override void Place( System.Drawing.Rectangle? bounds )
	{
		if ( bounds is { } placement )
		{
			_controller.Bounds = _composition is not null
				? new System.Drawing.Rectangle( 0, 0, Math.Max( 1, placement.Width ), Math.Max( 1, placement.Height ) )
				: placement;
			_controller.IsVisible = true;
		}
		else
		{
			_controller.IsVisible = false;
		}
	}

	/// <inheritdoc/>
	internal override void Focus() => _controller.MoveFocus( CoreWebView2MoveFocusReason.Programmatic );

	/// <inheritdoc/>
	internal override void ReturnKeyboard() => BrowserKeys.Focus( _parent );

	/// <inheritdoc/>
	internal override void ReclaimKeyboard() => BrowserKeys.Reclaim( _parent );

	/// <inheritdoc/>
	/// <remarks>Windows keeps the keyboard on a hidden window, where typing goes nowhere.</remarks>
	internal override void ReleaseKeyboard( bool wasFocused ) => BrowserKeys.Release( _parent, wasFocused );

	/// <inheritdoc/>
	internal override void Close()
	{
		AttachVisualTarget( null );
		_controller.Close();
	}

	/// <inheritdoc/>
	internal override Task AddStartScriptAsync( string script ) => _web.AddScriptToExecuteOnDocumentCreatedAsync( script );

	/// <inheritdoc/>
	internal override Task<string> ExecuteScriptAsync( string script ) => _web.ExecuteScriptAsync( script );

	/// <inheritdoc/>
	internal override void PostMessage( string json ) => _web.PostWebMessageAsJson( json );

	/// <inheritdoc/>
	internal override async Task<JsonElement?> EvaluateAsync( string expression )
	{
		var response = await CallAsync( "Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true, userGesture = true } );
		if ( response.TryGetProperty( "exceptionDetails", out var failure ) )
		{
			var message = failure.TryGetProperty( "exception", out var exception ) && exception.TryGetProperty( "description", out var description )
				? description.GetString()
				: failure.GetProperty( "text" ).GetString();
			throw new InvalidOperationException( "The script threw " + message );
		}

		return response.GetProperty( "result" ).TryGetProperty( "value", out var value ) ? value : null;
	}

	/// <inheritdoc/>
	internal override async Task ClickAsync( double x, double y )
	{
		await CallAsync( "Input.dispatchMouseEvent", new { type = "mouseMoved", x, y } );
		await CallAsync( "Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", buttons = 1, clickCount = 1 } );
		await CallAsync( "Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = 1 } );
	}

	/// <inheritdoc/>
	internal override Task HoverAsync( double x, double y ) => CallAsync( "Input.dispatchMouseEvent", new { type = "mouseMoved", x, y } );

	/// <inheritdoc/>
	internal override Task InsertTextAsync( string text ) => CallAsync( "Input.insertText", new { text } );

	/// <inheritdoc/>
	internal override async Task PressAsync( BrowserKey key )
	{
		object down = key.Text.Length > 0
			? new { type = "keyDown", key = key.Key, code = key.Code, windowsVirtualKeyCode = key.VirtualKey, nativeVirtualKeyCode = key.VirtualKey, text = key.Text }
			: new { type = "rawKeyDown", key = key.Key, code = key.Code, windowsVirtualKeyCode = key.VirtualKey, nativeVirtualKeyCode = key.VirtualKey };
		await CallAsync( "Input.dispatchKeyEvent", down );
		await CallAsync( "Input.dispatchKeyEvent", new { type = "keyUp", key = key.Key, code = key.Code, windowsVirtualKeyCode = key.VirtualKey, nativeVirtualKeyCode = key.VirtualKey } );
	}

	/// <inheritdoc/>
	internal override async Task<(double Width, double Height)> ReadContentSizeAsync()
	{
		var size = (await CallAsync( "Page.getLayoutMetrics", new { } )).GetProperty( "cssContentSize" );
		return (size.GetProperty( "width" ).GetDouble(), size.GetProperty( "height" ).GetDouble());
	}

	/// <inheritdoc/>
	internal override async Task<byte[]> CaptureAsync( BrowserClip? clip, bool restoresView )
	{
		if ( clip is not { } part )
		{
			var view = await CallAsync( "Page.captureScreenshot", new { format = "png" } );
			return Convert.FromBase64String( view.GetProperty( "data" ).GetString() ?? "" );
		}

		var parameters = new { format = "png", captureBeyondViewport = true, clip = new { x = part.X, y = part.Y, width = part.Width, height = part.Height, scale = part.Scale } };
		if ( !restoresView )
			return Convert.FromBase64String( (await CallAsync( "Page.captureScreenshot", parameters )).GetProperty( "data" ).GetString() ?? "" );

		// captureBeyondViewport resizes the page's view for the shot, and WebView2 can keep that size afterwards: the page then stops matching its
		// panel and no longer scrolls with the wheel. Clearing the override gives the view back to the panel.
		try
		{
			var shot = await CallAsync( "Page.captureScreenshot", parameters );
			return Convert.FromBase64String( shot.GetProperty( "data" ).GetString() ?? "" );
		}
		finally
		{
			await CallAsync( "Emulation.clearDeviceMetricsOverride", new { } );
		}
	}

	/// <inheritdoc/>
	internal override Task<bool> PrintToPdfAsync( string path )
	{
		var settings = _web.Environment.CreatePrintSettings();
		settings.ShouldPrintBackgrounds = true;
		settings.ShouldPrintHeaderAndFooter = false;
		// Use standard print margins (0.5 inches) so content is not cut off and page breaks work properly.
		const double margin = 0.5;
		settings.MarginTop = margin;
		settings.MarginBottom = margin;
		settings.MarginLeft = margin;
		settings.MarginRight = margin;
		return _web.PrintToPdfAsync( path, settings );
	}

	/// <summary>Raises a key that may be a Loom shortcut, and keeps it from the page when Loom takes it.</summary>
	private void UpdateAccelerator( CoreWebView2AcceleratorKeyPressedEventArgs e )
	{
		if ( e.KeyEventKind is not (CoreWebView2KeyEventKind.KeyDown or CoreWebView2KeyEventKind.SystemKeyDown) || BrowserKeys.Map( e.VirtualKey ) is not { } key )
			return;

		var accelerator = new BrowserAccelerator( key, BrowserKeys.ReadModifiers() );
		OnAcceleratorKeyPressed( accelerator );
		if ( accelerator.Handled )
			e.Handled = true;
	}

	/// <summary>Calls a DevTools Protocol method and returns its result.</summary>
	/// <exception cref="InvalidOperationException">The page refused the call or is gone.</exception>
	private async Task<JsonElement> CallAsync( string method, object parameters )
	{
		string response;
		try
		{
			response = await _web.CallDevToolsProtocolMethodAsync( method, JsonSerializer.Serialize( parameters ) );
		}
		catch ( Exception error ) when ( error is COMException or ArgumentException )
		{
			throw new InvalidOperationException( $"The page refused {method}: {error.Message}" );
		}

		using var document = JsonDocument.Parse( response );
		return document.RootElement.Clone();
	}
}
