using System.Text.Json;

namespace Lokn.Modules.Omp;

/// <summary>Describes one Omp subagent as its snapshot or latest progress report gives it.</summary>
/// <param name="Id">The subagent's stable identifier in its session, which also names it.</param>
/// <param name="Agent">The kind of agent, such as <c>scout</c> or <c>task</c>.</param>
/// <param name="Status">Omp's status: <c>pending</c>, <c>running</c>, <c>completed</c>, <c>failed</c> or <c>aborted</c>; empty when the report gave none.</param>
/// <param name="Task">The work the parent gave it.</param>
/// <param name="Activity">What it does now: its stage, last intent or description.</param>
/// <param name="CurrentTool">The tool it runs now, with its arguments, or empty.</param>
/// <param name="Model">The model it runs on, or its model role.</param>
/// <param name="Tokens">The tokens it used.</param>
/// <param name="ContextTokens">The tokens of its context.</param>
/// <param name="ContextWindow">Its model's context window in tokens, or zero.</param>
/// <param name="Cost">What it cost.</param>
/// <param name="DurationMilliseconds">How long it ran, or zero when unknown.</param>
/// <param name="SessionFile">The file its transcript is kept in, or empty.</param>
public sealed record OmpSubagentInfo(
	string Id,
	string Agent,
	string Status,
	string Task,
	string Activity,
	string CurrentTool,
	string Model,
	long Tokens,
	long ContextTokens,
	long ContextWindow,
	double Cost,
	long DurationMilliseconds,
	string SessionFile );

/// <summary>Reads Omp's subagent RPC answers and frames: <c>get_subagents</c>, and the <c>subagent_lifecycle</c> and <c>subagent_progress</c> frames sent
/// at subscription level <c>progress</c> or <c>events</c>.</summary>
public static class OmpSubagents
{
	/// <summary>Reads a <c>get_subagents</c> answer, <c>{ subagents: [SubagentSnapshot] }</c>, each with its progress record when it has one.</summary>
	public static IReadOnlyList<OmpSubagentInfo> Read( JsonElement result )
	{
		if ( result.ValueKind != JsonValueKind.Object || !result.TryGetProperty( "subagents", out var items ) || items.ValueKind != JsonValueKind.Array )
			return [];
		return [.. items.EnumerateArray().Select( item => Build( item.TryGetProperty( "progress", out var progress ) ? progress : item, item ) )];
	}

	/// <summary>Reads a <c>subagent_lifecycle</c> or <c>subagent_progress</c> frame, or null for another frame or one without a subagent.</summary>
	/// <remarks>A lifecycle frame's <c>started</c> reads as <c>running</c>, so both frames use the snapshot's statuses.</remarks>
	public static OmpSubagentInfo? ReadFrame( JsonElement frame )
	{
		if ( !frame.TryGetProperty( "payload", out var payload ) || payload.ValueKind != JsonValueKind.Object )
			return null;

		var agent = ReadText( frame, "type" ) switch
		{
			"subagent_progress" => Build( payload.TryGetProperty( "progress", out var progress ) ? progress : payload, payload ),
			"subagent_lifecycle" => Build( payload, payload ),
			_ => null,
		};
		if ( agent is not { Id.Length: > 0 } )
			return null;
		return agent.Status == "started" ? agent with { Status = "running" } : agent;
	}

	/// <summary>Reports whether a status is one of a subagent still at work: <c>pending</c> or <c>running</c>.</summary>
	public static bool IsActive( string status ) => status is "pending" or "running";

	/// <summary>Builds one subagent from its progress record, falling back to the snapshot or frame payload around it.</summary>
	private static OmpSubagentInfo Build( JsonElement progress, JsonElement fallback )
	{
		var activity = ReadText( progress, "stage", ReadText( progress, "lastIntent", ReadText( fallback, "description" ) ) );
		var tool = ReadText( progress, "currentTool" );
		if ( tool.Length > 0 && ReadText( progress, "currentToolArgs" ) is { Length: > 0 } arguments )
			tool += " " + arguments;
		return new(
			ReadText( progress, "id", ReadText( fallback, "id" ) ),
			ReadText( progress, "agent", ReadText( fallback, "agent" ) ),
			ReadText( progress, "status", ReadText( fallback, "status" ) ),
			ReadText( progress, "task", ReadText( fallback, "task", ReadText( fallback, "assignment" ) ) ),
			activity,
			tool,
			ReadText( progress, "resolvedModel", ReadText( progress, "modelRole" ) ),
			ReadInteger( progress, "tokens" ),
			ReadInteger( progress, "contextTokens" ),
			ReadInteger( progress, "contextWindow" ),
			ReadDouble( progress, "cost" ),
			ReadInteger( progress, "durationMs" ),
			ReadText( fallback, "sessionFile" ) );
	}

	/// <summary>Reads a string property or a fallback.</summary>
	private static string ReadText( JsonElement value, string property, string fallback = "" ) =>
		value.ValueKind == JsonValueKind.Object && value.TryGetProperty( property, out var item ) && item.ValueKind == JsonValueKind.String ? item.GetString() ?? fallback : fallback;

	/// <summary>Reads an integer-compatible number property.</summary>
	private static long ReadInteger( JsonElement value, string property ) =>
		value.ValueKind == JsonValueKind.Object && value.TryGetProperty( property, out var item ) && item.ValueKind == JsonValueKind.Number && item.TryGetInt64( out var number ) ? number : 0;

	/// <summary>Reads a floating-point number property.</summary>
	private static double ReadDouble( JsonElement value, string property ) =>
		value.ValueKind == JsonValueKind.Object && value.TryGetProperty( property, out var item ) && item.ValueKind == JsonValueKind.Number ? item.GetDouble() : 0;
}
