using Lokn.Core;
using Lokn.Modules.Projects;

namespace Lokn.Modules.Conversations;

/// <summary>Lists a host's projects and chats of a profile as every Loom frontend shows them: the desktop sidebar draws it with Goo and a phone with
/// native rows, so both show the same rows in the same order.</summary>
/// <remarks>
/// Each project lists its tasks pinned first, then its chats grouped by the git worktree they work in once any works in a linked one, with a folder's
/// tool tasks left out of the rows; archived chats wait in the project's archive. The chats outside projects follow the same order. A row's mark and
/// subagents are read when asked, so a view that reads them while it builds a row rebuilds only that row when they change.
/// </remarks>
/// <param name="Projects">The profile's projects, in the user's order.</param>
/// <param name="Scratch">The chats outside projects.</param>
public sealed record ChatList( IReadOnlyList<ChatListProject> Projects, ChatListScratch Scratch )
{
	/// <summary>Defines the starters a folder's row offers as tools, in their order on the row; their tasks are not listed as rows.</summary>
	internal static readonly string[] ToolTitles = ["Files", "Git", "Terminal"];

	/// <summary>Defines the title of a project's pull requests task, a tool like <see cref="ToolTitles"/>.</summary>
	internal const string PullRequestsTitle = "Pull Requests";

	/// <summary>Gets whether the list has no project and no chat outside projects to show.</summary>
	public bool IsEmpty => Projects.Count == 0 && Scratch.Chats.Count == 0;

	/// <summary>Lists a host's projects and chats of a profile.</summary>
	/// <param name="host">The host whose chats are listed.</param>
	/// <param name="profile">The profile whose projects and chats are listed.</param>
	/// <param name="waiting">The chats waiting for the user, such as <see cref="ConversationsModule.ComputeWaiting"/> gives.</param>
	/// <param name="readWorktrees">Reads the working trees of a project's repository on This PC, or null when they are not known; null on a host
	/// without a listing. It is not called for a paired host's projects, whose disk is not this PC's.</param>
	public static ChatList Compute( ChatHost host, SettingsProfile profile, IReadOnlySet<ChatRef> waiting,
		Func<ProjectInfo, IReadOnlyList<WorktreeEntry>?>? readWorktrees = null )
	{
		var store = host.Store;
		var projects = new List<ChatListProject>();
		foreach ( var project in host.Projects.Projects( profile ) )
		{
			var coordinator = store.FindCoordinator( profile, project.Id );
			ConversationInfo[] all = [.. store.Conversations( profile, project.Id ).Where( conversation => conversation.Id != coordinator?.Id )];
			ConversationInfo[] tasks = [.. all.Where( conversation => !conversation.IsArchived ).OrderByDescending( conversation => conversation.IsPinned )];
			ConversationInfo[] archived = [.. all.Where( conversation => conversation.IsArchived ).OrderByDescending( conversation => conversation.UpdatedAt )];
			var worktrees = host.IsLocal ? readWorktrees?.Invoke( project ) : null;
			var groups = ComputeWorktreeGroups( project, tasks, worktrees );
			// On This PC the main checkout keeps a label once worktrees have labels, so its tools have a row even when no chat works there.
			if ( host.IsLocal && groups.Count > 0 && !groups.Any( group => group.IsMain ) )
				groups = [.. groups, new WorktreeGroup( project.Directory, IsMain: true, [] )];
			ChatListGroup[] shown = [.. groups.Select( group => new ChatListGroup( group.Directory, group.IsMain, group.Conversations,
				BuildRows( host, waiting, group.Conversations.Where( conversation => !IsToolTask( conversation ) ) ) ) )];
			projects.Add( new( project, coordinator is null ? null : BuildRows( host, waiting, [coordinator] )[0], tasks, shown, archived, worktrees ) );
		}

		var loose = store.Conversations( profile );
		var scratch = BuildRows( host, waiting, loose.Where( conversation => !conversation.IsArchived ).OrderByDescending( conversation => conversation.IsPinned ) );
		ConversationInfo[] looseArchived = [.. loose.Where( conversation => conversation.IsArchived ).OrderByDescending( conversation => conversation.UpdatedAt )];
		return new( projects, new( scratch, looseArchived ) );
	}

