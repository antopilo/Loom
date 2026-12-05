using Goo;
using Lokn.Core;

namespace Lokn.Modules.Remote;

/// <summary>Turns pointer, wheel and key input on the frame surface into <see cref="StreamInput"/> events in frame pixels.</summary>
public sealed partial class StreamContent
{
	/// <summary>Defines the Windows wheel units of one notch.</summary>
	private const int WheelNotch = 120;

	/// <summary>Defines the virtual key of the left Windows key, which macOS hosts read as the left Command key.</summary>
	private const int VirtualLeftWindows = 0x5B;

	/// <summary>Defines the virtual key of the right Windows key, which macOS hosts read as the right Command key.</summary>
	private const int VirtualRightWindows = 0x5C;

	/// <summary>Defines the virtual key of the left Ctrl key.</summary>
	private const int VirtualLeftControl = 0xA2;

	/// <summary>Defines the virtual key of the right Ctrl key.</summary>
	private const int VirtualRightControl = 0xA3;

	/// <summary>Holds the keys pressed through the panel and not yet released, by this PC's virtual key, with the virtual key the host was sent for each,
	/// so they are released as sent when focus leaves.</summary>
	private readonly Dictionary<int, int> _heldKeys = [];

	/// <summary>Stores where the frame was last drawn, or null when no frame is on screen.</summary>
	private FrameFit? _fit;

	/// <summary>Stores the last frame point a move reported, so moves go out once per frame pixel.</summary>
	private (int X, int Y) _lastMove = (-1, -1);

	/// <summary>Accumulates fractional wheel movement from precise touchpads, in wheel units.</summary>
	private double _wheel;

	/// <summary>Tracks whether a pointer button is held on the surface, so its release reaches the window even outside the frame.</summary>
	private bool _isPressed;

	/// <summary>Tracks whether the frame surface has keyboard focus.</summary>
	private bool _isFocused;

	/// <summary>Stores the host's message about refused input, empty while input goes through, with the stream it came during, so a new stream starts
	/// without it.</summary>
	private (int Generation, string Message) _inputRefusal = (0, "");

	/// <summary>Claims every key while the surface is focused and may control the host, so keys such as Ctrl+W reach the streamed window; the chords of
	/// this PC's primary modifier with Shift stay with the application, and on Windows the Windows-key chords with the system. A Mac streaming a Windows
	/// host sends Command as Ctrl (<see cref="ComputeHostKey"/>), so its Command chords go to the host as Windows' own Ctrl chords do, all but
	/// Command+Shift.</summary>
	public override bool ClaimsKey( Key key, KeyModifiers modifiers ) => _isFocused && _streaming is not null && _source.CanControl
		&& (OperatingSystem.IsMacOS() && _context.Host.Platform == HostPlatform.Windows
			? !(modifiers.Super && modifiers.Shift)
			: !(modifiers.Ctrl && modifiers.Shift) && !modifiers.Super);

	/// <summary>Tracks focus and releases held keys when it leaves, so none stays down on the host.</summary>
	private void UpdateFocus( bool isFocused )
	{
		_isFocused = isFocused;
		if ( !isFocused )
			ReleaseKeys();
	}

	/// <summary>Sends a key press or release as the host's virtual key for it (<see cref="ComputeHostKey"/>).</summary>
	/// <remarks>A key goes up as it went down, so a host that changed its system meanwhile is still sent the release of what it got.</remarks>
	private void UpdateKey( KeyEvent e, bool isDown )
	{
		if ( e.IsComposing || !CanSend() || ComputeVirtualKey( e.Key ) is not (> 0 and var virtualKey) )
			return;

		e.PreventDefault();
		e.StopPropagation();
		if ( isDown )
		{
			var hostKey = ComputeHostKey( virtualKey, HostPlatforms.Current, _context.Host.Platform );
			_heldKeys[virtualKey] = hostKey;
			_source.Input( new( StreamInput.Key, Vk: hostKey, IsDown: true ) );
			return;
		}

		if ( !_heldKeys.Remove( virtualKey, out var sent ) )
			return;

		// macOS delivers no release of a key let go while Command is down, so the keys of a Command chord sent as Ctrl go up with Command, not stay
		// held on the host.
		if ( OperatingSystem.IsMacOS() && virtualKey is VirtualLeftWindows or VirtualRightWindows && sent != virtualKey )
		{
			foreach ( var (held, heldSent) in _heldKeys.Where( entry => !IsModifier( entry.Key ) ).ToArray() )
			{
				_heldKeys.Remove( held );
				SendRelease( heldSent );
			}
		}
		SendRelease( sent );
	}

