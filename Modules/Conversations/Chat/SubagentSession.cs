using System.Text.Json;
using Lokn.Core;
using Lokn.Modules.Conversations;
using Lokn.Modules.Omp;
using Lokn.Modules.Projects;

namespace Lokn.Modules.Chat;

/// <summary>Shows one subagent of a chat's agent as a conversation of its own in a <see cref="ChatContent"/>: its transcript, read from the chat's
/// session as it grows, and a prompt whose messages steer it; Stop stops it alone.</summary>
/// <remarks>
/// The transcript lives in a store of its own, in memory, in one conversation named after the subagent, in the chat's folder and profile. It is read
/// from the subagent's session file through the chat's session (<see cref="IChatSession.ReadSubagentAsync"/>), from where the last read ended, each
/// time the chat's store reports the subagent changed. The chat's own view stays open behind this one, so its session stays attached and its Omp
/// process keeps running; this session attaches nothing. Members the chat view reads for features a subagent lacks, such as models, questions and
/// queues, read as empty, and calls for them do nothing.
/// </remarks>
internal sealed class SubagentSession : IChatSession
{
	/// <summary>Holds the session of the chat whose agent started the subagent.</summary>
	private readonly IChatSession _parent;

	/// <summary>Holds the history of the chat whose agent started the subagent, which lists its subagents.</summary>
	private readonly ConversationStore _parentStore;

	/// <summary>Posts an action to the UI thread and reports whether it was accepted.</summary>
	private readonly Func<Action, bool> _post;

	/// <summary>Ends the transcript reads when the session is disposed.</summary>
	private readonly CancellationTokenSource _lifetime = new();

	/// <summary>Stores where the next transcript read starts in the subagent's session file.</summary>
	private long _fromByte;

	/// <summary>Reports whether a transcript read runs now.</summary>
	private bool _isReading;

	/// <summary>Reports whether the subagent changed while a read ran, so another read follows it.</summary>
	private bool _isReadPending;

	/// <summary>Stores the visible status, such as a failed read or steer.</summary>
	private string _status = "Ready";

	/// <summary>Reports whether the session was disposed.</summary>
	private bool _isDisposed;

	/// <summary>Creates the session and starts reading the subagent's transcript.</summary>
	/// <param name="parent">The session of the chat whose agent started the subagent.</param>
	/// <param name="parentStore">The history of that chat.</param>
	/// <param name="parentId">That chat.</param>
	/// <param name="agentId">The subagent.</param>
	/// <param name="post">Posts an action to the UI thread.</param>
	/// <param name="back">Shows the chat again in place of the subagent.</param>
	internal SubagentSession( IChatSession parent, ConversationStore parentStore, Guid parentId, string agentId, Func<Action, bool> post, Action back )
	{
		_parent = parent;
		_parentStore = parentStore;
		_post = post;
		ParentId = parentId;
		AgentId = agentId;
		Back = back;
		var chat = parentStore.Get( parentId );
		Store = new ConversationStore( new ProjectStore( path: null ), path: null );
		ConversationId = Store.CreateConversation( chat.Profile, title: agentId ).Id;
		Store.SetDirectory( ConversationId, parentStore.GetDirectory( parentId ) );
		Agent = FindAgent();
		parentStore.AgentsChanged += UpdateAgents;
		StartRead();
	}

	/// <summary>Raised on the UI thread after the subagent or its transcript changed, so the view rebuilds.</summary>
	public event Action? Changed;

	/// <summary>Raised on the UI thread when a message could not be sent because the subagent ended, so the view keeps it.</summary>
	public event Action? PromptRefused;

	/// <summary>Raised on the UI thread when Omp refused a steering message, so the view returns it to an empty composer.</summary>
	public event Action<string, string[]>? InterjectRefused;

	/// <summary>Never raised: a subagent asks its chat's agent, not the user.</summary>
	public event Action<string, string>? AttentionRequested { add { } remove { } }

	/// <summary>Never raised: a subagent asks its chat's agent, not the user.</summary>
	public event Action? AttentionCleared { add { } remove { } }

	/// <summary>Never raised: steering messages are not admitted as prompts.</summary>
	public event Action<string, string[]>? PromptAdmitted { add { } remove { } }

	/// <summary>Never raised: a subagent has no queue to take a message back from.</summary>
	public event Action<string>? UnqueueRestored { add { } remove { } }

	/// <summary>Never raised: no extension edits this composer.</summary>
	public event Action<string>? EditorTextRequested { add { } remove { } }

	/// <summary>Never raised: the transcript shows each tool once its call and result are written.</summary>
	public event Action<string>? ToolChanged { add { } remove { } }

	/// <summary>Never raised: a subagent asks no questions of the user.</summary>
	public event Action<JsonElement>? DialogLeft { add { } remove { } }