	/// <summary>Groups a project's chats by the folder they work in: the linked worktrees that hold chats, in git's order when the listing is known, then
	/// the other worktrees its chats work in, in the order their first chat is listed, then the project's own directory when chats work there.</summary>
	/// <param name="project">The project.</param>
	/// <param name="conversations">The project's chats in the order the list shows them, which each group keeps.</param>
	/// <param name="worktrees">The working trees of the project's repository, or null when they are not known.</param>
	internal static IReadOnlyList<WorktreeGroup> ComputeWorktreeGroups( ProjectInfo project, IReadOnlyList<ConversationInfo> conversations, IReadOnlyList<WorktreeEntry>? worktrees = null )
	{
		// The checkout the project's directory is in (the main one, or the project lies in a linked one) is the project's own group.
		WorktreeEntry[] listed = worktrees is not null && worktrees.Any( worktree => !worktree.IsMain )
			? [.. worktrees.Where( worktree => !HostPath.IsWithin( project.Directory, worktree.Path ) )]
			: [];
		var groups = listed.Select( worktree => new WorktreeGroup( worktree.Path, IsMain: false, [] ) ).ToList();
		var main = new List<ConversationInfo>();
		foreach ( var conversation in conversations )
		{
			if ( conversation.Worktree is not { } worktree || ConversationStore.IsSameFolder( worktree, project.Directory ) )
			{
				main.Add( conversation );
				continue;
			}

			var group = groups.FirstOrDefault( candidate => ConversationStore.IsSameFolder( candidate.Directory, worktree ) );
			if ( group is null )
				groups.Add( group = new( worktree, IsMain: false, [] ) );
			group.Conversations.Add( conversation );
		}

		// A worktree without chats is not listed; the Worktrees panel still shows it.
		groups.RemoveAll( group => group.Conversations.Count == 0 );
		if ( main.Count > 0 )
			groups.Add( new( project.Directory, IsMain: true, main ) );
		return groups;
	}

	/// <summary>Reports whether a task is a folder's tool, which its folder's row stands for rather than a row of its own.</summary>
	internal static bool IsToolTask( ConversationInfo conversation ) =>
		!conversation.HasChat && (ToolTitles.Contains( conversation.Title, StringComparer.Ordinal ) || conversation.Title == PullRequestsTitle);

	/// <summary>Builds the rows of chats, in order.</summary>
	private static ChatListRow[] BuildRows( ChatHost host, IReadOnlySet<ChatRef> waiting, IEnumerable<ConversationInfo> conversations ) =>
		[.. conversations.Select( conversation => new ChatListRow( conversation, host.Ref( conversation.Id ), host.Store, waiting ) )];
}

/// <summary>Names what a chat's row shows at its end.</summary>
public enum ChatMark
{
	/// <summary>Nothing: the chat neither works, waits nor is pinned.</summary>
	None,

	/// <summary>A pin: the chat is pinned and neither works nor waits.</summary>
	Pinned,

	/// <summary>The attention dot: the chat's agent finished or asked something and waits for the user.</summary>
	Waiting,

	/// <summary>The working mark: the chat's agent works now.</summary>
	Working,
}

/// <summary>Holds one project of a <see cref="ChatList"/>.</summary>
/// <param name="Project">The project.</param>
/// <param name="Coordinator">Its coordinator's row, which leads its chats, or null before the user first opens it.</param>
/// <param name="Tasks">Its other tasks that are not archived, pinned first, its folders' tool tasks included.</param>
/// <param name="Groups">Its chats by the folder they work in, from <see cref="ChatList.ComputeWorktreeGroups"/>; one main group while all work in its directory.</param>
/// <param name="Archived">Its archived chats, most recent first.</param>
/// <param name="Worktrees">The working trees of its repository on This PC, or null when they are not known or the host is a paired one.</param>
public sealed record ChatListProject( ProjectInfo Project, ChatListRow? Coordinator, IReadOnlyList<ConversationInfo> Tasks, IReadOnlyList<ChatListGroup> Groups,
	IReadOnlyList<ConversationInfo> Archived, IReadOnlyList<WorktreeEntry>? Worktrees )
{
	/// <summary>Gets whether its chats show in one list, without a label per worktree.</summary>
	public bool IsFlat => Groups.All( group => group.IsMain );

	/// <summary>Gets what the project shows while folded: <see cref="ChatMark.Working"/> while one of its chats works, else <see cref="ChatMark.Waiting"/>
	/// while one waits, else <see cref="ChatMark.None"/>.</summary>
	public ChatMark Mark
	{
		get
		{
			ChatListRow[] rows = [.. Coordinator is null ? Array.Empty<ChatListRow>() : [Coordinator], .. Groups.SelectMany( group => group.Chats )];
			return rows.Any( row => row.IsWorking ) ? ChatMark.Working : rows.Any( row => row.IsWaiting ) ? ChatMark.Waiting : ChatMark.None;
		}
	}
}

