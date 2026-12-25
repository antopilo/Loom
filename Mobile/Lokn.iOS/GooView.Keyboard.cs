using CoreGraphics;
using Foundation;
using Goo;
using UIKit;

namespace Lokn.iOS;

/// <summary>Hands a hardware keyboard's editing and navigation keys and shortcuts to Goo as key events, as desktop Goo gets them, and reports how much
/// of the view the software keyboard covers.</summary>
internal sealed partial class GooView
{
	/// <summary>Holds the Goo key of each hardware key press handed to Goo, by the press, until it is released.</summary>
	private readonly Dictionary<nint, Key> _pressedKeys = [];

	/// <summary>Holds the keyboard's frame in screen coordinates, or an empty one while it is hidden.</summary>
	private CGRect _keyboardFrame = CGRect.Empty;

	/// <summary>Holds the overlap last reported.</summary>
	private double _keyboardOverlap;

	/// <summary>Observes the keyboard's frame changes; null once the view closed.</summary>
	private NSObject? _keyboardFrameObserver;

	/// <summary>Observes the keyboard hiding; null once the view closed.</summary>
	private NSObject? _keyboardHideObserver;

	/// <summary>Raised on the main thread as the keyboard starts to show, move or hide, with how much of the view's bottom it covers in Goo's units, 0 when
	/// hidden. The safe area's bottom inset lies within it.</summary>
	public event Action<double>? KeyboardOverlapChanged;

	/// <summary>Hands Goo the pressed keys it acts on; the rest, and every key while an input method composes, go on to UIKit, which types them.</summary>
	/// <param name="presses">The presses.</param>
	/// <param name="evt">The event.</param>
	public override void PressesBegan( NSSet<UIPress> presses, UIPressesEvent evt )
	{
		var passed = new List<UIPress>();
		foreach ( var press in presses.ToArray() )
		{
			if ( !PressKey( press ) )
				passed.Add( press );
		}
		if ( passed.Count > 0 )
			base.PressesBegan( new NSSet<UIPress>( passed.ToArray() ), evt );
	}

	/// <summary>Releases in Goo the keys it was handed; the rest go on to UIKit.</summary>
	/// <param name="presses">The presses.</param>
	/// <param name="evt">The event.</param>
	public override void PressesEnded( NSSet<UIPress> presses, UIPressesEvent evt ) => ReleasePresses( presses, evt, false );

	/// <summary>Releases in Goo the keys it was handed, as the system takes the keyboard over; the rest go on to UIKit.</summary>
	/// <param name="presses">The presses.</param>
	/// <param name="evt">The event.</param>
	public override void PressesCancelled( NSSet<UIPress> presses, UIPressesEvent evt ) => ReleasePresses( presses, evt, true );

	/// <summary>Starts observing the keyboard's frame.</summary>
	private void ObserveKeyboard()
	{
		_keyboardFrameObserver = UIKeyboard.Notifications.ObserveWillChangeFrame( ( _, args ) =>
		{
			_keyboardFrame = args.FrameEnd;
			UpdateKeyboardOverlap();
		} );
		_keyboardHideObserver = UIKeyboard.Notifications.ObserveWillHide( ( _, _ ) =>
		{
			_keyboardFrame = CGRect.Empty;
			UpdateKeyboardOverlap();
		} );
	}

	/// <summary>Stops observing the keyboard.</summary>
	private void StopObservingKeyboard()
	{
		_keyboardFrameObserver?.Dispose();
		_keyboardHideObserver?.Dispose();
		_keyboardFrameObserver = null;
		_keyboardHideObserver = null;
	}

	/// <summary>Reports how many points of the view's bottom the keyboard covers, when that changed.</summary>
	private void UpdateKeyboardOverlap()
	{
		var overlap = 0.0;
		if ( Window is { } window && !_keyboardFrame.IsEmpty )
		{
			var frame = ConvertRectFromCoordinateSpace( _keyboardFrame, window.Screen.CoordinateSpace );
			var covered = CGRect.Intersect( Bounds, frame );
			if ( !covered.IsEmpty )
				overlap = Bounds.Bottom - covered.Top;
		}
		if ( overlap == _keyboardOverlap )
			return;

		_keyboardOverlap = overlap;
		KeyboardOverlapChanged?.Invoke( overlap / Zoom );
	}

