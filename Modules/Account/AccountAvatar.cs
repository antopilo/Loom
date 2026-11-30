using System.Security.Cryptography;
using System.Text;
using Lokn.Core;

namespace Lokn.Modules.Account;

/// <summary>Keeps the signed-in account's GitHub picture on disk for a day, so the sidebar shows it at once and offline.</summary>
internal static class AccountAvatar
{
	/// <summary>Defines how long a kept picture is used before GitHub is asked again.</summary>
	private static readonly TimeSpan Age = TimeSpan.FromDays( 1 );

	/// <summary>Defines the size GitHub sends the picture at, in pixels: twice the sidebar's, for sharp screens.</summary>
	private const int Size = 64;

	/// <summary>Defines the start of the kept pictures' file names.</summary>
	private const string Prefix = "account-avatar-";

	/// <summary>Reads the picture of an address: the kept one while fresh, else from GitHub, kept for next time; null when it cannot be had.</summary>
	internal static async Task<byte[]?> ReadAsync( HttpClient http, Uri url, CancellationToken cancellationToken )
	{
		var path = LoknPaths.Combine( Prefix + Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( url.AbsoluteUri ) ) )[..16] + ".img" );
		try
		{
			if ( File.Exists( path ) && DateTime.UtcNow - File.GetLastWriteTimeUtc( path ) < Age )
				return await File.ReadAllBytesAsync( path, cancellationToken ).ConfigureAwait( false );

			var sized = new Uri( url.AbsoluteUri + (url.Query.Length > 0 ? "&" : "?") + $"s={Size}" );
			var bytes = await http.GetByteArrayAsync( sized, cancellationToken ).ConfigureAwait( false );
			Delete();
			await File.WriteAllBytesAsync( path, bytes, cancellationToken ).ConfigureAwait( false );
			return bytes;
		}
		catch ( Exception error ) when ( error is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException )
		{
			// Offline: an older kept picture is better than the initial.
			return File.Exists( path ) ? await TryReadAsync( path ).ConfigureAwait( false ) : null;
		}
	}

	/// <summary>Deletes the kept pictures.</summary>
	internal static void Delete()
	{
		var folder = LoknPaths.DataRoot;
		if ( !Directory.Exists( folder ) )
			return;

		foreach ( var file in Directory.EnumerateFiles( folder, Prefix + "*.img" ) )
			File.Delete( file );
	}

	/// <summary>Reads a kept picture, or null when it cannot be read.</summary>
	private static async Task<byte[]?> TryReadAsync( string path )
	{
		try
		{
			return await File.ReadAllBytesAsync( path ).ConfigureAwait( false );
		}
		catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}
}