	/// <summary>Never raised: a subagent asks no questions of the user.</summary>
	public event Action? DialogAnswered { add { } remove { } }

	/// <summary>Never raised: a subagent asks no questions of the user.</summary>
	public event Action? DialogsChanged { add { } remove { } }

	/// <summary>Never raised: the session starts no process.</summary>
	public event Action? Connecting { add { } remove { } }

	/// <summary>Never raised: a subagent's transcript is not cleared.</summary>
	public event Action? Cleared { add { } remove { } }

	/// <summary>Never raised: no local command runs here.</summary>
	public event Action? OutputAppended { add { } remove { } }

	/// <summary>Gets the in-memory history the subagent's transcript is shown from.</summary>
	internal ConversationStore Store { get; }

	/// <summary>Gets the chat whose agent started the subagent.</summary>
	internal Guid ParentId { get; }

	/// <summary>Gets the subagent's identifier, which also names it.</summary>
	internal string AgentId { get; }

	/// <summary>Gets what the chat's store last listed of the subagent, or null once it left the list.</summary>
	internal ChatSubagent? Agent { get; private set; }

	/// <summary>Gets the title of the chat whose agent started the subagent.</summary>
	internal string ParentTitle => _parentStore.Find( ParentId )?.Title ?? "";

	/// <summary>Gets whether the first transcript read finished, whether or not it found messages.</summary>
	internal bool IsLoaded { get; private set; }

	/// <summary>Shows the chat again in place of the subagent.</summary>
	internal Action Back { get; }

	/// <summary>Gets the conversation the transcript is shown in, in <see cref="Store"/>.</summary>
	public Guid ConversationId { get; }

	/// <summary>Gets the chat's Omp service, for model names.</summary>
	public OmpService Backend => _parent.Backend;

	/// <summary>Gets whether the chat's agent runs in another process.</summary>
	public bool IsRemote => _parent.IsRemote;

	/// <summary>Gets whether the subagent still works, so the prompt steers it and the submit button stops it.</summary>
	public bool IsBusy => Agent?.IsActive == true;

	/// <summary>Gets false: a subagent has no background work after its run.</summary>
	public bool IsSettling => false;

	/// <summary>Gets the visible status.</summary>
	public string Status => _status;

	/// <summary>Gets null: the subagent runs in its chat's process, which its own view reaches.</summary>
	public OmpSession? Connected => null;

	/// <summary>Gets whether the chat's Omp process is connected.</summary>
	public bool IsConnected => _parent.IsConnected;

	/// <summary>Gets true: nothing here starts a connection.</summary>
	public bool IsConnectionStarted => true;

	/// <summary>Gets the model the subagent runs on.</summary>
	public string ConnectedModel => Agent?.Model ?? "";

	/// <summary>Gets null: the catalog is not read for a subagent.</summary>
	public OmpModelInfo? ModelInfo => null;

	/// <summary>Gets zero.</summary>
	public int CompactionCount => 0;

	/// <summary>Gets zero.</summary>
	public int AuxiliaryCallCount => 0;

	/// <summary>Gets no live tool frames: the transcript shows each tool once written.</summary>
	public IReadOnlyDictionary<string, JsonElement> Tools { get; } = new Dictionary<string, JsonElement>();

	/// <summary>Gets no intents.</summary>
	public IReadOnlyDictionary<string, string> Intents { get; } = new Dictionary<string, string>();

	/// <summary>Gets no commands.</summary>
	public SlashCommand[] Commands => [];

	/// <summary>Gets false.</summary>
	public bool IsCompacting => false;

	/// <summary>Gets null.</summary>
	public long? ContextTokens => null;

	/// <summary>Gets zero.</summary>
	public long ContextWindow => 0;

	/// <summary>Gets false.</summary>
	public bool IsAutoCompaction => false;

	/// <summary>Gets null.</summary>
	public OmpCompaction? Compaction => null;

	/// <summary>Gets false.</summary>
	public bool IsAutoCompacting => false;

	/// <summary>Gets no efforts.</summary>
	public string[] Efforts => [];

	/// <summary>Gets empty.</summary>
	public string Effort => "";

	/// <summary>Gets no questions.</summary>
	public IReadOnlyList<JsonElement> Dialogs => [];

	/// <summary>Gets null.</summary>
	public JsonElement? PendingDialog => null;

	/// <summary>Gets no queued messages.</summary>
	public string[] QueuedSteering => [];

	/// <summary>Gets no queued messages.</summary>
	public string[] QueuedFollowUps => [];

	/// <summary>Gets zero.</summary>
	public int LiveSteered => 0;

	/// <summary>Gets null.</summary>
	public JsonElement? Goal => null;