	/// <summary>Sends the release of a host key unless another key still held was sent as the same one, such as Ctrl while Command sent as Ctrl is
	/// down.</summary>
	private void SendRelease( int hostKey )
	{
		if ( !_heldKeys.ContainsValue( hostKey ) )
			_source.Input( new( StreamInput.Key, Vk: hostKey, IsDown: false ) );
	}

	/// <summary>Focuses the surface, then moves the host pointer to the press and presses the button.</summary>
	private void UpdatePointerDown( PointerEvent e )
	{
		_surface.Focus();
		if ( !CanSend() || ComputeButton( e.Button ) is not { } button || MapPoint( e.Position, clamp: false ) is not { } point )
			return;

		e.Capture();
		_isPressed = true;
		SendMove( point );
		_source.Input( new( StreamInput.Down, point.X, point.Y, Button: button ) );
	}

	/// <summary>Moves the host pointer, once per frame pixel; while a button is held, past the frame's edge too.</summary>
	private void UpdatePointerMove( PointerEvent e )
	{
		if ( CanSend() && MapPoint( e.Position, clamp: _isPressed ) is { } point )
			SendMove( point );
	}

	/// <summary>Releases the button at the pointer, at the nearest frame edge when outside.</summary>
	private void UpdatePointerUp( PointerEvent e )
	{
		if ( !_isPressed )
			return;

		_isPressed = false;
		e.ReleaseCapture();
		if ( CanSend() && ComputeButton( e.Button ) is { } button && MapPoint( e.Position, clamp: true ) is { } point )
			_source.Input( new( StreamInput.Up, point.X, point.Y, Button: button ) );
	}

	/// <summary>Turns the host wheel at the pointer, in whole wheel units.</summary>
	private void UpdateWheel( WheelEvent e )
	{
		if ( !CanSend() || MapPoint( e.Position, clamp: false ) is not { } point )
			return;

		e.StopPropagation();
		_wheel += e.Delta.Y * WheelNotch;
		var delta = (int)Math.Truncate( _wheel );
		_wheel -= delta;
		if ( delta != 0 )
			_source.Input( new( StreamInput.Wheel, point.X, point.Y, Delta: delta ) );
	}

	/// <summary>Sends a move unless the pointer is still on the frame pixel last reported.</summary>
	private void SendMove( (double X, double Y) point )
	{
		var pixel = ((int)point.X, (int)point.Y);
		if ( pixel == _lastMove )
			return;

		_lastMove = pixel;
		_source.Input( new( StreamInput.Move, point.X, point.Y ) );
	}

	/// <summary>Maps a surface point to frame pixels, or null when no frame is on screen or the point is outside it and not clamped.</summary>
	private (double X, double Y)? MapPoint( Point position, bool clamp ) =>
		_fit is { } fit && _frame is { } frame ? fit.ComputeFramePoint( position.X, position.Y, frame.Width, frame.Height, clamp ) : null;

	/// <summary>Reports whether input may go to the host: a frame is streaming and the source has the control scope.</summary>
	private bool CanSend() => _streaming is not null && _source.CanControl;

	/// <summary>Shows or clears the host's message about refused input, for the stream that runs when it arrives; the source raises it only on change,
	/// so a burst of refused clicks or keys rebuilds the panel once.</summary>
	private void QueueInputRefusal( string? message ) => _context.Post( () =>
	{
		var refusal = (_generation, message ?? "");
		if ( refusal == _inputRefusal )
			return;

		_inputRefusal = refusal;
		UpdateVersion();
	} );

	/// <summary>Builds the line under the toolbar that says why the host drops the panel's clicks and keys, such as a Mac host without the Accessibility
	/// permission, while it does; input keeps going out, and the line leaves once one goes through or another stream starts.</summary>
	private IEnumerable<Blob> BuildInputRefusal( Theme theme )
	{
		if ( _inputRefusal.Generation == _generation && _inputRefusal.Message.Length > 0 )
			yield return new Text { Content = _inputRefusal.Message, Color = theme.Error, FontSize = ViewStyle.SmallSize, Selectable = true, Padding = new Edges( 0, theme.Spacing ), };
	}

	/// <summary>Releases every key pressed through the panel, each host key once.</summary>
	private void ReleaseKeys()
	{
		if ( _streaming is not null && _source.CanControl )
		{
			foreach ( var key in _heldKeys.Values.Distinct() )
				_source.Input( new( StreamInput.Key, Vk: key, IsDown: false ) );
		}

		_heldKeys.Clear();
	}

