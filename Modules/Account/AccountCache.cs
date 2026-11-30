using System.Text.Json;
using Lokn.Core;

namespace Lokn.Modules.Account;

/// <summary>Keeps who is signed in, without the token, in <c>account.json</c>, so Settings and Share show the account at once and while offline.</summary>
internal static class AccountCache
{
	/// <summary>Gets the file.</summary>
	private static string FilePath => LoknPaths.Combine( "account.json" );

	/// <summary>Reads the kept account, or null when there is none or it does not parse.</summary>
	internal static SharingAccount? Read()
	{
		try
		{
			return File.Exists( FilePath ) ? JsonSerializer.Deserialize<SharingAccount>( File.ReadAllText( FilePath ) ) : null;
		}
		catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException )
		{
			return null;
		}
	}

	/// <summary>Keeps an account.</summary>
	internal static void Write( SharingAccount account )
	{
		var temporary = FilePath + ".tmp";
		File.WriteAllText( temporary, JsonSerializer.Serialize( account ) );
		File.Move( temporary, FilePath, overwrite: true );
	}

	/// <summary>Forgets the account.</summary>
	internal static void Delete() => File.Delete( FilePath );
}
