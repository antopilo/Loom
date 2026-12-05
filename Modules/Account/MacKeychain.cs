using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Lokn.Modules.Account;

/// <summary>Keeps generic passwords in the user's login Keychain on macOS, through the Security framework.</summary>
[SupportedOSPlatform( "macos" )]
internal static unsafe partial class MacKeychain
{
	/// <summary>Defines the Security framework's path.</summary>
	private const string Security = "/System/Library/Frameworks/Security.framework/Security";

	/// <summary>Defines CoreFoundation's path.</summary>
	private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

	/// <summary>Defines the status the Keychain returns when there is no such item.</summary>
	private const int ItemNotFound = -25300;

	/// <summary>Holds the framework constants, read on first use.</summary>
	private static readonly Lazy<Keys> Constants = new( Keys.Load );

	/// <summary>Reads a password as UTF-8 text, or null when the Keychain has none.</summary>
	/// <param name="service">The item's service.</param>
	/// <param name="account">The item's account.</param>
	/// <exception cref="IOException">The Keychain failed for another reason.</exception>
	internal static string? Read( string service, string account )
	{
		var keys = Constants.Value;
		var query = Query( service, account, (keys.ReturnData, keys.True), (keys.MatchLimit, keys.MatchLimitOne) );
		try
		{
			var status = SecItemCopyMatching( query, out var data );
			if ( status == ItemNotFound )
				return null;
			if ( status != 0 )
				throw new IOException( $"Could not read the Loom account from the Keychain ({status})." );

			try
			{
				var length = (int)CFDataGetLength( data );
				return length == 0 ? null : Encoding.UTF8.GetString( CFDataGetBytePtr( data ), length );
			}
			finally
			{
				CFRelease( data );
			}
		}
		finally
		{
			CFRelease( query );
		}
	}

	/// <summary>Keeps a password as UTF-8 text, replacing the one kept before.</summary>
	/// <param name="service">The item's service.</param>
	/// <param name="account">The item's account.</param>
	/// <param name="secret">The password.</param>
	/// <exception cref="IOException">The Keychain failed.</exception>
	internal static void Write( string service, string account, string secret )
	{
		var keys = Constants.Value;
		var bytes = Encoding.UTF8.GetBytes( secret );
		nint data;
		fixed ( byte* pointer = bytes )
			data = CFDataCreate( 0, pointer, bytes.Length );
		try
		{
			var query = Query( service, account );
			var change = Dictionary( [(keys.ValueData, data)] );
			int status;
			try
			{
				status = SecItemUpdate( query, change );
			}
			finally
			{
				CFRelease( change );
				CFRelease( query );
			}

			if ( status == ItemNotFound )
			{
				var item = Query( service, account, (keys.ValueData, data) );
				try
				{
					status = SecItemAdd( item, 0 );
				}
				finally
				{
					CFRelease( item );
				}
			}
			if ( status != 0 )
				throw new IOException( $"Could not keep the Loom account in the Keychain ({status})." );
		}
		finally
		{
			CFRelease( data );
		}
	}

	/// <summary>Forgets a password; nothing happens when the Keychain has none.</summary>
	/// <param name="service">The item's service.</param>
	/// <param name="account">The item's account.</param>
	/// <exception cref="IOException">The Keychain failed.</exception>
	internal static void Delete( string service, string account )
	{
		var query = Query( service, account );
		try
		{
			var status = SecItemDelete( query );
			if ( status is not 0 and not ItemNotFound )
				throw new IOException( $"Could not remove the Loom account from the Keychain ({status})." );
		}
		finally
		{
			CFRelease( query );
		}
	}

	/// <summary>Creates a dictionary that names the generic password of a service and account, with more entries; release it with <see cref="CFRelease"/>.</summary>
	private static nint Query( string service, string account, params ReadOnlySpan<(nint Key, nint Value)> more )
	{
		var keys = Constants.Value;
		var serviceText = CreateString( service );
		var accountText = CreateString( account );
		try
		{
			Span<(nint Key, nint Value)> entries = stackalloc (nint, nint)[3 + more.Length];
			entries[0] = (keys.Class, keys.GenericPassword);
			entries[1] = (keys.Service, serviceText);
			entries[2] = (keys.Account, accountText);
			more.CopyTo( entries[3..] );
			return Dictionary( entries );
		}
		finally
		{
			CFRelease( serviceText );
			CFRelease( accountText );
		}
	}

