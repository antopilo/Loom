using Lokn.Core;
using Lokn.Modules.Projects;

namespace Lokn.Modules.Conversations;

/// <summary>One chat whose agent works or waits for the user, as <see cref="RunningChatsFeed.Compute"/> sums them up.</summary>
/// <param name="Title">The chat's title.</param>
/// <param name="HostName">The name of the computer it runs on.</param>
/// <param name="Link">The link that opens it.</param>
/// <param name="IsAsking">Whether it waits for the user's answer, a question or an approval.</param>
/// <param name="Started">When this process first saw it run.</param>
internal sealed record RunningChat( string Title, string HostName, Uri Link, bool IsAsking, DateTimeOffset Started );

/// <summary>Keeps the application's <see cref="ILiveActivity"/>, Loom for iPhone's Live Activity, showing every host's chats whose agent works or waits
/// for the user: it starts with the first, follows their states, and ends with a short <see cref="RunningChatsState.Done"/> once none runs.</summary>
/// <remarks>
/// The Conversations module creates it only where the system shows something (<see cref="ILiveActivity.IsSupported"/>), so the desktop watches nothing.
/// A paired host's chats count once its snapshot arrived; their questions come from the host (<see cref="ConversationStore.AskingConversations"/>), so
/// a chat no panel shows counts too. Changes in a burst, such as a snapshot, are summed up once. Everything happens on the UI thread.
/// </remarks>
internal sealed class RunningChatsFeed : IDisposable
{
	/// <summary>Stores what shows the summary.</summary>
	private readonly ILiveActivity _activity;

	/// <summary>Stores every host's chats.</summary>
	private readonly ChatHosts _hosts;

	/// <summary>Posts to the UI thread while the Conversations module runs.</summary>
	private readonly Func<Action, bool> _post;

	/// <summary>Builds the link that opens a chat.</summary>
	private readonly Func<ChatRef, Uri> _link;

	/// <summary>Holds the hosts whose chats are followed.</summary>
	private readonly HashSet<ChatHost> _followed = [];

	/// <summary>Stores when each running chat was first seen running, which its timer counts from.</summary>
	private readonly Dictionary<ChatRef, DateTimeOffset> _started = [];

	/// <summary>Stores what shows now, or null while nothing does.</summary>
	private RunningChats? _shown;

	/// <summary>Stores how many chats <see cref="_shown"/> sums up.</summary>
	private int _shownCount;

	/// <summary>Tracks whether an activity a previous run left behind was looked at: kept by the first summary, else taken away.</summary>
	private bool _isSettled;

	/// <summary>Tracks whether a summary is posted and not yet made.</summary>
	private bool _isPending;

	/// <summary>Starts following every host's chats.</summary>
	/// <param name="activity">What shows the summary.</param>
	/// <param name="hosts">Every host's chats.</param>
	/// <param name="post">Posts to the UI thread while the Conversations module runs.</param>
	/// <param name="link">Builds the link that opens a chat.</param>
	internal RunningChatsFeed( ILiveActivity activity, ChatHosts hosts, Func<Action, bool> post, Func<ChatRef, Uri> link )
	{
		_activity = activity;
		_hosts = hosts;
		_post = post;
		_link = link;
		hosts.Added += Follow;
		hosts.Removed += Unfollow;
		foreach ( var host in hosts.All )
			Follow( host );
		Schedule();
	}

	/// <summary>Stops following the chats. What shows stays: the agents still run on their computer, and its timer keeps counting.</summary>
	public void Dispose()
	{
		_hosts.Added -= Follow;
		_hosts.Removed -= Unfollow;
		foreach ( var host in _followed.ToArray() )
			Unfollow( host );
	}

	/// <summary>Sums up the chats that run: the one chat, or how many run with the one to open (the one that waits for the user, else the one that started
	/// last); it needs the user while any chat does, and counts from the first one's start.</summary>
	/// <param name="running">The chats that run, in any order.</param>
	/// <returns>The summary, or null when none runs.</returns>
	internal static RunningChats? Compute( IReadOnlyList<RunningChat> running )
	{
		if ( running.Count == 0 )
			return null;

		var lead = running.Where( chat => chat.IsAsking ).MaxBy( chat => chat.Started ) ?? running.MaxBy( chat => chat.Started )!;
		var state = lead.IsAsking ? RunningChatsState.NeedsYou : RunningChatsState.Working;
		var started = running.Min( chat => chat.Started );
		return running.Count == 1
			? new( lead.Title, null, state, started, null, lead.HostName, lead.Link )
			: new( $"{running.Count} chats running", lead.Title, state, started, null, lead.HostName, lead.Link );
	}

