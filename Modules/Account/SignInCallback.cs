using System.Net;
using System.Net.Sockets;
using System.Text;
using Lokn.Core;

namespace Lokn.Modules.Account;

/// <summary>Waits on a free port of this PC for the browser to come back from signing in, and answers it with a page that says to go back to Loom.</summary>
/// <remarks>The service redirects to <c>http://127.0.0.1:&lt;port&gt;/callback?code=…&amp;state=…</c> (RFC 8252's loopback redirect), so every Loom,
/// a <c>--bare</c> one too, gets its own sign-in without a registered link protocol.</remarks>
internal sealed class SignInCallback : IDisposable
{
	/// <summary>Defines the largest request head read.</summary>
	private const int MaxRequest = 16 * 1024;

	/// <summary>Listens on the loopback address.</summary>
	private readonly TcpListener _listener = new( IPAddress.Loopback, 0 );

	/// <summary>Starts listening on a free port.</summary>
	internal SignInCallback() => _listener.Start();

	/// <summary>Gets the port the browser comes back to.</summary>
	internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

	/// <summary>Stops listening.</summary>
	public void Dispose() => _listener.Dispose();

	/// <summary>Waits for the browser's request with the sign-in's state and returns its code; other requests, such as for an icon, get a 404.</summary>
	/// <exception cref="SharingException">The service came back with an error, or with another sign-in's state.</exception>
	internal async Task<string> WaitAsync( string state, CancellationToken cancellationToken )
	{
		while ( true )
		{
			using var client = await _listener.AcceptTcpClientAsync( cancellationToken ).ConfigureAwait( false );
			var stream = client.GetStream();
			var target = await ReadTargetAsync( stream, cancellationToken ).ConfigureAwait( false );
			if ( target is null || !target.StartsWith( "/callback?", StringComparison.Ordinal ) )
			{
				await AnswerAsync( stream, "404 Not Found", "Not found.", cancellationToken ).ConfigureAwait( false );
				continue;
			}

			var query = ParseQuery( target["/callback?".Length..] );
			if ( query.GetValueOrDefault( "state" ) != state )
			{
				await AnswerAsync( stream, "400 Bad Request", "This sign-in is not the one Loom started. Start it again from Loom.", cancellationToken ).ConfigureAwait( false );
				throw new SharingException( "The browser came back from another sign-in. Try again." );
			}
			if ( query.GetValueOrDefault( "code" ) is not { Length: > 0 } code )
			{
				await AnswerAsync( stream, "400 Bad Request", "Signing in did not finish. Go back to Loom and try again.", cancellationToken ).ConfigureAwait( false );
				throw new SharingException( query.GetValueOrDefault( "error" ) is { Length: > 0 } error ? error : "Signing in did not finish." );
			}

			await AnswerAsync( stream, "200 OK", "You are signed in to Loom. You can close this tab and go back to Loom.", cancellationToken ).ConfigureAwait( false );
			return code;
		}
	}

	/// <summary>Reads a request's head and returns its target, such as <c>/callback?code=…</c>, or null when it is no GET request.</summary>
	private static async Task<string?> ReadTargetAsync( NetworkStream stream, CancellationToken cancellationToken )
	{
		var buffer = new byte[MaxRequest];
		var length = 0;
		while ( length < buffer.Length )
		{
			var read = await stream.ReadAsync( buffer.AsMemory( length ), cancellationToken ).ConfigureAwait( false );
			if ( read == 0 )
				break;

			length += read;
			if ( buffer.AsSpan( 0, length ).IndexOf( "\r\n\r\n"u8 ) >= 0 )
				break;
		}
		var line = Encoding.ASCII.GetString( buffer, 0, length ).Split( "\r\n", 2 )[0].Split( ' ' );
		return line is ["GET", var target, _] ? target : null;
	}

	/// <summary>Splits a query into its decoded names and values.</summary>
	private static Dictionary<string, string> ParseQuery( string query )
	{
		var values = new Dictionary<string, string>( StringComparer.Ordinal );
		foreach ( var pair in query.Split( '&', StringSplitOptions.RemoveEmptyEntries ) )
		{
			var parts = pair.Split( '=', 2 );
			values[Uri.UnescapeDataString( parts[0] )] = parts.Length == 2 ? Uri.UnescapeDataString( parts[1].Replace( '+', ' ' ) ) : "";
		}
		return values;
	}

	/// <summary>Answers the browser with a small page and closes the connection.</summary>
	private static async Task AnswerAsync( NetworkStream stream, string status, string message, CancellationToken cancellationToken )
	{
		var body = Encoding.UTF8.GetBytes( $$"""
			<!doctype html><html><head><meta charset="utf-8"><title>Loom</title><meta name="color-scheme" content="light dark">
			<style>body{font:16px/1.5 system-ui,sans-serif;display:grid;place-items:center;min-height:90vh;margin:0}p{max-width:28em;text-align:center}</style>
			</head><body><p>{{WebUtility.HtmlEncode( message )}}</p></body></html>
			""" );
		var head = Encoding.ASCII.GetBytes( $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n" );
		await stream.WriteAsync( head, cancellationToken ).ConfigureAwait( false );
		await stream.WriteAsync( body, cancellationToken ).ConfigureAwait( false );
	}
}
