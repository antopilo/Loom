using System.Runtime.InteropServices;
using System.Text.Json;
using Lokn.Core;

namespace Lokn.iOS;

/// <summary>Shows the chats that run on the paired computers in a Live Activity, on the Lock Screen and in the Dynamic Island, through the Swift
/// framework the app embeds (<c>Mobile/LiveActivity</c>), since ActivityKit has no Objective-C interface. Its widget extension draws it.</summary>
/// <remarks>The framework starts an activity only while the user allows the app's Live Activities (Settings › Loom) and runs ActivityKit's calls in
/// order; a suspended app sends nothing, and the activity's timer keeps counting by itself.</remarks>
internal sealed partial class IosLiveActivity : ILiveActivity
{
	/// <summary>Gets true: iOS shows Live Activities.</summary>
	public bool IsSupported => true;

	/// <summary>Starts or updates the activity.</summary>
	/// <param name="chats">What runs now.</param>
	public void Show( RunningChats chats ) => ShowNative( Write( chats ) );

	/// <summary>Ends the activity with its final state, which stays a few minutes, or at once.</summary>
	/// <param name="final">The final state, or null.</param>
	public void End( RunningChats? final ) => EndNative( final is null ? null : Write( final ) );

	/// <summary>Writes the activity's state as the framework reads it (<c>LoomActivityAttributes.ContentState</c>): dates in seconds since 1970.</summary>
	private static string Write( RunningChats chats )
	{
		using var stream = new MemoryStream();
		using ( var json = new Utf8JsonWriter( stream ) )
		{
			json.WriteStartObject();
			json.WriteString( "title", chats.Title );
			if ( chats.Detail is { } detail )
				json.WriteString( "detail", detail );
			json.WriteString( "state", chats.State switch
			{
				RunningChatsState.NeedsYou => "needsYou",
				RunningChatsState.Done => "done",
				_ => "working",
			} );
			json.WriteNumber( "started", chats.Started.ToUnixTimeMilliseconds() / 1000.0 );
			if ( chats.Ended is { } ended )
				json.WriteNumber( "ended", ended.ToUnixTimeMilliseconds() / 1000.0 );
			json.WriteString( "host", chats.HostName );
			json.WriteString( "link", chats.Link.AbsoluteUri );
			json.WriteEndObject();
		}
		return System.Text.Encoding.UTF8.GetString( stream.GetBuffer(), 0, (int)stream.Length );
	}

	/// <summary>Starts or updates the activity with a state, as UTF-8 JSON.</summary>
	[LibraryImport( NativeLibraries.LiveActivity, EntryPoint = "loom_live_activity_show", StringMarshalling = StringMarshalling.Utf8 )]
	private static partial void ShowNative( string json );

	/// <summary>Ends the activity with a final state, as UTF-8 JSON, or at once with null.</summary>
	[LibraryImport( NativeLibraries.LiveActivity, EntryPoint = "loom_live_activity_end", StringMarshalling = StringMarshalling.Utf8 )]
	private static partial void EndNative( string? json );
}
