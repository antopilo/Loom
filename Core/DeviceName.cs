using System.Runtime.InteropServices;

namespace Lokn.Core;

/// <summary>Names this computer as its user named it, for the devices it pairs with and the accounts it signs in to.</summary>
/// <remarks>On macOS the machine name is the network host name, which a network may hand out, such as one made of the hardware address
/// (<c>d2:61:d6:4e:f9:43</c>); the Computer Name in System Settings › General › Sharing is the one the user chose.</remarks>
public static partial class DeviceName
{
	/// <summary>Names the SystemConfiguration framework, which holds the Computer Name.</summary>
	private const string SystemConfiguration = "/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration";

	/// <summary>Names the CoreFoundation framework, which reads and releases the name's string.</summary>
	private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

	/// <summary>Defines CoreFoundation's UTF-8 string encoding.</summary>
	private const uint Utf8 = 0x08000100;

	/// <summary>Gets the name: on macOS the Computer Name, such as <c>Antoine’s MacBook Pro</c>; elsewhere, or when it is not set, the machine name.</summary>
	public static string Current => field ??= ReadComputerName() ?? Environment.MachineName;

	/// <summary>Reads macOS's Computer Name, or null off macOS or when it is not set.</summary>
	private static unsafe string? ReadComputerName()
	{
		if ( !OperatingSystem.IsMacOS() )
			return null;

		var name = SCDynamicStoreCopyComputerName( 0, 0 );
		if ( name == 0 )
			return null;

		try
		{
			// A UTF-8 character takes up to 4 bytes per UTF-16 unit, plus the terminator.
			var size = CFStringGetLength( name ) * 4 + 1;
			var buffer = new byte[size];
			fixed ( byte* bytes = buffer )
			{
				if ( !CFStringGetCString( name, bytes, size, Utf8 ) )
					return null;

				var text = Marshal.PtrToStringUTF8( (nint)bytes )?.Trim();
				return string.IsNullOrEmpty( text ) ? null : text;
			}
		}
		finally
		{
			CFRelease( name );
		}
	}

	/// <summary>Copies the Computer Name from the system's configuration store, or returns null when it is not set.</summary>
	[LibraryImport( SystemConfiguration )]
	private static partial nint SCDynamicStoreCopyComputerName( nint store, nint encoding );

	/// <summary>Gets a string's length in UTF-16 units.</summary>
	[LibraryImport( CoreFoundation )]
	private static partial nint CFStringGetLength( nint text );

	/// <summary>Copies a string into a buffer in an encoding, terminated by a zero byte.</summary>
	[LibraryImport( CoreFoundation )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static unsafe partial bool CFStringGetCString( nint text, byte* buffer, nint size, uint encoding );

	/// <summary>Releases a CoreFoundation object.</summary>
	[LibraryImport( CoreFoundation )]
	private static partial void CFRelease( nint value );
}
