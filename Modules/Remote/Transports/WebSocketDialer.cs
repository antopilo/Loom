using System.Net.WebSockets;

namespace Lokn.Modules.Remote;

/// <summary>Opens WebSocket connections to a host's <c>/loom</c> endpoint or a relay.</summary>
public static class WebSocketDialer
{
	/// <summary>How often an idle socket pings, so NATs and proxies keep it open.</summary>
	private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds( 20 );

	/// <summary>How long a ping may go unanswered before the socket counts as dead. Without it the socket only sends one-way heartbeats and never notices
	/// a host that vanished, as after this device sleeps or changes network: a running window stream then stays on its last frame for good.</summary>
	private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds( 20 );

	/// <summary>Builds a host's endpoint, <c>ws://&lt;address&gt;/loom</c>, from host:port (the default port when missing) or a full ws/wss address.</summary>
	public static Uri BuildHostUri( string address, int defaultPort )
	{
		if ( address.StartsWith( "ws://", StringComparison.OrdinalIgnoreCase ) || address.StartsWith( "wss://", StringComparison.OrdinalIgnoreCase ) )
			return new( address );
		var builder = new UriBuilder( "ws://" + address ) { Path = WebSocketHost.Path };
		if ( !address.Contains( ':' ) || address.EndsWith( ']' ) )
			builder.Port = defaultPort;
		return builder.Uri;
	}

	/// <summary>Connects to a WebSocket endpoint.</summary>
	/// <exception cref="WebSocketException">The endpoint did not accept the connection.</exception>
	public static async Task<WebSocketConnection> ConnectAsync( Uri uri, CancellationToken cancellationToken )
	{
		var socket = new ClientWebSocket();
		socket.Options.KeepAliveInterval = KeepAlive;
		socket.Options.KeepAliveTimeout = KeepAliveTimeout;
		try
		{
			await socket.ConnectAsync( uri, cancellationToken ).ConfigureAwait( false );
			return new( socket, uri.Authority );
		}
		catch
		{
			socket.Dispose();
			throw;
		}
	}
}
