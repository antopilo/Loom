using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Sends <see cref="StreamInput"/> events to a macOS window or screen as real pointer and keyboard input with Core Graphics events, bringing the
/// window's app to the front and the window above its others before presses, releases, wheel turns and keys, as <see cref="InputInjector"/> does on Windows.</summary>
/// <remarks>
/// Frame pixels map to the window's frame in points, the coordinates events use. Keys arrive as Windows virtual-key codes, which map to Mac key codes by
/// their place on the keyboard; the Windows key is Command. macOS lets only a process the user trusts in Accessibility post input or raise another app's
/// window (<see cref="EnsureControl"/>): until then input is dropped, a stream's viewer is told why (<see cref="InputInjector.DescribeRefusal"/>), and
/// macOS is asked once to prompt. One pointer and one keyboard serve the process,
/// so the held buttons and modifiers are the process's.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal static class MacInput
{
	/// <summary>Defines the message when Loom may not send input.</summary>
	internal const string ControlDenied = "macOS does not let Loom click and type in other apps yet. Allow Loom in System Settings › Privacy & Security › Accessibility, then try again.";

	/// <summary>Defines the accessibility framework.</summary>
	private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

	/// <summary>Defines Core Graphics.</summary>
	private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

	/// <summary>Defines <c>kCGHIDEventTap</c>.</summary>
	private const uint HidTap = 0;

	/// <summary>Defines <c>kCGMouseEventClickState</c>.</summary>
	private const uint ClickStateField = 1;

	/// <summary>Defines <c>kCGScrollEventUnitLine</c>.</summary>
	private const uint LineUnit = 1;

	/// <summary>Defines <c>kCGEventMouseMoved</c>.</summary>
	private const uint MouseMoved = 5;

	/// <summary>Defines <c>kVK_Return</c>.</summary>
	private const ushort ReturnKey = 0x24;

	/// <summary>Defines the Windows virtual key of Enter.</summary>
	private const int EnterKey = 0x0D;

	/// <summary>Defines how long two presses may be apart to count as a double-click, in milliseconds.</summary>
	private const long DoubleClickMilliseconds = 500;

	/// <summary>Defines <c>kAXValueCGPointType</c>.</summary>
	private const int PointValue = 1;

	/// <summary>Defines <c>kAXValueCGSizeType</c>.</summary>
	private const int SizeValue = 2;

	/// <summary>Maps Windows virtual keys to Mac key codes (<c>kVK_*</c>) by their place on a US keyboard.</summary>
	private static readonly Dictionary<int, ushort> Keys = BuildKeys();

	/// <summary>Maps the Windows virtual keys of modifiers to their event flag: Shift, Control, Option (Alt) and Command (the Windows key).</summary>
	private static readonly Dictionary<int, ulong> ModifierFlags = new()
	{
		[0x10] = 0x20000, [0xA0] = 0x20000, [0xA1] = 0x20000,
		[0x11] = 0x40000, [0xA2] = 0x40000, [0xA3] = 0x40000,
		[0x12] = 0x80000, [0xA4] = 0x80000, [0xA5] = 0x80000,
		[0x5B] = 0x100000, [0x5C] = 0x100000,
	};

	/// <summary>Serializes input, whose state is the process's.</summary>
	private static readonly Lock Gate = new();

	/// <summary>Stores the modifier keys held down, by virtual key.</summary>
	private static readonly HashSet<int> HeldModifiers = [];

	/// <summary>Stores the pointer buttons held down, by DOM number.</summary>
	private static readonly HashSet<int> HeldButtons = [];

	/// <summary>Stores the last press: its button, place and time, for double-clicks.</summary>
	private static (int Button, MacPoint Point, long Time, int Count) _lastPress = (-1, default, 0, 0);

	/// <summary>Stores whether macOS was asked to prompt for Accessibility in this process.</summary>
	private static bool _isPrompted;

	/// <summary>Gets whether the user lets Loom control this Mac: the Accessibility permission.</summary>
	internal static bool CanControl => IsProcessTrusted();

	/// <summary>Refuses input macOS would drop, asking it to prompt the user once.</summary>
	/// <exception cref="InvalidOperationException">Loom lacks the Accessibility permission.</exception>
	internal static void EnsureControl()
	{
		if ( CanControl )
			return;

		Prompt();
		throw new InvalidOperationException( ControlDenied );
	}

	/// <summary>Sends one event in pixels of a frame of a size to a window, or to a screen by its negative id.</summary>
	/// <returns><see cref="InputOutcome.Denied"/> when Loom may not send input, <see cref="InputOutcome.Background"/> when the window's app did not come
	/// to the front, <see cref="InputOutcome.Dropped"/> when the window or screen is gone or the frame size or the event is unknown.</returns>
	internal static InputOutcome Send( long source, StreamInput input, int frameWidth, int frameHeight )
	{
		if ( !CanControl )
		{
			Prompt();
			return InputOutcome.Denied;
		}
		if ( FindTarget( source ) is not { } target )
			return InputOutcome.Dropped;

		lock ( Gate )
		{
			// Hovering needs no focus; raising the window on every move would also pull it over whatever the user looks at.
			if ( input.Kind != StreamInput.Move && target.ProcessId != 0 && !Raise( target ) )
				return InputOutcome.Background;

			if ( input.Kind == StreamInput.Key )
				return SendKey( input.Vk, input.IsDown ) ? InputOutcome.Sent : InputOutcome.Dropped;

			if ( frameWidth <= 0 || frameHeight <= 0 )
				return InputOutcome.Dropped;
			var point = MapPoint( target.Bounds, input.X, input.Y, frameWidth, frameHeight );
			var isSent = input.Kind switch
			{
				StreamInput.Move => HeldButtons.Count == 0 ? PostMouse( MouseMoved, point, 0, 0 )
					: PostMouse( DragType( HeldButtons.First() ), point, ComputeButton( HeldButtons.First(), true )!.Value.Number, 0 ),
				StreamInput.Down or StreamInput.Up => SendButton( input.Button, input.Kind == StreamInput.Down, point ),
				StreamInput.Wheel => SendWheel( input.Delta, point ),
				_ => false,
			};
			return isSent ? InputOutcome.Sent : InputOutcome.Dropped;
		}
	}

	/// <summary>Types text where the window's focus is, as Unicode characters independent of the keyboard layout; a line break presses Return.</summary>
	/// <returns>False when the window or screen is gone, Loom may not send input, or the window's app did not come to the front.</returns>
	internal static unsafe bool SendText( long source, string text )
	{
		if ( !CanControl )
		{
			Prompt();
			return false;
		}
		if ( FindTarget( source ) is not { } target )
			return false;

		lock ( Gate )
		{
			if ( target.ProcessId != 0 && !Raise( target ) )
				return false;

			var isSent = true;
			var index = 0;
			while ( index < text.Length )
			{
				var length = char.IsHighSurrogate( text[index] ) && index + 1 < text.Length ? 2 : 1;
				var unit = text.AsSpan( index, length );
				index += length;
				if ( unit[0] == '\r' )
					continue;
				foreach ( var isDown in (bool[])[true, false] )
				{
					var key = CreateKeyboardEvent( 0, unit[0] == '\n' ? ReturnKey : (ushort)0, isDown );
					if ( key == 0 )
						return false;
					if ( unit[0] != '\n' )
					{
						fixed ( char* characters = unit )
							KeyboardSetUnicodeString( key, (nuint)unit.Length, characters );
					}
					isSent &= Post( key );
				}
			}
			return isSent;
		}
	}

	/// <summary>Moves the real pointer to a point in frame pixels along a smooth eased path, as on Windows, so the user can follow where an agent goes.</summary>
	/// <returns>False when the point cannot be mapped to the screen or Loom may not send input.</returns>
	internal static async Task<bool> GlideAsync( long source, double x, double y, int frameWidth, int frameHeight, CancellationToken cancellation )
	{
		if ( !CanControl || frameWidth <= 0 || frameHeight <= 0 || FindTarget( source ) is not { } target )
			return false;

		var end = MapPoint( target.Bounds, x, y, frameWidth, frameHeight );
		var start = ReadPointer();
		var distance = Math.Sqrt( Math.Pow( end.X - start.X, 2 ) + Math.Pow( end.Y - start.Y, 2 ) );
		if ( distance < 2 )
			return true;

		var duration = Math.Clamp( 180 + distance * 0.35, 180, 520 );
		var clock = System.Diagnostics.Stopwatch.StartNew();
		double nx = -(end.Y - start.Y) / distance, ny = (end.X - start.X) / distance, bow = Math.Min( 40, distance * 0.08 );
		while ( true )
		{
			var t = Math.Min( 1, clock.Elapsed.TotalMilliseconds / duration );
			var eased = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow( -2 * t + 2, 3 ) / 2;
			var arc = Math.Sin( Math.PI * eased ) * bow;
			lock ( Gate )
				_ = PostMouse( MouseMoved, new() { X = start.X + (end.X - start.X) * eased + nx * arc, Y = start.Y + (end.Y - start.Y) * eased + ny * arc }, 0, 0 );
			if ( t >= 1 )
				return true;

			await Task.Delay( 8, cancellation ).ConfigureAwait( false );
		}
	}

	/// <summary>Gets the Mac key code of a Windows virtual key, or null for one without a counterpart.</summary>
	internal static ushort? MapKey( int virtualKey ) => Keys.TryGetValue( virtualKey, out var code ) ? code : null;

	/// <summary>Maps a point in frame pixels to a point in screen points, clamped inside the target.</summary>
	internal static MacPoint MapPoint( MacRect bounds, double x, double y, int frameWidth, int frameHeight ) => new()
	{
		X = bounds.X + Math.Clamp( x * bounds.Width / Math.Max( 1, frameWidth ), 0, Math.Max( 0, bounds.Width - 1 ) ),
		Y = bounds.Y + Math.Clamp( y * bounds.Height / Math.Max( 1, frameHeight ), 0, Math.Max( 0, bounds.Height - 1 ) ),
	};

	/// <summary>Finds what input goes to: a window's owner and frame, or a screen's bounds with no owner.</summary>
	private static (int ProcessId, uint Window, MacRect Bounds, string Name)? FindTarget( long source )
	{
		if ( ScreenCatalog.IsScreen( source ) )
		{
			var screens = MacDesktop.ListScreens();
			var index = (int)(-source - 1);
			return index < screens.Count ? (0, 0, screens[index].Bounds, "") : null;
		}
		return MacDesktop.FindWindow( source ) is { } window ? (window.ProcessId, window.Id, window.Bounds, window.Name) : null;
	}

	/// <summary>Brings a window's app to the front and the window above the app's others, then reports whether the app has the keyboard focus.</summary>
	private static bool Raise( (int ProcessId, uint Window, MacRect Bounds, string Name) target )
	{
		var app = CreateApplication( target.ProcessId );
		if ( app == 0 )
			return false;
		try
		{
			if ( FindFocusedProcess() != target.ProcessId )
				_ = SetAttribute( app, "AXFrontmost", ReadTrue() );
			if ( FindWindowElement( app, target.Bounds ) is var window && window != 0 )
			{
				_ = PerformAction( window, "AXRaise" );
				MacDesktop.Release( window );
			}
			// The app activates asynchronously; input waits briefly for it rather than landing in the app the user had.
			for ( var attempt = 0; attempt < 20; attempt++ )
			{
				if ( FindFocusedProcess() == target.ProcessId )
					return true;
				Thread.Sleep( 10 );
			}
			return false;
		}
		finally
		{
			MacDesktop.Release( app );
		}
	}

	/// <summary>Finds an app's window whose frame matches the window server's, or 0; the caller releases it.</summary>
	private static unsafe nint FindWindowElement( nint app, MacRect bounds )
	{
		var windows = CopyAttribute( app, "AXWindows" );
		if ( windows == 0 )
			return 0;
		try
		{
			var count = MacDesktop.ArrayGetCount( windows );
			for ( nint index = 0; index < count; index++ )
			{
				var window = MacDesktop.ArrayGetValueAtIndex( windows, index );
				MacPoint position = default;
				MacPoint size = default;
				if ( ReadValue( window, "AXPosition", PointValue, &position ) && ReadValue( window, "AXSize", SizeValue, &size )
					&& Math.Abs( position.X - bounds.X ) < 2 && Math.Abs( position.Y - bounds.Y ) < 2 && Math.Abs( size.X - bounds.Width ) < 2 && Math.Abs( size.Y - bounds.Height ) < 2 )
				{
					Retain( window );
					return window;
				}
			}
			return 0;
		}
		finally
		{
			MacDesktop.Release( windows );
		}
	}

	/// <summary>Reads the process of the app with the keyboard focus, or 0.</summary>
	private static int FindFocusedProcess()
	{
		var system = CreateSystemWide();
		try
		{
			var app = CopyAttribute( system, "AXFocusedApplication" );
			if ( app == 0 )
				return 0;
			try
			{
				return GetProcessId( app, out var id ) == 0 ? id : 0;
			}
			finally
			{
				MacDesktop.Release( app );
			}
		}
		finally
		{
			MacDesktop.Release( system );
		}
	}

	/// <summary>Presses or releases a pointer button, counting a quick second press at the same place as a double-click.</summary>
	private static bool SendButton( int button, bool isDown, MacPoint point )
	{
		if ( ComputeButton( button, isDown ) is not { } kind )
			return false;

		if ( isDown )
		{
			var now = Environment.TickCount64;
			var isRepeat = _lastPress.Button == button && now - _lastPress.Time < DoubleClickMilliseconds
				&& Math.Abs( _lastPress.Point.X - point.X ) < 4 && Math.Abs( _lastPress.Point.Y - point.Y ) < 4;
			_lastPress = (button, point, now, isRepeat ? _lastPress.Count + 1 : 1);
			HeldButtons.Add( button );
		}
		else
			HeldButtons.Remove( button );
		return PostMouse( kind.Type, point, kind.Number, _lastPress.Count );
	}

	/// <summary>Turns the wheel over a point: 120 Windows units, one notch, scroll three lines, positive up.</summary>
	private static bool SendWheel( int delta, MacPoint point )
	{
		if ( delta == 0 )
			return true;
		var lines = (int)Math.Round( delta * 3 / 120.0 );
		var wheel = CreateScrollWheelEvent( 0, LineUnit, 1, lines == 0 ? Math.Sign( delta ) : lines, 0, 0 );
		if ( wheel == 0 )
			return false;
		SetLocation( wheel, point );
		return Post( wheel );
	}

	/// <summary>Presses or releases a key, holding modifiers in the flags of what follows.</summary>
	private static bool SendKey( int virtualKey, bool isDown )
	{
		if ( MapKey( virtualKey ) is not { } code )
			return false;

		if ( ModifierFlags.ContainsKey( virtualKey ) )
		{
			if ( isDown )
				HeldModifiers.Add( virtualKey );
			else
				HeldModifiers.Remove( virtualKey );
		}
		var key = CreateKeyboardEvent( 0, code, isDown );
		return key != 0 && Post( key );
	}

	/// <summary>Posts a pointer event at a point, with its button and click count.</summary>
	private static bool PostMouse( uint type, MacPoint point, int number, int clicks )
	{
		var mouse = CreateMouseEvent( 0, type, point, (uint)number );
		if ( mouse == 0 )
			return false;
		if ( clicks > 0 )
			SetIntegerValueField( mouse, ClickStateField, clicks );
		return Post( mouse );
	}

	/// <summary>Posts an event with the held modifiers, then releases it.</summary>
	private static bool Post( nint value )
	{
		try
		{
			SetFlags( value, HeldModifiers.Aggregate( 0UL, ( flags, key ) => flags | ModifierFlags[key] ) );
			PostEvent( HidTap, value );
			return true;
		}
		finally
		{
			MacDesktop.Release( value );
		}
	}

	/// <summary>Gets the event type and button number of a DOM button press or release, or null for an unknown button.</summary>
	internal static (uint Type, int Number)? ComputeButton( int button, bool isDown ) => button switch
	{
		0 => (isDown ? 1u : 2u, 0),
		2 => (isDown ? 3u : 4u, 1),
		1 => (isDown ? 25u : 26u, 2),
		3 or 4 => (isDown ? 25u : 26u, button),
		_ => null,
	};

	/// <summary>Gets the drag event type of a held DOM button.</summary>
	private static uint DragType( int button ) => button switch
	{
		0 => 6,
		2 => 7,
		_ => 27,
	};

	/// <summary>Reads the pointer's position in screen points.</summary>
	private static MacPoint ReadPointer()
	{
		var current = CreateEvent( 0 );
		try
		{
			return current == 0 ? default : GetLocation( current );
		}
		finally
		{
			MacDesktop.Release( current );
		}
	}

	/// <summary>Asks macOS once to prompt the user to trust Loom in Accessibility.</summary>
	private static unsafe void Prompt()
	{
		if ( _isPrompted )
			return;
		_isPrompted = true;

		var library = NativeLibrary.Load( ApplicationServices );
		var key = Marshal.ReadIntPtr( NativeLibrary.GetExport( library, "kAXTrustedCheckOptionPrompt" ) );
		var value = ReadTrue();
		var foundation = NativeLibrary.Load( MacDesktop.CoreFoundation );
		var options = MacDesktop.DictionaryCreate( 0, &key, &value, 1, NativeLibrary.GetExport( foundation, "kCFTypeDictionaryKeyCallBacks" ),
			NativeLibrary.GetExport( foundation, "kCFTypeDictionaryValueCallBacks" ) );
		try
		{
			_ = IsProcessTrustedWithOptions( options );
		}
		finally
		{
			MacDesktop.Release( options );
		}
	}

	/// <summary>Reads <c>kCFBooleanTrue</c>.</summary>
	private static nint ReadTrue() => Marshal.ReadIntPtr( NativeLibrary.GetExport( NativeLibrary.Load( MacDesktop.CoreFoundation ), "kCFBooleanTrue" ) );

	/// <summary>Copies an accessibility attribute, or returns 0; the caller releases it.</summary>
	private static nint CopyAttribute( nint element, string attribute )
	{
		var name = MacDesktop.CreateString( attribute );
		try
		{
			return CopyAttributeValue( element, name, out var value ) == 0 ? value : 0;
		}
		finally
		{
			MacDesktop.Release( name );
		}
	}

	/// <summary>Sets an accessibility attribute.</summary>
	private static int SetAttribute( nint element, string attribute, nint value )
	{
		var name = MacDesktop.CreateString( attribute );
		try
		{
			return SetAttributeValue( element, name, value );
		}
		finally
		{
			MacDesktop.Release( name );
		}
	}

	/// <summary>Performs an accessibility action.</summary>
	private static int PerformAction( nint element, string action )
	{
		var name = MacDesktop.CreateString( action );
		try
		{
			return PerformActionNative( element, name );
		}
		finally
		{
			MacDesktop.Release( name );
		}
	}

	/// <summary>Reads a point or size attribute.</summary>
	private static unsafe bool ReadValue( nint element, string attribute, int type, MacPoint* value )
	{
		var wrapped = CopyAttribute( element, attribute );
		try
		{
			return wrapped != 0 && ValueGetValue( wrapped, type, value );
		}
		finally
		{
			MacDesktop.Release( wrapped );
		}
	}

	/// <summary>Builds the map of Windows virtual keys to Mac key codes.</summary>
	private static Dictionary<int, ushort> BuildKeys()
	{
		var keys = new Dictionary<int, ushort>
		{
			[0x08] = 0x33, [0x09] = 0x30, [0x0D] = 0x24, [0x10] = 0x38, [0x11] = 0x3B, [0x12] = 0x3A, [0x14] = 0x39, [0x1B] = 0x35, [0x20] = 0x31,
			[0x21] = 0x74, [0x22] = 0x79, [0x23] = 0x77, [0x24] = 0x73, [0x25] = 0x7B, [0x26] = 0x7E, [0x27] = 0x7C, [0x28] = 0x7D, [0x2D] = 0x72, [0x2E] = 0x75,
			[0x5B] = 0x37, [0x5C] = 0x36, [0x6A] = 0x43, [0x6B] = 0x45, [0x6D] = 0x4E, [0x6E] = 0x41, [0x6F] = 0x4B,
			[0xA0] = 0x38, [0xA1] = 0x3C, [0xA2] = 0x3B, [0xA3] = 0x3E, [0xA4] = 0x3A, [0xA5] = 0x3D,
			[0xBA] = 0x29, [0xBB] = 0x18, [0xBC] = 0x2B, [0xBD] = 0x1B, [0xBE] = 0x2F, [0xBF] = 0x2C, [0xC0] = 0x32, [0xDB] = 0x21, [0xDC] = 0x2A, [0xDD] = 0x1E, [0xDE] = 0x27,
		};
		ReadOnlySpan<ushort> letters = [0x00, 0x0B, 0x08, 0x02, 0x0E, 0x03, 0x05, 0x04, 0x22, 0x26, 0x28, 0x25, 0x2E, 0x2D, 0x1F, 0x23, 0x0C, 0x0F, 0x01, 0x11, 0x20, 0x09, 0x0D, 0x07, 0x10, 0x06];
		for ( var index = 0; index < letters.Length; index++ )
			keys['A' + index] = letters[index];
		ReadOnlySpan<ushort> digits = [0x1D, 0x12, 0x13, 0x14, 0x15, 0x17, 0x16, 0x1A, 0x1C, 0x19];
		for ( var index = 0; index < digits.Length; index++ )
			keys['0' + index] = digits[index];
		ReadOnlySpan<ushort> keypad = [0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5B, 0x5C];
		for ( var index = 0; index < keypad.Length; index++ )
			keys[0x60 + index] = keypad[index];
		ReadOnlySpan<ushort> functions = [0x7A, 0x78, 0x63, 0x76, 0x60, 0x61, 0x62, 0x64, 0x65, 0x6D, 0x67, 0x6F, 0x69, 0x6B, 0x71, 0x6A, 0x40, 0x4F, 0x50, 0x5A];
		for ( var index = 0; index < functions.Length; index++ )
			keys[0x70 + index] = functions[index];
		return keys;
	}

	/// <summary>Reports whether the user trusts this process in Accessibility.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXIsProcessTrusted" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool IsProcessTrusted();

	/// <summary>Reports trust, prompting the user when the options ask.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXIsProcessTrustedWithOptions" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool IsProcessTrustedWithOptions( nint options );

	/// <summary>Creates the accessibility element of an app.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementCreateApplication" )]
	private static extern nint CreateApplication( int processId );

	/// <summary>Creates the system-wide accessibility element.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementCreateSystemWide" )]
	private static extern nint CreateSystemWide();

	/// <summary>Copies an element's attribute.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementCopyAttributeValue" )]
	private static extern int CopyAttributeValue( nint element, nint attribute, out nint value );

	/// <summary>Sets an element's attribute.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementSetAttributeValue" )]
	private static extern int SetAttributeValue( nint element, nint attribute, nint value );

	/// <summary>Performs an element's action.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementPerformAction" )]
	private static extern int PerformActionNative( nint element, nint action );

	/// <summary>Reads an element's process.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXUIElementGetPid" )]
	private static extern int GetProcessId( nint element, out int processId );

	/// <summary>Reads a wrapped point or size.</summary>
	[DllImport( ApplicationServices, EntryPoint = "AXValueGetValue" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern unsafe bool ValueGetValue( nint value, int type, void* result );

	/// <summary>Retains a Core Foundation object.</summary>
	[DllImport( MacDesktop.CoreFoundation, EntryPoint = "CFRetain" )]
	private static extern nint Retain( nint value );

	/// <summary>Creates a pointer event.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventCreateMouseEvent" )]
	private static extern nint CreateMouseEvent( nint source, uint type, MacPoint point, uint button );

	/// <summary>Creates a key event.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventCreateKeyboardEvent" )]
	private static extern nint CreateKeyboardEvent( nint source, ushort key, [MarshalAs( UnmanagedType.U1 )] bool isDown );

	/// <summary>Creates a wheel event; the variant without variadic arguments.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventCreateScrollWheelEvent2" )]
	private static extern nint CreateScrollWheelEvent( nint source, uint units, uint wheels, int first, int second, int third );

	/// <summary>Creates an empty event, which carries the pointer's position.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventCreate" )]
	private static extern nint CreateEvent( nint source );

	/// <summary>Reads an event's position.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventGetLocation" )]
	private static extern MacPoint GetLocation( nint value );

	/// <summary>Sets an event's position.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventSetLocation" )]
	private static extern void SetLocation( nint value, MacPoint point );

	/// <summary>Sets an event's modifier flags.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventSetFlags" )]
	private static extern void SetFlags( nint value, ulong flags );

	/// <summary>Sets an integer field of an event.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventSetIntegerValueField" )]
	private static extern void SetIntegerValueField( nint value, uint field, long number );

	/// <summary>Sets the characters a key event types.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventKeyboardSetUnicodeString" )]
	private static extern unsafe void KeyboardSetUnicodeString( nint value, nuint length, char* characters );

	/// <summary>Posts an event into the event stream.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGEventPost" )]
	private static extern void PostEvent( uint tap, nint value );
}
