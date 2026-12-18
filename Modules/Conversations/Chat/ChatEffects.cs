using Goo;

namespace Lokn.Modules.Chat;

/// <summary>Creates the chat's Goo shader effects, compiled from <c>Chat/Shaders/*.slang</c>.</summary>
internal static class ChatEffects
{
	/// <summary>Creates the shimmer that sweeps light across the working line's label.</summary>
	internal static Shader CreateShimmer() => new( "Chat/Shaders/shimmer", typeof( ChatEffects ).Assembly );

	/// <summary>Creates the light that runs around the prompt's edge while the agent works.</summary>
	internal static Shader CreateGlow() => new( "Chat/Shaders/glow", typeof( ChatEffects ).Assembly );

	/// <summary>Creates the fade that melts the transcript's rows away at its top edge.</summary>
	internal static Shader CreateTopFade() => new( "Chat/Shaders/topfade", typeof( ChatEffects ).Assembly );
}
