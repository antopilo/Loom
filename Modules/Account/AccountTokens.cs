using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Lokn.Core;

namespace Lokn.Modules.Account;

/// <summary>Keeps the account's token out of Loom's files: in Windows Credential Manager, encrypted for the Windows user, in the macOS login Keychain,
/// or elsewhere in a file only the user may read. Each data folder has its own, so a <c>--bare</c> instance never signs in as the user's own Loom.</summary>
internal static partial class AccountTokens
{
	/// <summary>Defines Credential Manager's generic credential type.</summary>
	private const uint GenericType = 1;

	/// <summary>Defines a credential kept for this Windows user on this PC only, never roamed.</summary>
	private const uint PersistLocalMachine = 2;

	/// <summary>Defines the error Credential Manager returns when there is no such credential.</summary>
	private const int NotFound = 1168;

	/// <summary>Defines the account name of the Keychain item on macOS; its service is <see cref="Target"/>.</summary>
	private const string KeychainAccount = "loom";

	/// <summary>Reads the token, or null when the user is signed out.</summary>
	/// <remarks>On macOS, a token file an earlier Loom kept is moved into the Keychain first.</remarks>
	internal static string? Read()
	{
		if ( OperatingSystem.IsMacOS() )
		{
			if ( File.Exists( FilePath ) )
			{
				if ( File.ReadAllText( FilePath ).Trim() is { Length: > 0 } saved )
					MacKeychain.Write( Target, KeychainAccount, saved );
				File.Delete( FilePath );
			}
			return MacKeychain.Read( Target, KeychainAccount );
		}

		if ( !OperatingSystem.IsWindows() )
			return File.Exists( FilePath ) ? File.ReadAllText( FilePath ).Trim() is { Length: > 0 } text ? text : null : null;

		unsafe
		{
			if ( !CredRead( Target, GenericType, 0, out var handle ) )
				return Marshal.GetLastPInvokeError() == NotFound ? null : throw new IOException( $"Could not read the Loom account from Credential Manager ({Marshal.GetLastPInvokeError()})." );

			try
			{
				var credential = (Credential*)handle;
				return credential->BlobSize == 0 ? null : Encoding.UTF8.GetString( credential->Blob, (int)credential->BlobSize );
			}
			finally
			{
				CredFree( handle );
			}
		}
	}

	/// <summary>Keeps the token, replacing the one kept before.</summary>
	internal static void Write( string token )
	{
		if ( OperatingSystem.IsMacOS() )
		{
			MacKeychain.Write( Target, KeychainAccount, token );
			File.Delete( FilePath );
			return;
		}

		if ( !OperatingSystem.IsWindows() )
		{
			File.WriteAllText( FilePath, "" );
			File.SetUnixFileMode( FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
			File.WriteAllText( FilePath, token );
			return;
		}

		var blob = Encoding.UTF8.GetBytes( token );
		unsafe
		{
			fixed ( char* target = Target )
			fixed ( char* user = "loom" )
			fixed ( byte* bytes = blob )
			{
				var credential = new Credential
				{
					Type = GenericType,
					TargetName = target,
					BlobSize = (uint)blob.Length,
					Blob = bytes,
					Persist = PersistLocalMachine,
					UserName = user,
				};
				if ( !CredWrite( &credential, 0 ) )
					throw new IOException( $"Could not keep the Loom account in Credential Manager ({Marshal.GetLastPInvokeError()})." );
			}
		}
	}

	/// <summary>Forgets the token.</summary>
	internal static void Delete()
	{
		if ( OperatingSystem.IsMacOS() )
		{
			MacKeychain.Delete( Target, KeychainAccount );
			File.Delete( FilePath );
			return;
		}

		if ( !OperatingSystem.IsWindows() )
		{
			File.Delete( FilePath );
			return;
		}

		if ( !CredDelete( Target, GenericType, 0 ) && Marshal.GetLastPInvokeError() != NotFound )
			throw new IOException( $"Could not remove the Loom account from Credential Manager ({Marshal.GetLastPInvokeError()})." );
	}

	/// <summary>Gets the credential's name: one for the user's own data folder, another for each other folder.</summary>
	private static string Target => LoknPaths.IsCustom
		? $"Loom/account/{Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( LoknPaths.DataRoot.ToUpperInvariant() ) ) )[..16]}"
		: "Loom/account";

	/// <summary>Gets the file that keeps the token outside Windows and macOS, and that an earlier Loom kept it in on macOS.</summary>
	private static string FilePath => LoknPaths.Combine( "account.token" );

	/// <summary>Mirrors Credential Manager's <c>CREDENTIALW</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	private unsafe struct Credential
	{
		/// <summary>Holds the credential's flags.</summary>
		public uint Flags;

		/// <summary>Holds the credential's type.</summary>
		public uint Type;

		/// <summary>Points to the credential's name.</summary>
		public char* TargetName;

		/// <summary>Points to a comment, or null.</summary>
		public char* Comment;

		/// <summary>Holds the low half of when it was last written.</summary>
		public uint WrittenLow;

		/// <summary>Holds the high half of when it was last written.</summary>
		public uint WrittenHigh;

		/// <summary>Holds the size of the secret, in bytes.</summary>
		public uint BlobSize;

		/// <summary>Points to the secret.</summary>
		public byte* Blob;

		/// <summary>Holds how long the credential is kept.</summary>
		public uint Persist;

		/// <summary>Holds the number of attributes.</summary>
		public uint AttributeCount;

		/// <summary>Points to the attributes, or null.</summary>
		public nint Attributes;

		/// <summary>Points to an alias, or null.</summary>
		public char* TargetAlias;

		/// <summary>Points to the user name.</summary>
		public char* UserName;
	}

	/// <summary>Reads a credential; free it with <see cref="CredFree"/>.</summary>
	[LibraryImport( "advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool CredRead( string target, uint type, uint flags, out nint credential );

	/// <summary>Writes a credential, replacing one of the same name.</summary>
	[LibraryImport( "advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static unsafe partial bool CredWrite( Credential* credential, uint flags );

	/// <summary>Deletes a credential.</summary>
	[LibraryImport( "advapi32.dll", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool CredDelete( string target, uint type, uint flags );

	/// <summary>Frees what <see cref="CredRead"/> returned.</summary>
	[LibraryImport( "advapi32.dll", EntryPoint = "CredFree" )]
	private static partial void CredFree( nint buffer );
}