/// <summary>Holds the chats of a project that work in one folder.</summary>
/// <param name="Directory">The worktree, or the project's own directory.</param>
/// <param name="IsMain">Whether the folder is the project's own directory rather than a linked worktree.</param>
/// <param name="Tasks">Every task working there, its tool tasks included.</param>
/// <param name="Chats">The rows of the tasks listed there, in order, its tool tasks left out.</param>
public sealed record ChatListGroup( string Directory, bool IsMain, IReadOnlyList<ConversationInfo> Tasks, IReadOnlyList<ChatListRow> Chats );

/// <summary>Holds the chats outside projects of a <see cref="ChatList"/>.</summary>
/// <param name="Chats">The chats that are not archived, pinned first, each group most recent first.</param>
/// <param name="Archived">The archived chats, most recent first.</param>
public sealed record ChatListScratch( IReadOnlyList<ChatListRow> Chats, IReadOnlyList<ConversationInfo> Archived )
{
	/// <summary>Defines how many chats show before View all; pinned chats and the selected one always show.</summary>
	public const int Limit = 5;

	/// <summary>Gets whether there is nothing to list: no chat and no archived chat.</summary>
	public bool IsEmpty => Chats.Count == 0 && Archived.Count == 0;

	/// <summary>Finds the chats that show: every one once expanded, otherwise the first <see cref="Limit"/>, the pinned ones and the selected one.</summary>
	/// <param name="isExpanded">Whether the user chose View all.</param>
	/// <param name="selected">The selected chat on this list's host, or null.</param>
	/// <returns>The places of the chats that show in <see cref="Chats"/>, in order.</returns>
	public IReadOnlyList<int> ComputeShown( bool isExpanded, Guid? selected ) =>
	[
		.. Enumerable.Range( 0, Chats.Count ).Where( index => isExpanded || index < Limit || Chats[index].Conversation.IsPinned || Chats[index].Conversation.Id == selected ),
	];
}

/// <summary>Holds one chat's row of a <see cref="ChatList"/>; its state is read when asked, so a view rebuilds only what reads it.</summary>
/// <param name="conversation">The chat.</param>
/// <param name="chat">The chat on its host.</param>
/// <param name="store">The host's chats, which know whether the chat works and its subagents.</param>
/// <param name="waiting">The chats waiting for the user.</param>
public sealed class ChatListRow( ConversationInfo conversation, ChatRef chat, ConversationStore store, IReadOnlySet<ChatRef> waiting )
{
	/// <summary>Gets the chat.</summary>
	public ConversationInfo Conversation => conversation;

	/// <summary>Gets the chat on its host.</summary>
	public ChatRef Chat => chat;

	/// <summary>Gets whether the chat's agent works now.</summary>
	public bool IsWorking => store.IsWorking( conversation.Id );

	/// <summary>Gets whether the chat waits for the user, whether or not its agent also works.</summary>
	public bool IsWaiting => waiting.Contains( chat );

	/// <summary>Gets what the row shows at its end: working, else waiting, else the pin, else nothing.</summary>
	public ChatMark Mark => IsWorking ? ChatMark.Working : IsWaiting ? ChatMark.Waiting : conversation.IsPinned ? ChatMark.Pinned : ChatMark.None;

	/// <summary>Gets the subagents the chat's agent runs or ran in its current turn, in the order they started.</summary>
	public IReadOnlyList<ChatSubagent> Agents => store.GetAgents( conversation.Id );
}

/// <summary>Holds the chats of a project that work in one folder, as <see cref="ChatList.ComputeWorktreeGroups"/> finds them.</summary>
/// <param name="Directory">The worktree, or the project's own directory.</param>
/// <param name="IsMain">Whether the folder is the project's own directory rather than a linked worktree.</param>
/// <param name="Conversations">The chats working there, in list order.</param>
internal sealed record WorktreeGroup( string Directory, bool IsMain, List<ConversationInfo> Conversations );