	/// <summary>Hands Goo one pressed key when it acts on it: editing and navigation keys, and any key with Control or Command. Modifier keys reach
	/// Goo and UIKit both. While an input method composes, every key is its own.</summary>
	/// <param name="press">The press.</param>
	/// <returns>Whether Goo took the press, so UIKit must not type it.</returns>
	private bool PressKey( UIPress press )
	{
		if ( _isClosed || press.Key is not { } uiKey || Editor is { CompositionStart: >= 0 } )
			return false;

		var key = MapKey( uiKey.KeyCode );
		var modifiers = MapModifiers( uiKey.ModifierFlags );
		var isModifier = key is Key.ShiftLeft or Key.ShiftRight or Key.ControlLeft or Key.ControlRight or Key.AltLeft or Key.AltRight
			or Key.SuperLeft or Key.SuperRight;
		var isShortcut = modifiers.Ctrl || modifiers.Super;
		if ( key == Key.Unknown || !(isModifier || isShortcut || IsEditingKey( key )) )
			return false;

		_pressedKeys[press.Handle] = key;
		GooWindow.PlatformInput.KeyPress( key, modifiers );
		return !isModifier;
	}

	/// <summary>Releases in Goo the presses it was handed, and passes the rest on to UIKit.</summary>
	/// <param name="presses">The presses.</param>
	/// <param name="evt">The event.</param>
	/// <param name="isCancelled">Whether the system cancelled them.</param>
	private void ReleasePresses( NSSet<UIPress> presses, UIPressesEvent evt, bool isCancelled )
	{
		var passed = new List<UIPress>();
		foreach ( var press in presses.ToArray() )
		{
			if ( !_pressedKeys.Remove( press.Handle, out var key ) )
			{
				passed.Add( press );
				continue;
			}
			if ( !_isClosed )
				GooWindow.PlatformInput.KeyRelease( key, press.Key is { } uiKey ? MapModifiers( uiKey.ModifierFlags ) : default );
			if ( key is Key.ShiftLeft or Key.ShiftRight or Key.ControlLeft or Key.ControlRight or Key.AltLeft or Key.AltRight or Key.SuperLeft
				or Key.SuperRight )
				passed.Add( press );
		}
		if ( passed.Count == 0 )
			return;

		var rest = new NSSet<UIPress>( passed.ToArray() );
		if ( isCancelled )
			base.PressesCancelled( rest, evt );
		else
			base.PressesEnded( rest, evt );
	}

	/// <summary>Releases in Goo every key still held, as the view gives up the keyboard.</summary>
	private void ReleaseKeys()
	{
		if ( !_isClosed )
		{
			foreach ( var key in _pressedKeys.Values )
				GooWindow.PlatformInput.KeyRelease( key );
		}
		_pressedKeys.Clear();
	}

	/// <summary>Reports whether a key edits or moves through text, rather than typing a character.</summary>
	/// <param name="key">The key.</param>
	private static bool IsEditingKey( Key key ) => key is Key.Enter or Key.KeypadEnter or Key.Escape or Key.Tab or Key.Backspace or Key.Delete
		or Key.Insert or Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown
		|| key is >= Key.F1 and <= Key.F24;

	/// <summary>Maps UIKit's modifier flags to Goo's. Command is the primary modifier on Apple keyboards, so it becomes Goo's primary one, which is
	/// Super under Goo's Mac shortcuts and Ctrl otherwise.</summary>
	/// <param name="flags">The flags.</param>
	private static KeyModifiers MapModifiers( UIKeyModifierFlags flags )
	{
		var command = flags.HasFlag( UIKeyModifierFlags.Command );
		var commandIsSuper = KeyModifiers.Primary.Super;
		return new KeyModifiers
		{
			Shift = flags.HasFlag( UIKeyModifierFlags.Shift ),
			Alt = flags.HasFlag( UIKeyModifierFlags.Alternate ),
			Ctrl = flags.HasFlag( UIKeyModifierFlags.Control ) || (command && !commandIsSuper),
			Super = command && commandIsSuper,
		};
	}

