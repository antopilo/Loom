using System.Text.Json;
using Lokn.Core;
using Lokn.Modules.Chat;
using Lokn.Modules.Projects;

namespace Lokn.Modules.Conversations;

/// <summary>Runs projects as one coordinator chat whose agent starts the project's other chats as threads and hears back from them.</summary>
/// <remarks>
/// The tools run where the coordinator's agent does, so with a daemon they start threads in the daemon, which keep going while no window is open.
/// Reports are held until the coordinator is idle and then sent together, so several threads that finish during one turn cost it one more turn.
/// </remarks>
public sealed partial class ConversationsModule
{
	/// <summary>Defines how many of a project's threads may work at once; each is an agent process with its own usage.</summary>
	internal const int MaxWorkingThreads = 8;

	/// <summary>Defines the most characters of a thread's title.</summary>
	private const int ThreadTitleLimit = 60;

	/// <summary>Defines the most characters of one message the read tool returns.</summary>
	private const int ThreadMessageLimit = 12000;

	/// <summary>Defines how many of a project's threads the list tool shows, the latest used first.</summary>
	private const int ThreadListLimit = 40;

	/// <summary>Holds what each coordinator is still to be sent: what the user wrote while it could not take it, and its threads' reports.</summary>
	private readonly Dictionary<ChatRef, (List<string> Prompts, List<ThreadReport> Reports)> _outbox = [];

	/// <summary>Holds the threads their coordinator stopped, whose end is no news to it.</summary>
	private readonly HashSet<Guid> _stoppedThreads = [];

	/// <summary>Holds each thread's last reported message, so an end that brought no new one is not reported again.</summary>
	private readonly Dictionary<Guid, Guid> _reportedMessages = [];

	/// <summary>Registers the tools a coordinator's agent runs its threads with.</summary>
	private void RegisterThreads( ModuleBuilder builder ) => builder
		.ToolAsync( "start_thread",
			"Starts a thread of the project: a new chat whose own agent does one piece of work in parallel and reports back to you. Only a project's coordinator chat can call it. The thread sees nothing of your chat, so the prompt must stand alone. Returns at once; when the thread finishes, fails or asks the user something, you get a <lokn-threads> message, so end your turn instead of waiting.",
			"""
			{
				"type": "object",
				"properties": {
					"title": { "type": "string", "description": "What the thread does, in 2 to 5 words; the user sees it in the sidebar." },
					"prompt": { "type": "string", "description": "The whole task: goal, files or area, constraints, and how to check the result." },
					"branch": { "type": "string", "description": "Gives the thread its own git worktree on this branch, created when needed. Use it when the thread edits code while another thread edits the same repository." },
					"start": { "type": "string", "description": "Where a new branch starts, such as main; defaults to the main checkout's commit." }
				},
				"required": ["title", "prompt"],
				"additionalProperties": false
			}
			""",
			StartThreadAsync )
		.Tool( "list_threads",
			"Lists the project's threads with their ids, state, title and folder. Only a project's coordinator chat can call it. Use it to find the thread already on an area; do not poll it, since threads report back by themselves.",
			"""{ "type": "object", "properties": {}, "additionalProperties": false }""",
			ListThreads )
		.Tool( "read_thread",
			"Reads the last messages of one of the project's threads. Only a project's coordinator chat can call it. Use it when a report was cut or you need more than the thread's final message.",
			"""
			{
				"type": "object",
				"properties": {
					"thread": { "type": "string", "description": "The thread's id." },
					"messages": { "type": "integer", "minimum": 1, "maximum": 20, "description": "How many of the last messages to read; 1 by default." }
				},
				"required": ["thread"],
				"additionalProperties": false
			}
			""",
			ReadThread )
		.Tool( "send_thread",
			"Sends one of the project's threads a message, such as a follow-up or a correction; it reports back when done. Only a project's coordinator chat can call it. An idle thread starts working on it; a working one reads it after its turn, or at once with steer.",
			"""
			{
				"type": "object",
				"properties": {
					"thread": { "type": "string", "description": "The thread's id." },
					"message": { "type": "string", "description": "The message; the thread remembers its own work but sees nothing of your chat." },
					"steer": { "type": "boolean", "description": "True to correct a working thread now instead of after its turn." }
				},
				"required": ["thread", "message"],
				"additionalProperties": false
			}
			""",
			SendThread )
		.Tool( "stop_thread",
			"Stops the turn one of the project's threads is working on, keeping what it did. Only a project's coordinator chat can call it.",
			"""
			{
				"type": "object",
				"properties": { "thread": { "type": "string", "description": "The thread's id." } },
				"required": ["thread"],
				"additionalProperties": false
			}
			""",
			StopThread )
		.Tool( "archive_thread",
			"Archives a finished thread of the project, which takes it off the user's sidebar; its messages are kept. Only a project's coordinator chat can call it. Use it when the user asks, or once they have moved on from its result, never in the turn that reports it.",
			"""
			{
				"type": "object",
				"properties": { "thread": { "type": "string", "description": "The thread's id." } },
				"required": ["thread"],
				"additionalProperties": false
			}
			""",
			ArchiveThread );