	/// <summary>Captures what a view reads.</summary>
	public ChatSessionState CaptureState() => new() { IsBusy = IsBusy, Status = _status, IsConnected = IsConnected, IsConnectionStarted = true, ConnectedModel = ConnectedModel };

	/// <summary>Does nothing: the chat's own view keeps its session attached.</summary>
	public void Attach( Guid panelId )
	{
	}

	/// <summary>Does nothing: the chat's own view keeps its session attached.</summary>
	public void Detach( Guid panelId )
	{
	}

	/// <summary>Shows a status line message.</summary>
	public void UpdateStatus( string status )
	{
		_status = status;
		Changed?.Invoke();
	}

	/// <summary>Does nothing: the subagent runs in its chat's process.</summary>
	public void UpdateConnect()
	{
	}

	/// <summary>Refuses: the subagent runs in its chat's process.</summary>
	/// <exception cref="NotSupportedException">Always.</exception>
	public Task<OmpSession> EnsureConnection() => throw new NotSupportedException( "A subagent runs in its chat's Omp process." );

	/// <summary>Refuses a message once the subagent ended: it takes messages only while it works, which go through <see cref="Interject"/>.</summary>
	public void Send( string text, string[] attachments )
	{
		PromptRefused?.Invoke();
		UpdateStatus( $"{AgentId} has ended and takes no more messages." );
	}

	/// <summary>Does nothing: a reload does not stop a subagent.</summary>
	public void Continue()
	{
	}

	/// <summary>Does nothing: a subagent's transcript is not cleared.</summary>
	public void Clear()
	{
	}

	/// <summary>Sends the subagent a message as its user, whether the view queues or steers it.</summary>
	/// <returns>Whether the message was sent; false while the subagent does not work or the message is empty.</returns>
	public bool Interject( string text, string[] attachments, bool steer )
	{
		if ( !IsBusy || string.IsNullOrWhiteSpace( text ) )
			return false;

		_status = "Sending…";
		Changed?.Invoke();
		_ = UpdateSteerAsync( text, attachments );
		return true;
	}

	/// <summary>Sends a tool card's message to the subagent while it works.</summary>
	public void UpdateCardPrompt( string message ) => Interject( message, [], steer: true );

	/// <summary>Stops the subagent; its chat's turn goes on.</summary>
	public void Stop()
	{
		_status = "Stopping…";
		Changed?.Invoke();
		_ = UpdateStopAsync();
	}

	/// <summary>Does nothing: a subagent's effort is its chat's agent's choice.</summary>
	public void UpdateEffort()
	{
	}

	/// <summary>Does nothing: a subagent's model is its chat's agent's choice.</summary>
	public void UpdateModel( OmpModelInfo model )
	{
	}

	/// <summary>Does nothing: a subagent asks no questions of the user.</summary>
	public void DismissDialog( string id )
	{
	}

	/// <summary>Does nothing: a subagent asks no questions of the user.</summary>
	public void AnswerDialog( string id, object response )
	{
	}

	/// <summary>Gets no selection.</summary>
	public IReadOnlySet<string> ReadSelection( string key ) => new HashSet<string>();

	/// <summary>Does nothing: a subagent asks no questions of the user.</summary>
	public void UpdateSelection( string key, string label, bool isMulti )
	{
	}

	/// <summary>Does nothing: a subagent asks no questions of the user.</summary>
	public void ReleaseSelections( string id )
	{
	}

	/// <summary>Does nothing: a subagent has no queue.</summary>
	public void UpdatePromote( string text )
	{
	}

	/// <summary>Does nothing: a subagent has no queue.</summary>
	public void UpdateUnqueue( string text, bool steering )
	{
	}

	/// <summary>Refuses: a subagent works in its chat's folder.</summary>
	public bool UpdateDirectory( string directory ) => false;

	/// <summary>Explains that a subagent works in its chat's folder.</summary>
	public string? ComputeFolderRefusal( ConversationInfo conversation ) => "A subagent works in its chat's folder.";

	/// <summary>Gets false: a message to a subagent is never checked for a new task.</summary>
	public bool ComputeTaskCheckDue( string text ) => false;

	/// <summary>Answers false: a message to a subagent is never checked for a new task.</summary>
	public Task<bool> CheckNewTaskAsync( string text, CancellationToken cancellationToken ) => Task.FromResult( false );

	/// <summary>Reads one of the chat's subagents' transcript through the chat's session.</summary>
	public Task<JsonElement> ReadSubagentAsync( string id, long fromByte, CancellationToken cancellationToken ) => _parent.ReadSubagentAsync( id, fromByte, cancellationToken );

	/// <summary>Steers one of the chat's subagents through the chat's session.</summary>
	public Task SteerSubagentAsync( string id, string message ) => _parent.SteerSubagentAsync( id, message );

	/// <summary>Stops one of the chat's subagents through the chat's session.</summary>
	public Task StopSubagentAsync( string id ) => _parent.StopSubagentAsync( id );

