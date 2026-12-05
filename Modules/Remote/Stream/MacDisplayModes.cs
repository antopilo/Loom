using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lokn.Modules.Remote;

/// <summary>Reads and sets display modes on macOS with Core Graphics: <c>CGDisplayCopyAllDisplayModes</c> and a display configuration completed for the
/// login session.</summary>
/// <remarks>
/// A device is a display's <c>CGDirectDisplayID</c> in decimal. Sizes are physical pixels as the screen shows them, so a turned screen swaps its modes'
/// sides. macOS lists several modes of one pixel size that differ in scale (a Retina "looks like" size, or the same pixels at one pixel per point): a
/// switch takes the one at the screen's current scale, else the lowest scale, and keeps the exact mode it left, so restoring returns to it. A session
/// change lasts until it is restored or the user logs out; a daemon that crashed puts the recorded mode back as it starts, at the scale it finds.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal sealed unsafe class MacDisplayModes : IDisplayModes
{
	/// <summary>Defines Core Graphics.</summary>
	private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

	/// <summary>Defines kCGConfigureForSession: the change lasts until the user logs out and is never saved as the display's setting.</summary>
	private const uint ForSession = 1;

	/// <summary>Defines how far two scales may differ and still count as the same.</summary>
	private const double ScaleTolerance = 0.01;

	/// <summary>Stores the options that list the low-resolution duplicates of Retina modes too, created once.</summary>
	private static readonly Lazy<nint> AllModes = new( CreateAllModesOptions );

	/// <summary>Stores, by device, the exact mode a display had before <see cref="Apply"/>, retained until <see cref="Restore"/> uses it.</summary>
	private readonly Dictionary<string, nint> _originals = new( StringComparer.Ordinal );

	/// <inheritdoc/>
	public string? FindDevice( long screen )
	{
		var screens = MacDesktop.ListScreens();
		var index = -screen - 1;
		return ScreenCatalog.IsScreen( screen ) && index < screens.Count ? screens[(int)index].Display.ToString( CultureInfo.InvariantCulture ) : null;
	}

	/// <inheritdoc/>
	public DisplayMode? ReadCurrent( string device )
	{
		if ( !TryParse( device, out var display ) )
			return null;

		var mode = MacDesktop.DisplayCopyDisplayMode( display );
		if ( mode == 0 )
			return null;

		try
		{
			return ToMode( mode, IsTurned( display ) );
		}
		finally
		{
			MacDesktop.DisplayModeRelease( mode );
		}
	}

	/// <inheritdoc/>
	public IReadOnlyList<DisplayMode> ListModes( string device )
	{
		if ( !TryParse( device, out var display ) )
			return [];

		var isTurned = IsTurned( display );
		var modes = new HashSet<DisplayMode>();
		VisitModes( display, mode =>
		{
			if ( IsUsableForDesktop( mode ) )
				modes.Add( ToMode( mode, isTurned ) );
		} );
		return [.. modes];
	}

	/// <inheritdoc/>
	public bool Apply( string device, DisplayMode mode )
	{
		if ( !TryParse( device, out var display ) )
			return false;

		var current = MacDesktop.DisplayCopyDisplayMode( display );
		if ( current == 0 )
			return false;

		var target = FindMode( display, mode, ReadScale( current ) );
		if ( target == 0 || !Configure( display, target ) )
		{
			MacDesktop.DisplayModeRelease( current );
			MacDesktop.DisplayModeRelease( target );
			return false;
		}

		MacDesktop.DisplayModeRelease( target );
		// The first switch keeps the mode the user had; a later one leaves it, so restoring still returns to the user's.
		if ( !_originals.TryAdd( device, current ) )
			MacDesktop.DisplayModeRelease( current );
		return true;
	}

	/// <inheritdoc/>
	public bool Restore( string device, DisplayMode original )
	{
		if ( !TryParse( device, out var display ) )
			return false;

		if ( _originals.Remove( device, out var kept ) )
		{
			try
			{
				return Configure( display, kept );
			}
			finally
			{
				MacDesktop.DisplayModeRelease( kept );
			}
		}

		// A mode a previous run recorded: already back when the display shows it, as after a logout, else its size at the scale the display has now.
		if ( ReadCurrent( device ) is { } now && now.Width == original.Width && now.Height == original.Height
			&& (original.Frequency == 0 || now.Frequency == original.Frequency) )
			return true;

		var current = MacDesktop.DisplayCopyDisplayMode( display );
		if ( current == 0 )
			return false;

		var target = FindMode( display, original, ReadScale( current ) );
		MacDesktop.DisplayModeRelease( current );
		if ( target == 0 )
			return false;

		try
		{
			return Configure( display, target );
		}
		finally
		{
			MacDesktop.DisplayModeRelease( target );
		}
	}

	/// <summary>Reads the size of a display in physical pixels as it shows, its current mode's sides swapped when it is turned, or null.</summary>
	/// <param name="display">The display.</param>
	internal static (int Width, int Height)? ReadPixelSize( uint display ) =>
		MacDesktop.ReadPixelSize( display ) is { } size ? IsTurned( display ) ? (size.Height, size.Width) : size : null;

	/// <summary>Finds the usable mode of a display with a size and refresh rate, at a scale first; the caller releases it, or 0 when there is none.</summary>
	/// <param name="display">The display.</param>
	/// <param name="mode">The size and refresh rate, as <see cref="ListModes"/> gives them.</param>
	/// <param name="scale">The pixels per point to prefer; else the lowest scale wins.</param>
	private static nint FindMode( uint display, DisplayMode mode, double scale )
	{
		var isTurned = IsTurned( display );
		nint best = 0;
		var bestRank = (IsOtherScale: true, Scale: double.MaxValue);
		VisitModes( display, candidate =>
		{
			var read = ToMode( candidate, isTurned );
			if ( !IsUsableForDesktop( candidate ) || read.Width != mode.Width || read.Height != mode.Height || (mode.Frequency != 0 && read.Frequency != mode.Frequency) )
				return;

			var candidateScale = ReadScale( candidate );
			var rank = (IsOtherScale: Math.Abs( candidateScale - scale ) > ScaleTolerance, Scale: candidateScale);
			if ( best != 0 && rank.CompareTo( bestRank ) >= 0 )
				return;

			best = candidate;
			bestRank = rank;
		} );
		return best != 0 ? DisplayModeRetain( best ) : 0;
	}

	/// <summary>Calls back with every mode of a display, Retina duplicates included; the modes live only during the call.</summary>
	/// <param name="display">The display.</param>
	/// <param name="visit">What to do with each mode.</param>
	private static void VisitModes( uint display, Action<nint> visit )
	{
		var modes = DisplayCopyAllDisplayModes( display, AllModes.Value );
		if ( modes == 0 )
			return;

		try
		{
			var count = MacDesktop.ArrayGetCount( modes );
			for ( nint index = 0; index < count; index++ )
				visit( MacDesktop.ArrayGetValueAtIndex( modes, index ) );
		}
		finally
		{
			MacDesktop.Release( modes );
		}
	}

	/// <summary>Switches a display to a mode for this login session; false when macOS refused it.</summary>
	/// <param name="display">The display.</param>
	/// <param name="mode">The mode.</param>
	private static bool Configure( uint display, nint mode )
	{
		if ( BeginDisplayConfiguration( out var config ) != 0 )
			return false;

		if ( ConfigureDisplayWithDisplayMode( config, display, mode, 0 ) != 0 )
		{
			_ = CancelDisplayConfiguration( config );
			return false;
		}

		return CompleteDisplayConfiguration( config, ForSession ) == 0;
	}

	/// <summary>Reads a mode's size in physical pixels, swapped when the display is turned, and its refresh rate rounded to hertz, 0 when macOS does not say.</summary>
	/// <param name="mode">The mode.</param>
	/// <param name="isTurned">Whether the display is turned a quarter.</param>
	private static DisplayMode ToMode( nint mode, bool isTurned )
	{
		var width = (int)MacDesktop.DisplayModeGetPixelWidth( mode );
		var height = (int)MacDesktop.DisplayModeGetPixelHeight( mode );
		var frequency = (int)Math.Round( DisplayModeGetRefreshRate( mode ) );
		return isTurned ? new( height, width, frequency ) : new( width, height, frequency );
	}

	/// <summary>Reads a mode's pixels per point, or 1 when it has no width in points.</summary>
	/// <param name="mode">The mode.</param>
	private static double ReadScale( nint mode )
	{
		var points = DisplayModeGetWidth( mode );
		return points > 0 ? (double)MacDesktop.DisplayModeGetPixelWidth( mode ) / points : 1;
	}

	/// <summary>Determines whether a display is turned a quarter, so its modes' sides swap.</summary>
	/// <param name="display">The display.</param>
	private static bool IsTurned( uint display ) => Math.Round( DisplayRotation( display ) ) is 90 or 270;

	/// <summary>Reads a device's display id.</summary>
	/// <param name="device">The device.</param>
	/// <param name="display">The display id.</param>
	private static bool TryParse( string device, out uint display ) => uint.TryParse( device, NumberStyles.None, CultureInfo.InvariantCulture, out display );

	/// <summary>Creates the options <c>{ kCGDisplayShowDuplicateLowResolutionModes: true }</c>.</summary>
	private static nint CreateAllModesOptions()
	{
		var graphics = NativeLibrary.Load( CoreGraphics );
		var foundation = NativeLibrary.Load( MacDesktop.CoreFoundation );
		var key = Marshal.ReadIntPtr( NativeLibrary.GetExport( graphics, "kCGDisplayShowDuplicateLowResolutionModes" ) );
		var value = Marshal.ReadIntPtr( NativeLibrary.GetExport( foundation, "kCFBooleanTrue" ) );
		return MacDesktop.DictionaryCreate( 0, &key, &value, 1, NativeLibrary.GetExport( foundation, "kCFTypeDictionaryKeyCallBacks" ),
			NativeLibrary.GetExport( foundation, "kCFTypeDictionaryValueCallBacks" ) );
	}

	/// <summary>Determines whether a mode can show the desktop, as System Settings offers it.</summary>
	/// <param name="mode">The mode.</param>
	private static bool IsUsableForDesktop( nint mode ) => DisplayModeIsUsableForDesktopGui( mode );

	/// <summary>Lists a display's modes; the caller releases the array.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayCopyAllDisplayModes" )]
	private static extern nint DisplayCopyAllDisplayModes( uint display, nint options );

	/// <summary>Retains a mode.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayModeRetain" )]
	private static extern nint DisplayModeRetain( nint mode );

	/// <summary>Reads a mode's width in points.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayModeGetWidth" )]
	private static extern nuint DisplayModeGetWidth( nint mode );

	/// <summary>Reads a mode's refresh rate in hertz, 0 for a built-in panel.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayModeGetRefreshRate" )]
	private static extern double DisplayModeGetRefreshRate( nint mode );

	/// <summary>Determines whether a mode can show the desktop.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayModeIsUsableForDesktopGUI" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static extern bool DisplayModeIsUsableForDesktopGui( nint mode );

	/// <summary>Reads a display's rotation in degrees.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGDisplayRotation" )]
	private static extern double DisplayRotation( uint display );

	/// <summary>Starts a display configuration.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGBeginDisplayConfiguration" )]
	private static extern int BeginDisplayConfiguration( out nint config );

	/// <summary>Sets a display's mode in a configuration.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGConfigureDisplayWithDisplayMode" )]
	private static extern int ConfigureDisplayWithDisplayMode( nint config, uint display, nint mode, nint options );

	/// <summary>Applies a configuration with a scope.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGCompleteDisplayConfiguration" )]
	private static extern int CompleteDisplayConfiguration( nint config, uint option );

	/// <summary>Drops a configuration without applying it.</summary>
	[DllImport( CoreGraphics, EntryPoint = "CGCancelDisplayConfiguration" )]
	private static extern int CancelDisplayConfiguration( nint config );
}