	/// <summary>Opens a project: its coordinator in its own workspace, creating it the first time.</summary>
	internal ChatRef OpenCoordinator( LoknApplication app, ChatHost host, Guid projectId )
	{
		var chat = EnsureCoordinator( host, projectId );
		SelectConversation( app, chat );
		return chat;
	}

	/// <summary>Gets a project's coordinator, creating it the first time, naming it after the project and bringing an archived one back.</summary>
	/// <exception cref="InvalidOperationException">The host's chats have not arrived, so whether it has a coordinator is not known.</exception>
	internal static ChatRef EnsureCoordinator( ChatHost host, Guid projectId )
	{
		if ( !host.IsSynced )
			throw new InvalidOperationException( $"Waiting for {host.Name}'s chats." );

		var project = host.Projects.Get( projectId );
		var coordinator = host.Store.FindCoordinator( project.Profile, projectId ) ?? host.Store.CreateCoordinator( project.Profile, projectId, project.Name );
		if ( coordinator.Title != project.Name )
			host.Store.RenameConversation( coordinator.Id, project.Name );
		if ( coordinator.IsArchived )
			host.Store.SetArchived( coordinator.Id, false );
		return host.Ref( coordinator.Id );
	}

	/// <summary>Sends a project's coordinator what the user wrote somewhere else, such as on Home, and shows it.</summary>
	/// <remarks>An idle coordinator gets it through its composer, which keeps it if the agent never accepts it. A working one, or one whose composer
	/// holds a draft, gets it beside them.</remarks>
	/// <param name="app">The application.</param>
	/// <param name="host">The host the project is on.</param>
	/// <param name="prompt">What the user wrote.</param>
	/// <param name="projectId">The project.</param>
	/// <param name="panelId">The panel to show the coordinator in, or null for its own workspace.</param>
	/// <returns>The coordinator.</returns>
	internal ChatRef SendToCoordinator( LoknApplication app, ChatHost host, string prompt, Guid projectId, Guid? panelId = null )
	{
		var chat = EnsureCoordinator( host, projectId );
		if ( panelId is null )
			SelectConversation( app, chat );
		if ( !host.Store.IsWorking( chat.ConversationId ) && host.Store.Get( chat.ConversationId ).Draft is null )
		{
			UpdateStart( app, chat, prompt, panelId );
			return chat;
		}

		OpenConversation( app, chat, panelId );
		GetOutbox( chat ).Prompts.Add( prompt );
		_context?.Post( () => DeliverOutbox( chat ) );
		return chat;
	}

	/// <summary>Lists a project's threads, the latest used first: every chat of the project that is not archived, but its coordinator.</summary>
	private static ConversationInfo[] ListThreads( ChatHost host, ProjectInfo project )
	{
		var coordinator = host.Store.FindCoordinator( project.Profile, project.Id )?.Id;
		return [.. host.Store.Conversations( project.Profile, project.Id )
			.Where( conversation => conversation is { HasChat: true, IsArchived: false } && conversation.Id != coordinator )
			.OrderByDescending( conversation => conversation.UpdatedAt )];
	}