	/// <summary>Reads the chat's model scores, roles and picker order through the chat's session.</summary>
	public Task<JsonElement> ReadModelsAsync( CancellationToken cancellationToken ) => _parent.ReadModelsAsync( cancellationToken );

	/// <summary>Stops following the subagent and reading its transcript.</summary>
	public void Dispose()
	{
		if ( _isDisposed )
			return;

		_isDisposed = true;
		_parentStore.AgentsChanged -= UpdateAgents;
		_lifetime.Cancel();
		_lifetime.Dispose();
	}

	/// <summary>Finds the subagent among those the chat's store lists.</summary>
	private ChatSubagent? FindAgent() => _parentStore.GetAgents( ParentId ).FirstOrDefault( agent => agent.Id == AgentId );

	/// <summary>Follows the subagent when the chat's store lists its subagents again: keeps its last report once it left the list, as ended, and reads
	/// what its transcript gained.</summary>
	private void UpdateAgents( Guid conversationId, IReadOnlyList<ChatSubagent> agents )
	{
		if ( conversationId != ParentId || _isDisposed )
			return;

		var agent = agents.FirstOrDefault( item => item.Id == AgentId );
		if ( agent is null && Agent is { IsActive: true } last )
			agent = last with { Status = "ended", Ended = DateTimeOffset.UtcNow };
		agent ??= Agent;
		if ( agent == Agent )
			return;

		Agent = agent;
		Changed?.Invoke();
		StartRead();
	}

	/// <summary>Starts reading what the transcript gained, or asks for another read once the running one ends.</summary>
	private void StartRead()
	{
		if ( _isDisposed )
			return;

		if ( _isReading )
		{
			_isReadPending = true;
			return;
		}

		_isReading = true;
		_isReadPending = false;
		_ = ReadAsync( _fromByte );
	}

	/// <summary>Reads the transcript from a byte offset and applies it on the UI thread.</summary>
	private async Task ReadAsync( long fromByte )
	{
		JsonElement result;
		try
		{
			result = await _parent.ReadSubagentAsync( AgentId, fromByte, _lifetime.Token ).ConfigureAwait( false );
		}
		catch ( Exception error ) when ( error is not OutOfMemoryException )
		{
			_post( () =>
			{
				if ( _isDisposed )
					return;

				_isReading = false;
				IsLoaded = true;
				if ( error is not OperationCanceledException )
					_status = "Could not read the transcript: " + error.Message;
				Changed?.Invoke();
			} );
			return;
		}

		_post( () => ApplyRead( result ) );
	}

	/// <summary>Adds the messages a read found, after emptying the transcript when Omp read the file from its start again, and reads on when the
	/// subagent changed meanwhile.</summary>
	private void ApplyRead( JsonElement result )
	{
		if ( _isDisposed )
			return;

		_isReading = false;
		IsLoaded = true;
		if ( result.ValueKind == JsonValueKind.Object )
		{
			if ( result.TryGetProperty( "reset", out var reset ) && reset.ValueKind == JsonValueKind.True )
				Store.ReplaceMessages( ConversationId, [] );
			if ( result.TryGetProperty( "messages", out var messages ) && messages.ValueKind == JsonValueKind.Array )
			{
				foreach ( var message in messages.EnumerateArray() )
					Store.AppendMessage( ConversationId, ChatContent.BuildStoredMessage( Guid.NewGuid(), message ), persist: false );
			}
			if ( result.TryGetProperty( "nextByte", out var next ) && next.TryGetInt64( out var offset ) )
				_fromByte = offset;
		}

		Changed?.Invoke();
		if ( _isReadPending )
			StartRead();
	}

	/// <summary>Steers the subagent, returning the message to the view when Omp refuses it.</summary>
	private async Task UpdateSteerAsync( string text, string[] attachments )
	{
		try
		{
			await _parent.SteerSubagentAsync( AgentId, text ).ConfigureAwait( false );
			_post( () => UpdateStatus( "Ready" ) );
		}
		catch ( Exception error ) when ( error is not OutOfMemoryException )
		{
			_post( () =>
			{
				InterjectRefused?.Invoke( text, attachments );
				UpdateStatus( $"{AgentId} did not take the message: {error.Message}" );
			} );
		}
	}

	/// <summary>Stops the subagent, saying so when Omp refuses.</summary>
	private async Task UpdateStopAsync()
	{
		try
		{
			await _parent.StopSubagentAsync( AgentId ).ConfigureAwait( false );
			_post( () => UpdateStatus( "Ready" ) );
		}
		catch ( Exception error ) when ( error is not OutOfMemoryException )
		{
			_post( () => UpdateStatus( $"Could not stop {AgentId}: {error.Message}" ) );
		}
	}
}