	/// <summary>Computes the virtual key the host is sent for a key of this PC, so a shortcut means there what it means here: a Mac's Command keys go
	/// to a Windows host as Ctrl, never as the Windows key; a Windows PC's Ctrl keys go to a Mac host as Command, and its Windows keys as Control. Other
	/// keys, and every key between PCs of one system, go as they are.</summary>
	/// <param name="virtualKey">The key's Windows virtual key on this PC (<see cref="ComputeVirtualKey"/>).</param>
	/// <param name="viewer">This PC's system.</param>
	/// <param name="host">The streaming host's system.</param>
	public static int ComputeHostKey( int virtualKey, HostPlatform viewer, HostPlatform host ) => (viewer, host) switch
	{
		(HostPlatform.MacOS, HostPlatform.Windows) => virtualKey switch
		{
			VirtualLeftWindows => VirtualLeftControl,
			VirtualRightWindows => VirtualRightControl,
			_ => virtualKey,
		},
		(HostPlatform.Windows, HostPlatform.MacOS) => virtualKey switch
		{
			VirtualLeftControl => VirtualLeftWindows,
			VirtualRightControl => VirtualRightWindows,
			VirtualLeftWindows => VirtualLeftControl,
			VirtualRightWindows => VirtualRightControl,
			_ => virtualKey,
		},
		_ => virtualKey,
	};

	/// <summary>Reports whether a virtual key is a modifier: Shift, Ctrl, Alt or a Windows key, either side or neither.</summary>
	private static bool IsModifier( int virtualKey ) => virtualKey is 0x10 or 0x11 or 0x12 or VirtualLeftWindows or VirtualRightWindows or >= 0xA0 and <= 0xA5;

	/// <summary>Computes the DOM button number <see cref="StreamInput.Button"/> uses, or null for no button.</summary>
	internal static int? ComputeButton( PointerButton button ) => button switch
	{
		PointerButton.Primary => 0,
		PointerButton.Middle => 1,
		PointerButton.Secondary => 2,
		PointerButton.Back => 3,
		PointerButton.Forward => 4,
		_ => null,
	};

	/// <summary>Computes the Windows virtual-key code of a Goo key, or 0 for a key Windows has no code for.</summary>
	public static int ComputeVirtualKey( Key key ) => key switch
	{
		>= Key.A and <= Key.Z => 0x41 + (key - Key.A),
		>= Key.Number0 and <= Key.Number9 => 0x30 + (key - Key.Number0),
		>= Key.F1 and <= Key.F24 => 0x70 + (key - Key.F1),
		>= Key.Keypad0 and <= Key.Keypad9 => 0x60 + (key - Key.Keypad0),
		Key.Space => 0x20,
		Key.Apostrophe => 0xDE,
		Key.Comma => 0xBC,
		Key.Minus => 0xBD,
		Key.Period => 0xBE,
		Key.Slash => 0xBF,
		Key.Semicolon => 0xBA,
		Key.Equal => 0xBB,
		Key.LeftBracket => 0xDB,
		Key.BackSlash => 0xDC,
		Key.RightBracket => 0xDD,
		Key.GraveAccent => 0xC0,
		Key.World1 => 0xE2,
		Key.Escape => 0x1B,
		Key.Enter or Key.KeypadEnter => 0x0D,
		Key.Tab => 0x09,
		Key.Backspace => 0x08,
		Key.Insert => 0x2D,
		Key.Delete => 0x2E,
		Key.Right => 0x27,
		Key.Left => 0x25,
		Key.Down => 0x28,
		Key.Up => 0x26,
		Key.PageUp => 0x21,
		Key.PageDown => 0x22,
		Key.Home => 0x24,
		Key.End => 0x23,
		Key.CapsLock => 0x14,
		Key.ScrollLock => 0x91,
		Key.NumLock => 0x90,
		Key.PrintScreen => 0x2C,
		Key.Pause => 0x13,
		Key.KeypadDecimal => 0x6E,
		Key.KeypadDivide => 0x6F,
		Key.KeypadMultiply => 0x6A,
		Key.KeypadSubtract => 0x6D,
		Key.KeypadAdd => 0x6B,
		Key.ShiftLeft => 0xA0,
		Key.ShiftRight => 0xA1,
		Key.ControlLeft => 0xA2,
		Key.ControlRight => 0xA3,
		Key.AltLeft => 0xA4,
		Key.AltRight => 0xA5,
		Key.SuperLeft => 0x5B,
		Key.SuperRight => 0x5C,
		Key.Menu => 0x5D,
		_ => 0,
	};
}