	/// <summary>Creates a thread in the project's folder or a branch's worktree and sends it its task.</summary>
	private async Task<AgentToolResult> StartThreadAsync( AgentToolContext context, JsonElement arguments )
	{
		var (host, coordinator, project) = GetCoordinator( context );
		var title = ReadArgument( arguments, "title" );
		var prompt = ReadArgument( arguments, "prompt" );
		if ( title.Length == 0 || prompt.Length == 0 )
			throw new ArgumentException( "Pass a title and a prompt." );

		EnsureThreadRoom( host, project );
		var branch = ReadArgument( arguments, "branch" );
		var start = ReadArgument( arguments, "start" );
		if ( branch.Length == 0 && start.Length > 0 )
			throw new ArgumentException( "Pass start only with a branch." );

		string? worktree = null;
		if ( branch.Length > 0 )
		{
			if ( context.App.Extensions.Get<WorktreeActions>( WorktreeActions.Point ).FirstOrDefault() is not { } actions || !host.IsLocal )
				throw new InvalidOperationException( "Worktrees are not available here. Start the thread without a branch." );

			var known = (await actions.ListAsync( project.Directory, context.Cancellation )).FirstOrDefault( entry => entry.Branch == branch );
			if ( known is not null && start.Length > 0 )
				throw new ArgumentException( $"{branch} is already checked out in {known.Path}, at its own commit. Leave out start to work there." );

			worktree = known?.Path ?? await actions.CreateAsync( project.Directory, branch, start, context.Cancellation );
			// Threads started meanwhile, or a coordinator deleted meanwhile, count too.
			(host, coordinator, project) = GetCoordinator( context );
			EnsureThreadRoom( host, project );
		}

		var thread = host.Store.CreateThread( coordinator.Id, title.Length <= ThreadTitleLimit ? title : title[..ThreadTitleLimit].TrimEnd() + "…" );
		if ( worktree is not null )
			host.Store.SetWorktree( thread.Id, worktree );
		if ( SendMessage( host.Id, thread.Id, prompt ) is { } refusal )
			throw new InvalidOperationException( refusal );

		return new( $"Started thread {thread.Id:N} \"{thread.Title}\" in {host.Store.GetDirectory( thread.Id )}. It reports back to you by itself." );
	}

	/// <summary>Lists the project's threads for its coordinator.</summary>
	private AgentToolResult ListThreads( AgentToolContext context, JsonElement arguments )
	{
		var (host, _, project) = GetCoordinator( context );
		var threads = ListThreads( host, project );
		if ( threads.Length == 0 )
			return new( "The project has no threads." );

		var asking = host.Sessions.Waiting.Select( session => session.ConversationId ).ToHashSet();
		var lines = threads.Take( ThreadListLimit ).Select( thread =>
		{
			var state = asking.Contains( thread.Id ) ? "asks the user" : host.Store.IsWorking( thread.Id ) ? "working" : "not working";
			return $"- {thread.Id:N} · {state} · {thread.Title} · {host.Store.GetDirectory( thread.Id )} · last used {thread.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
		} );
		var more = threads.Length > ThreadListLimit ? $"\n{threads.Length - ThreadListLimit} older threads are not listed." : "";
		return new( string.Join( '\n', lines ) + more );
	}

	/// <summary>Reads a thread's last messages for its coordinator.</summary>
	private AgentToolResult ReadThread( AgentToolContext context, JsonElement arguments )
	{
		var (host, thread) = GetThread( context, arguments );
		var count = arguments.TryGetProperty( "messages", out var asked ) && asked.TryGetInt32( out var number ) ? Math.Clamp( number, 1, 20 ) : 1;
		var messages = host.Store.GetMessages( thread.Id ).Where( message => message.Role is "user" or "assistant" && message.Text.Trim().Length > 0 ).ToArray();
		if ( messages.Length == 0 )
			return new( "The thread has no messages yet." );

		var texts = messages.TakeLast( count ).Select( message =>
			$"[{message.Role}] {(message.Text.Length <= ThreadMessageLimit ? message.Text.Trim() : message.Text[..ThreadMessageLimit] + "\n… cut here.")}" );
		// A thread whose process ended with Loom, such as by a restart, has a prompt nobody answered.
		var note = messages[^1].Role == "user" && !host.Store.IsWorking( thread.Id ) ? "\n\nThe thread stopped before it answered its last message. Send it a message to continue." : "";
		return new( string.Join( "\n\n", texts ) + note );
	}