	/// <summary>Creates a dictionary that retains its keys and values; release it with <see cref="CFRelease"/>.</summary>
	private static nint Dictionary( ReadOnlySpan<(nint Key, nint Value)> entries )
	{
		var keys = Constants.Value;
		var names = stackalloc nint[entries.Length];
		var values = stackalloc nint[entries.Length];
		for ( var index = 0; index < entries.Length; index++ )
		{
			names[index] = entries[index].Key;
			values[index] = entries[index].Value;
		}
		return CFDictionaryCreate( 0, names, values, entries.Length, keys.KeyCallbacks, keys.ValueCallbacks );
	}

	/// <summary>Creates a CoreFoundation string; release it with <see cref="CFRelease"/>.</summary>
	private static nint CreateString( string text )
	{
		fixed ( char* characters = text )
			return CFStringCreateWithCharacters( 0, characters, text.Length );
	}

	/// <summary>Holds the exported constants the Keychain queries use.</summary>
	private sealed record Keys( nint Class, nint GenericPassword, nint Service, nint Account, nint ValueData, nint ReturnData, nint MatchLimit, nint MatchLimitOne,
		nint True, nint KeyCallbacks, nint ValueCallbacks )
	{
		/// <summary>Reads the constants from the frameworks.</summary>
		public static Keys Load()
		{
			var security = NativeLibrary.Load( Security );
			var foundation = NativeLibrary.Load( CoreFoundation );
			nint Read( nint library, string name ) => Marshal.ReadIntPtr( NativeLibrary.GetExport( library, name ) );
			return new( Read( security, "kSecClass" ), Read( security, "kSecClassGenericPassword" ), Read( security, "kSecAttrService" ), Read( security, "kSecAttrAccount" ),
				Read( security, "kSecValueData" ), Read( security, "kSecReturnData" ), Read( security, "kSecMatchLimit" ), Read( security, "kSecMatchLimitOne" ),
				Read( foundation, "kCFBooleanTrue" ),
				NativeLibrary.GetExport( foundation, "kCFTypeDictionaryKeyCallBacks" ), NativeLibrary.GetExport( foundation, "kCFTypeDictionaryValueCallBacks" ) );
		}
	}

	/// <summary>Finds the Keychain item a query names, returning what the query asks for.</summary>
	[LibraryImport( Security, EntryPoint = "SecItemCopyMatching" )]
	private static partial int SecItemCopyMatching( nint query, out nint result );

	/// <summary>Adds a Keychain item.</summary>
	[LibraryImport( Security, EntryPoint = "SecItemAdd" )]
	private static partial int SecItemAdd( nint attributes, nint result );

	/// <summary>Changes the Keychain items a query names.</summary>
	[LibraryImport( Security, EntryPoint = "SecItemUpdate" )]
	private static partial int SecItemUpdate( nint query, nint attributes );

	/// <summary>Deletes the Keychain items a query names.</summary>
	[LibraryImport( Security, EntryPoint = "SecItemDelete" )]
	private static partial int SecItemDelete( nint query );

	/// <summary>Creates a dictionary.</summary>
	[LibraryImport( CoreFoundation, EntryPoint = "CFDictionaryCreate" )]
	private static partial nint CFDictionaryCreate( nint allocator, nint* keys, nint* values, nint count, nint keyCallbacks, nint valueCallbacks );

	/// <summary>Creates a string from UTF-16 characters.</summary>
	[LibraryImport( CoreFoundation, EntryPoint = "CFStringCreateWithCharacters" )]
	private static partial nint CFStringCreateWithCharacters( nint allocator, char* characters, nint length );

	/// <summary>Creates a data object holding a copy of bytes.</summary>
	[LibraryImport( CoreFoundation, EntryPoint = "CFDataCreate" )]
	private static partial nint CFDataCreate( nint allocator, byte* bytes, nint length );

	/// <summary>Gets a data object's length in bytes.</summary>
	[LibraryImport( CoreFoundation, EntryPoint = "CFDataGetLength" )]
	private static partial nint CFDataGetLength( nint data );

	/// <summary>Gets a data object's bytes.</summary>
	[LibraryImport( CoreFoundation, EntryPoint = "CFDataGetBytePtr" )]
	private static partial byte* CFDataGetBytePtr( nint data );

	/// <summary>Releases a CoreFoundation object.</summary>
	[LibraryImport( CoreFoundation, EntryPoint = "CFRelease" )]
	private static partial void CFRelease( nint instance );
}