	/// <summary>Maps a USB HID keyboard usage to Goo's key.</summary>
	/// <param name="usage">The usage.</param>
	private static Key MapKey( UIKeyboardHidUsage usage )
	{
		var code = (int)usage;
		// Letters, the digits row and the function keys are contiguous in both, in the same order, except that HID puts 0 after 9.
		if ( usage is >= UIKeyboardHidUsage.KeyboardA and <= UIKeyboardHidUsage.KeyboardZ )
			return Key.A + (code - (int)UIKeyboardHidUsage.KeyboardA);
		if ( usage is >= UIKeyboardHidUsage.Keyboard1 and <= UIKeyboardHidUsage.Keyboard9 )
			return Key.Number1 + (code - (int)UIKeyboardHidUsage.Keyboard1);
		if ( usage is >= UIKeyboardHidUsage.KeyboardF1 and <= UIKeyboardHidUsage.KeyboardF12 )
			return Key.F1 + (code - (int)UIKeyboardHidUsage.KeyboardF1);
		if ( usage is >= UIKeyboardHidUsage.KeyboardF13 and <= UIKeyboardHidUsage.KeyboardF24 )
			return Key.F13 + (code - (int)UIKeyboardHidUsage.KeyboardF13);
		if ( usage is >= UIKeyboardHidUsage.Keypad1 and <= UIKeyboardHidUsage.Keypad9 )
			return Key.Keypad1 + (code - (int)UIKeyboardHidUsage.Keypad1);

		return usage switch
		{
			UIKeyboardHidUsage.Keyboard0 => Key.Number0,
			UIKeyboardHidUsage.Keypad0 => Key.Keypad0,
			UIKeyboardHidUsage.KeyboardReturnOrEnter => Key.Enter,
			UIKeyboardHidUsage.KeypadEnter => Key.KeypadEnter,
			UIKeyboardHidUsage.KeyboardEscape => Key.Escape,
			UIKeyboardHidUsage.KeyboardDeleteOrBackspace => Key.Backspace,
			UIKeyboardHidUsage.KeyboardDeleteForward => Key.Delete,
			UIKeyboardHidUsage.KeyboardTab => Key.Tab,
			UIKeyboardHidUsage.KeyboardSpacebar => Key.Space,
			UIKeyboardHidUsage.KeyboardHyphen => Key.Minus,
			UIKeyboardHidUsage.KeyboardEqualSign => Key.Equal,
			UIKeyboardHidUsage.KeyboardOpenBracket => Key.LeftBracket,
			UIKeyboardHidUsage.KeyboardCloseBracket => Key.RightBracket,
			UIKeyboardHidUsage.KeyboardBackslash => Key.BackSlash,
			UIKeyboardHidUsage.KeyboardSemicolon => Key.Semicolon,
			UIKeyboardHidUsage.KeyboardQuote => Key.Apostrophe,
			UIKeyboardHidUsage.KeyboardGraveAccentAndTilde => Key.GraveAccent,
			UIKeyboardHidUsage.KeyboardComma => Key.Comma,
			UIKeyboardHidUsage.KeyboardPeriod => Key.Period,
			UIKeyboardHidUsage.KeyboardSlash => Key.Slash,
			UIKeyboardHidUsage.KeyboardCapsLock => Key.CapsLock,
			UIKeyboardHidUsage.KeyboardInsert => Key.Insert,
			UIKeyboardHidUsage.KeyboardHome => Key.Home,
			UIKeyboardHidUsage.KeyboardEnd => Key.End,
			UIKeyboardHidUsage.KeyboardPageUp => Key.PageUp,
			UIKeyboardHidUsage.KeyboardPageDown => Key.PageDown,
			UIKeyboardHidUsage.KeyboardRightArrow => Key.Right,
			UIKeyboardHidUsage.KeyboardLeftArrow => Key.Left,
			UIKeyboardHidUsage.KeyboardDownArrow => Key.Down,
			UIKeyboardHidUsage.KeyboardUpArrow => Key.Up,
			UIKeyboardHidUsage.KeypadPeriod => Key.KeypadDecimal,
			UIKeyboardHidUsage.KeypadSlash => Key.KeypadDivide,
			UIKeyboardHidUsage.KeypadAsterisk => Key.KeypadMultiply,
			UIKeyboardHidUsage.KeypadHyphen => Key.KeypadSubtract,
			UIKeyboardHidUsage.KeypadPlus => Key.KeypadAdd,
			UIKeyboardHidUsage.KeypadEqualSign => Key.KeypadEqual,
			UIKeyboardHidUsage.KeyboardLeftShift => Key.ShiftLeft,
			UIKeyboardHidUsage.KeyboardRightShift => Key.ShiftRight,
			UIKeyboardHidUsage.KeyboardLeftControl => Key.ControlLeft,
			UIKeyboardHidUsage.KeyboardRightControl => Key.ControlRight,
			UIKeyboardHidUsage.KeyboardLeftAlt => Key.AltLeft,
			UIKeyboardHidUsage.KeyboardRightAlt => Key.AltRight,
			UIKeyboardHidUsage.KeyboardLeftGui => Key.SuperLeft,
			UIKeyboardHidUsage.KeyboardRightGui => Key.SuperRight,
			_ => Key.Unknown,
		};
	}
}