	/// <summary>Sends a thread a message from its coordinator, whose thread it is from then on.</summary>
	private AgentToolResult SendThread( AgentToolContext context, JsonElement arguments )
	{
		var (host, thread) = GetThread( context, arguments );
		var (_, coordinator, project) = GetCoordinator( context );
		var message = ReadArgument( arguments, "message" );
		if ( message.Length == 0 )
			throw new ArgumentException( "Pass a message." );

		var isWorking = host.Store.IsWorking( thread.Id );
		if ( !isWorking )
			EnsureThreadRoom( host, project );
		host.Store.SetArchived( thread.Id, false );
		host.Store.SetCoordinator( thread.Id, coordinator.Id );
		_stoppedThreads.Remove( thread.Id );
		var isSteer = isWorking && arguments.TryGetProperty( "steer", out var steer ) && steer.ValueKind == JsonValueKind.True;
		var refusal = !isSteer ? SendMessage( host.Id, thread.Id, message )
			: host.Sessions.GetOrCreate( thread.Id ).Interject( message, [], steer: true ) ? null : "The thread could not take the message now. Try again in a moment.";
		if ( refusal is not null )
			throw new InvalidOperationException( refusal );

		return new( isSteer ? "The thread reads it now." : isWorking ? "The thread reads it after its running turn." : "The thread works on it. It reports back to you by itself." );
	}

	/// <summary>Stops a thread's running turn for its coordinator, which hears no report of it.</summary>
	private AgentToolResult StopThread( AgentToolContext context, JsonElement arguments )
	{
		var (host, thread) = GetThread( context, arguments );
		if ( host.Sessions.Find( thread.Id ) is not { IsBusy: true } session )
			return new( "The thread is not working." );

		_stoppedThreads.Add( thread.Id );
		session.Stop();
		return new( "Stopping the thread." );
	}

	/// <summary>Archives a thread that is not working for its coordinator.</summary>
	private AgentToolResult ArchiveThread( AgentToolContext context, JsonElement arguments )
	{
		var (host, thread) = GetThread( context, arguments );
		if ( host.Store.IsWorking( thread.Id ) )
			throw new InvalidOperationException( "The thread is working. Stop it first, or wait for its report." );

		host.Store.SetArchived( thread.Id, true );
		return new( $"Archived \"{thread.Title}\"." );
	}

	/// <summary>Gets the coordinator whose agent called a tool.</summary>
	/// <exception cref="InvalidOperationException">Another chat's agent called it.</exception>
	private (ChatHost Host, ConversationInfo Coordinator, ProjectInfo Project) GetCoordinator( AgentToolContext context ) =>
		FindConversation( context ) is { Conversation: { IsCoordinator: true, ProjectId: { } projectId } coordinator } chat && chat.Host.Projects.Find( projectId ) is { } project
			? (chat.Host, coordinator, project)
			: throw new InvalidOperationException( "Only a project's coordinator chat can use its threads." );

	/// <summary>Gets the thread of the calling coordinator's project that a tool call names.</summary>
	private (ChatHost Host, ConversationInfo Thread) GetThread( AgentToolContext context, JsonElement arguments )
	{
		var (host, coordinator, project) = GetCoordinator( context );
		return Guid.TryParse( ReadArgument( arguments, "thread" ), out var id ) && host.Store.Find( id ) is { HasChat: true } thread
			&& thread.ProjectId == project.Id && thread.Id != coordinator.Id
			? (host, thread)
			: throw new ArgumentException( "The project has no such thread. List its threads for their ids." );
	}