	/// <summary>Turns the last summary into the final one once no chat runs: done at <paramref name="ended"/>, the chat's title or how many finished.</summary>
	/// <param name="last">The last summary shown.</param>
	/// <param name="count">How many chats it summed up.</param>
	/// <param name="ended">When the last one finished.</param>
	internal static RunningChats Finish( RunningChats last, int count, DateTimeOffset ended ) => last with
	{
		Title = count == 1 ? last.Title : $"{count} chats done",
		Detail = null,
		State = RunningChatsState.Done,
		Ended = ended,
	};

	/// <summary>Follows a host's chats: agents starting and stopping, questions, titles, deletions and snapshots.</summary>
	private void Follow( ChatHost host )
	{
		if ( !_followed.Add( host ) )
			return;

		host.Store.WorkingChanged += OnWorkingChanged;
		host.Store.AskingChanged += Schedule;
		host.Store.Mutated += OnMutated;
		host.Store.Deleted += OnDeleted;
		host.Sessions.WaitingChanged += Schedule;
		host.Synced += Schedule;
		Schedule();
	}

	/// <summary>Stops following a host's chats, which no longer count.</summary>
	private void Unfollow( ChatHost host )
	{
		if ( !_followed.Remove( host ) )
			return;

		host.Store.WorkingChanged -= OnWorkingChanged;
		host.Store.AskingChanged -= Schedule;
		host.Store.Mutated -= OnMutated;
		host.Store.Deleted -= OnDeleted;
		host.Sessions.WaitingChanged -= Schedule;
		host.Synced -= Schedule;
		Schedule();
	}

	/// <summary>Sums up again after an agent started or stopped.</summary>
	private void OnWorkingChanged( Guid conversationId, bool isWorking ) => Schedule();

	/// <summary>Sums up again after a chat changed, such as its title.</summary>
	private void OnMutated( StoreOp op ) => Schedule();

	/// <summary>Sums up again after a chat was deleted.</summary>
	private void OnDeleted( Guid conversationId ) => Schedule();

	/// <summary>Sums up once after the changes that arrive together.</summary>
	private void Schedule()
	{
		if ( _isPending )
			return;

		_isPending = _post( () =>
		{
			_isPending = false;
			if ( _followed.Count > 0 )
				Update();
		} );
	}

	/// <summary>Shows what runs now, ends what showed once nothing runs, and takes away what a previous run left once every host's chats are here.</summary>
	private void Update()
	{
		var now = DateTimeOffset.UtcNow;
		var running = new List<RunningChat>();
		var seen = new HashSet<ChatRef>();
		foreach ( var host in _followed )
		{
			if ( !host.IsSynced )
				continue;

			var asking = host.Store.AskingConversations.Concat( host.Sessions.Waiting.Select( session => session.ConversationId ) ).ToHashSet();
			foreach ( var id in host.Store.WorkingConversations.Union( asking ) )
			{
				if ( host.Store.Find( id ) is not { } conversation )
					continue;

				var chat = host.Ref( id );
				seen.Add( chat );
				if ( !_started.TryGetValue( chat, out var started ) )
					_started[chat] = started = now;
				var title = string.IsNullOrWhiteSpace( conversation.Title ) ? "Chat" : conversation.Title;
				running.Add( new( title, host.Name, _link( chat ), asking.Contains( id ), started ) );
			}
		}
		foreach ( var chat in _started.Keys.Where( chat => !seen.Contains( chat ) ).ToArray() )
			_started.Remove( chat );

		var summary = Compute( running );
		if ( summary is not null )
		{
			_isSettled = true;
			if ( summary != _shown )
				_activity.Show( summary );
			_shown = summary;
			_shownCount = running.Count;
			return;
		}
		if ( _shown is { } last )
		{
			_activity.End( Finish( last, _shownCount, now ) );
			_shown = null;
			return;
		}
		if ( !_isSettled && _followed.All( host => host.IsSynced ) )
		{
			_isSettled = true;
			_activity.End( null );
		}
	}
}
