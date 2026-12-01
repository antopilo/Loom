using System.Text.Json;
using Lokn.Modules.Conversations;
using Lokn.Modules.Omp;

namespace Lokn.Modules.Chat;

/// <summary>Follows the subagents the chat's agent starts, for the sidebar's rows under the chat, and reads, steers and stops one for its view.</summary>
/// <remarks>
/// Each connection subscribes to Omp's subagent lifecycle and progress frames (<c>set_subagent_subscription: progress</c>) and reads the subagents its
/// session runs already. The store lists those still at work, and those of the chat's latest turn until its next turn starts, so they can be read once
/// the turn ended; it lists none once the process stops. An Omp without the subagent bus lists none.
/// </remarks>
public sealed partial class ChatSession
{
	/// <summary>Stores what the connected process reported of each subagent, by identifier, in the order they were first seen.</summary>
	private readonly Dictionary<string, ChatSubagent> _subagents = new( StringComparer.Ordinal );

	/// <summary>Stores the subagents seen at work during the chat's latest turn, which stay listed until its next turn starts.</summary>
	private readonly HashSet<string> _turnSubagents = new( StringComparer.Ordinal );

	/// <summary>Reports whether the listed subagents may differ from the store's, so the next change publishes them.</summary>
	private bool _isSubagentsDirty;

	/// <summary>Reads a subagent's transcript from a byte offset of its session file, as Omp's <c>get_subagent_messages</c> answers it.</summary>
	/// <exception cref="InvalidOperationException">The chat's process is not connected.</exception>
	public async Task<JsonElement> ReadSubagentAsync( string id, long fromByte, CancellationToken cancellationToken )
	{
		var session = _session ?? throw new InvalidOperationException( "The chat's agent is not running, so its subagents cannot be read." );
		return await session.RequestAsync( "get_subagent_messages", new { subagentId = id, fromByte }, cancellationToken ).ConfigureAwait( false );
	}

	/// <summary>Sends a running subagent a message as its user, through Omp's <c>steer_subagent</c>.</summary>
	/// <exception cref="InvalidOperationException">The chat's process is not connected.</exception>
	public async Task SteerSubagentAsync( string id, string message )
	{
		var session = _session ?? throw new InvalidOperationException( "The chat's agent is not running, so its subagents cannot be reached." );
		await session.RequestAsync( "steer_subagent", new { subagentId = id, message }, Lifetime ).ConfigureAwait( false );
	}

	/// <summary>Stops one running subagent without stopping the chat's turn, through Omp's <c>cancel_subagent</c>.</summary>
	/// <exception cref="InvalidOperationException">The chat's process is not connected.</exception>
	public async Task StopSubagentAsync( string id )
	{
		var session = _session ?? throw new InvalidOperationException( "The chat's agent is not running, so its subagents cannot be reached." );
		await session.RequestAsync( "cancel_subagent", new { subagentId = id }, Lifetime ).ConfigureAwait( false );
	}

	/// <summary>Subscribes a new connection to subagent lifecycle and progress, then takes the subagents its session runs already.</summary>
	private async Task UpdateSubagentSubscriptionAsync( OmpSession session )
	{
		try
		{
			await session.RequestAsync( "set_subagent_subscription", new { level = "progress" }, Lifetime ).ConfigureAwait( false );
			var agents = OmpSubagents.Read( await session.RequestAsync( "get_subagents", cancellationToken: Lifetime ).ConfigureAwait( false ) );
			Post( () =>
			{
				if ( _session != session )
					return;

				foreach ( var agent in agents )
					UpdateSubagent( agent, isLive: false );
				MarkChanged();
			} );
		}
		catch ( Exception )
		{
			// An Omp without the subagent bus, or a connection that ended meanwhile, lists no subagents.
		}
	}

	/// <summary>Applies a <c>subagent_lifecycle</c> or <c>subagent_progress</c> frame.</summary>
	private void UpdateSubagentFrame( JsonElement frame )
	{
		if ( OmpSubagents.ReadFrame( frame ) is { } agent )
			UpdateSubagent( agent, isLive: true );
	}

	/// <summary>Records what Omp reported of a subagent, keeping what an earlier report gave and this one leaves out.</summary>
	/// <param name="agent">The report.</param>
	/// <param name="isLive">Whether it arrived as a frame during the chat's turn, rather than in the snapshot taken when the process connected.</param>
	private void UpdateSubagent( OmpSubagentInfo agent, bool isLive )
	{
		var known = _subagents.GetValueOrDefault( agent.Id );
		var status = agent.Status.Length > 0 ? agent.Status : known?.Status ?? "running";
		var now = DateTimeOffset.UtcNow;
		var isActive = OmpSubagents.IsActive( status );
		var started = known?.Started ?? (agent.DurationMilliseconds > 0 ? now - TimeSpan.FromMilliseconds( agent.DurationMilliseconds ) : now);
		_subagents[agent.Id] = new ChatSubagent(
			agent.Id,
			agent.Agent.Length > 0 ? agent.Agent : known?.Agent ?? "",
			status,
			agent.Task.Length > 0 ? agent.Task : known?.Task ?? "",
			agent.Activity.Length > 0 ? agent.Activity : known?.Activity ?? "",
			agent.Model.Length > 0 ? agent.Model : known?.Model ?? "",
			started,
			isActive ? null : known?.Ended ?? now );
		if ( isLive && isActive )
			_turnSubagents.Add( agent.Id );
		_isSubagentsDirty = true;
	}

	/// <summary>Forgets every subagent, such as when the process stops: none of them can be reached any more.</summary>
	private void ClearSubagents()
	{
		_subagents.Clear();
		_turnSubagents.Clear();
		_isSubagentsDirty = true;
	}

	/// <summary>Lists the chat's subagents in the store when they changed: those at work, and those of its latest turn.</summary>
	private void PublishSubagents()
	{
		if ( !_isSubagentsDirty )
			return;

		_isSubagentsDirty = false;
		store.SetAgents( conversationId, [.. _subagents.Values.Where( agent => agent.IsActive || _turnSubagents.Contains( agent.Id ) )] );
	}
}