	/// <summary>Refuses another working thread once the project has <see cref="MaxWorkingThreads"/>.</summary>
	private static void EnsureThreadRoom( ChatHost host, ProjectInfo project )
	{
		if ( ListThreads( host, project ).Count( thread => host.Store.IsWorking( thread.Id ) ) >= MaxWorkingThreads )
			throw new InvalidOperationException( $"{MaxWorkingThreads} threads already work in this project. Start more once one reports back." );
	}

	/// <summary>Reads a text argument, trimmed; empty when it is missing.</summary>
	private static string ReadArgument( JsonElement arguments, string name ) =>
		arguments.TryGetProperty( name, out var value ) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";

	/// <summary>Takes a thread's end or question for its coordinator, in the process that runs the thread's agent.</summary>
	/// <param name="host">The thread's host.</param>
	/// <param name="session">The session that asked for the user.</param>
	/// <param name="message">What it asked, or how its turn ended.</param>
	private void UpdateThreadReport( ChatHost host, IChatSession session, string message )
	{
		var store = host.Store;
		if ( session.IsRemote || store.Find( session.ConversationId ) is not { } thread || store.FindCoordinatorOf( thread ) is not { IsArchived: false } coordinator )
			return;

		ThreadReport report;
		if ( session is { IsBusy: true, PendingDialog: not null } )
			report = new( thread.Id, thread.Title, "asks the user", message );
		else
		{
			var answer = store.GetMessages( thread.Id ).LastOrDefault( item => item.Role == "assistant" && item.Text.Trim().Length > 0 );
			var isFinished = session.Status == "Ready";
			// A compaction ends like a turn but says nothing new, as does an end without another message.
			var isNews = isFinished ? answer is not null && _reportedMessages.GetValueOrDefault( thread.Id ) != answer.Id : session.Status != "Compacted";
			if ( _stoppedThreads.Remove( thread.Id ) || !isNews )
				return;

			if ( answer is not null )
				_reportedMessages[thread.Id] = answer.Id;
			report = isFinished ? new( thread.Id, thread.Title, "finished", answer!.Text ) : new( thread.Id, thread.Title, "failed", session.Status );
		}

		var chat = host.Ref( coordinator.Id );
		var reports = GetOutbox( chat ).Reports;
		reports.RemoveAll( item => item.Thread == thread.Id );
		reports.Add( report );
		_context?.Post( () => DeliverOutbox( chat ) );
	}

	/// <summary>Gets what a coordinator is still to be sent.</summary>
	private (List<string> Prompts, List<ThreadReport> Reports) GetOutbox( ChatRef chat )
	{
		if ( !_outbox.TryGetValue( chat, out var outbox ) )
			_outbox.Add( chat, outbox = ([], []) );
		return outbox;
	}

	/// <summary>Sends an idle coordinator what waits for it: the user's words first, and the reports in one message once those are answered. A working
	/// one gets it when its turn ends.</summary>
	private void DeliverOutbox( ChatRef chat )
	{
		if ( !_outbox.TryGetValue( chat, out var outbox ) || _hosts is not { } hosts )
			return;
		if ( hosts.Find( chat ) is not { } coordinator )
		{
			_outbox.Remove( chat );
			return;
		}

		var session = coordinator.Host.Sessions.GetOrCreate( chat.ConversationId );
		if ( session.IsBusy )
			return;

		string prompt;
		if ( outbox.Prompts.Count > 0 )
		{
			prompt = string.Join( "\n\n", outbox.Prompts );
			outbox.Prompts.Clear();
		}
		else
		{
			prompt = ThreadReports.Compose( outbox.Reports );
			outbox.Reports.Clear();
		}
		if ( outbox.Prompts.Count == 0 && outbox.Reports.Count == 0 )
			_outbox.Remove( chat );
		session.Send( prompt, [] );
	}

	/// <summary>Sends a coordinator what waits for it once its turn ended.</summary>
	private void UpdateOutbox( ChatRef chat, bool isWorking )
	{
		if ( !isWorking && _outbox.ContainsKey( chat ) )
			_context?.Post( () => DeliverOutbox( chat ) );
	}
}
