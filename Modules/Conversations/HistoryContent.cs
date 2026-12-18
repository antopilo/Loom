using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;
using Lokn.Modules.Chat;
using Lokn.Modules.Projects;
using Lokn.Modules.Workspaces;

namespace Lokn.Modules.Conversations;

/// <summary>Builds a compact project sidebar and conversation management controls for the host the user is on, under the host switcher.</summary>
internal sealed partial class HistoryContent( PanelContext context, ConversationsModule module ) : PanelContent
{
	/// <summary>Defines how many chats outside projects show before View all; pinned chats and the open one always show.</summary>
	private const int ScratchLimit = 5;

	/// <summary>Defines the module whose link opens a project's overview, named rather than referenced so the overview stays optional.</summary>
	private const string OverviewModuleId = "overview";

	/// <summary>Identifies the Scratch heading's row and menu among the sidebar's rows.</summary>
	private static readonly Guid ScratchMenuId = new( "6c1d9f5e-2b7a-4e0b-9d53-5a0f3c2e8b71" );

	/// <summary>Holds the sidebar's row state, such as the hovered row, the open menu and the search, and builds its rows.</summary>
	private readonly SidebarRows _sidebar = new( context );

	/// <summary>Holds what tidying a project's chats would do while the user is asked to confirm it, or <see cref="TidyPlan.None"/> when nobody is asked.</summary>
	private readonly State<TidyPlan> _tidyPlan = new( TidyPlan.None );

	/// <summary>Holds the chats waiting for the user, read once per build.</summary>
	private HashSet<ChatRef> _waiting = [];

	/// <summary>Tracks whether every chat outside projects shows, after View all, rather than the latest few.</summary>
	private readonly State<bool> _isScratchExpanded = new( false );

	/// <summary>Tracks the list whose archived chats show under it: a project's id, <see cref="Guid.Empty"/> for the chats outside projects, or null.</summary>
	private readonly State<Guid?> _openArchive = new( null );

	/// <summary>Builds the host switcher and its banner.</summary>
	private HostSwitcher Switcher => field ??= new( context, module );

	/// <summary>Stores the host the last build listed, whose chats the rows' actions change.</summary>
	private ChatHost? _host;

	/// <summary>Stores the project rows and the host whose projects they create and change.</summary>
	private (ChatHost Host, ProjectRows Rows)? _projects;

	/// <summary>Gets the host the sidebar lists.</summary>
	private ChatHost Host => _host ?? module.Hosts.Current;

	/// <summary>Gets This PC's chats, where worktrees are.</summary>
	private ChatHost Local => module.Hosts.Local;

	/// <summary>Gets the listed host's new-project form and project editors, created on first use beside <see cref="_sidebar"/>.</summary>
	private ProjectRows Projects
	{
		get
		{
			var host = Host;
			if ( _projects is not { } known || known.Host != host )
				_projects = known = (host, new ProjectRows( context, _sidebar, host.Projects, host.Host ));
			return known.Rows;
		}
	}

	/// <summary>Captures menu inputs built during <see cref="BuildSnapshot"/>; always null outside tests.</summary>
	private List<ContextMenuInput>? _snapshotMenus;

	/// <summary>Captures confirmation dialog inputs built during <see cref="BuildSnapshot"/>; always null outside tests.</summary>
	private List<ConfirmDialogInput>? _snapshotDialogs;

	/// <summary>Holds the sidebar snapshot returned by <see cref="BuildSnapshot"/> without reflecting into Goo cell mounts.</summary>
	internal readonly record struct SidebarSnapshot( Container Root, Container Rows, IReadOnlyList<ContextMenuInput> Menus, IReadOnlyList<ConfirmDialogInput> Dialogs );

	/// <summary>Builds the header (host switcher, New project and the contributed buttons, then New chat and Search), then the current host's projects and
	/// loose chats of the active profile in a virtual list that builds only the rows in view.</summary>
	public override Blob Build() => BuildCore().Root;

	/// <summary>Builds the sidebar and returns its unwrapped rows container, open menus, and open confirmation dialogs for headless checks.</summary>
	internal SidebarSnapshot BuildSnapshot( Func<Virtual, IEnumerable<Blob>>? materializeRows = null )
	{
		var menus = new List<ContextMenuInput>();
		var dialogs = new List<ConfirmDialogInput>();
		_snapshotMenus = menus;
		_snapshotDialogs = dialogs;
		try
		{
			var (root, rows) = BuildCore();
			if ( materializeRows is not null )
			{
				foreach ( var child in rows.Children )
				{
					if ( child is Virtual list )
					{
						foreach ( var _ in materializeRows( list ) )
						{
						}
					}
				}
			}
			return new SidebarSnapshot( root, rows, menus, dialogs );
		}
		finally
		{
			_snapshotMenus = null;
			_snapshotDialogs = null;
		}
	}

	/// <summary>Builds a menu declaration and records its input when <see cref="BuildSnapshot"/> is active.</summary>
	private Blob BuildTrackedMenu( Guid id, string name, IReadOnlyList<MenuEntry> entries )
	{
		_snapshotMenus?.Add( new ContextMenuInput( new ElementHandle(), name, entries, _sidebar.CloseMenu ) );
		return _sidebar.BuildMenu( id, name, entries );
	}

	/// <summary>Builds a confirmation dialog declaration and records its input when <see cref="BuildSnapshot"/> is active.</summary>
	private Blob BuildTrackedDialog( ConfirmDialogInput input, string key )
	{
		_snapshotDialogs?.Add( input );
		return Cell.Mount<ConfirmDialogInput, ConfirmDialog>( input, key );
	}

	/// <summary>Builds the sidebar root container and its profile-scoped rows container.</summary>
	private (Container Root, Container Rows) BuildCore()
	{
		var profile = context.App.Settings.ActiveProfile;
		var host = _host = module.Hosts.Current;
		_waiting = module.ComputeWaiting( context.App );
		var actions = new List<Blob> { BuildHeader() };
		if ( Switcher.BuildBanner() is { } banner )
			actions.Add( banner );

		// Projects and chats belong to the profile, so only they swipe on a profile switch; the actions above are shared and keep still.
		var rows = new List<SidebarRow>();
		var dialogs = new List<Blob>();
		var shown = 0;
		foreach ( var project in host.Projects.Projects( profile ) )
		{
			// Pinned chats lead, each group still most recent first; archived chats wait in the project's archive.
			var all = host.Store.Conversations( profile, project.Id );
			ConversationInfo[] conversations = [.. all.Where( conversation => !conversation.IsArchived ).OrderByDescending( conversation => conversation.IsPinned )];
			AddProject( project, shown, conversations, [.. all.Where( conversation => conversation.IsArchived ).OrderByDescending( conversation => conversation.UpdatedAt )], rows, dialogs );
			shown++;
		}

		var loose = host.Store.Conversations( profile );
		ConversationInfo[] ungrouped = [.. loose.Where( conversation => !conversation.IsArchived ).OrderByDescending( conversation => conversation.IsPinned )];
		ConversationInfo[] looseArchived = [.. loose.Where( conversation => conversation.IsArchived ).OrderByDescending( conversation => conversation.UpdatedAt )];
		if ( ungrouped.Length > 0 || looseArchived.Length > 0 )
		{
			// A line parts the project cards from the chats outside projects.
			if ( shown > 0 )
				rows.Add( new( "scratch-separator", Theme.Current.Spacing, SidebarRows.BuildSeparator ) );
			AddScratch( ungrouped, looseArchived, rows );
		}

		if ( shown == 0 && ungrouped.Length == 0 )
		{
			var message = host.IsSynced ? "Start a chat or add a project to organize your work." : $"Waiting for {host.Name}'s chats…";
			rows.Add( new( "empty", SidebarRows.RowGap, () => SidebarRows.BuildEmpty( message ) ) );
		}

		// An open project overview is the selection, like an open task: its project's heading is the selected row, and no chat is.
		var overview = module.GetSelectedOverview( context.App );
		var selected = overview is null ? module.GetSelected( context.App ) : null;
		var selectedId = overview is { } page ? (page.HostId == host.Id ? page.ProjectId : (Guid?)null)
			: selected is { } active && active.HostId == host.Id ? active.ConversationId : (Guid?)null;
		var profileRows = _sidebar.BuildRows( rows, selectedId );
		var children = new List<Blob>
		{
			SidebarRows.BuildActions( actions ),
			Cell.Mount<ProfileSlideInput, ProfileSlide>( new( profile, profileRows ), "profile-rows" ),
		};
		children.AddRange( dialogs );
		if ( HostFolderPrompt.Build( context ) is { } prompt )
			children.Add( prompt );
		if ( BuildHalfGhost() is { } ghost )
			children.Add( ghost );
		ReleaseWorktreeWatches();
		var root = new Container
		{
			Handle = _historyRoot,
			// A split half dragged out of its row follows the pointer anywhere over the sidebar.
			DropTarget = new DropTarget( drop => drop.Data.Value is SplitHalfDrag ? DragEffect.Move : DragEffect.None,
				drop => context.Run( () => UpdateHalfPointer( drop, isOverRow: false ) ) ),
			OnPointerMove = UpdateStrayHalfDrag,
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = "Conversation history",
			FlexGrow = 1,
			MinHeight = 0,
			// The swipe stays inside the sidebar rather than painting over the workspace.
			OverflowX = Overflow.Hidden,
			Children = children,
		};
		return (root, profileRows);
	}

	/// <summary>Adds a project's rows: its heading, then its archived chats while its archive is open, then its chats unless it is collapsed, flat or under a
	/// label per worktree once its repository has a linked worktree or its chats work in several; its tidy confirmation goes to the dialogs, outside the list.</summary>
	/// <param name="project">The project.</param>
	/// <param name="index">Its place among the profile's projects, top first, where dragging its heading moves it from.</param>
	/// <param name="conversations">Its chats and tasks that are not archived.</param>
	/// <param name="archived">Its archived chats.</param>
	/// <param name="rows">The sidebar rows to add to.</param>
	/// <param name="dialogs">The dialogs outside the list to add to.</param>
	private void AddProject( ProjectInfo project, int index, IReadOnlyList<ConversationInfo> conversations, IReadOnlyList<ConversationInfo> archived, List<SidebarRow> rows, List<Blob> dialogs )
	{
		var worktreeActions = Host.IsLocal ? FindWorktreeActions() : null;
		var worktrees = ReadWorktrees( project, worktreeActions );
		var groups = ComputeShownGroups( project, conversations, worktrees );
		var isFlat = groups.All( group => group.IsMain );
		// Chats keep one small inset under every project, with or without an icon, so lists line up from project to project.
		var indent = SidebarRows.ChevronColumn;
		// Each project starts a visibly separate block.
		var start = rows.Count;
		rows.Add( new( "project:" + project.Id, Theme.Current.Spacing, () => BuildProject( project, index, conversations, archived.Count, isFlat, worktrees, worktreeActions ) ) );
		if ( _tidyPlan.Value.ProjectId == project.Id )
			dialogs.Add( BuildTidy( project, _tidyPlan.Value ) );
		if ( _openArchive.Value == project.Id )
			AddArchived( archived, rows, indent );
		if ( !_sidebar.IsCollapsed( project.Id ) )
			AddProjectChats( project, groups, worktrees, worktreeActions, indent, rows, dialogs );
		// The project's heading and chats share one rounded card.
		SidebarRows.MarkCard( rows, start );
	}

	/// <summary>Builds a project's heading (its chevron in the left margin, icon, name that opens its overview, then its tools, pull requests and menu
	/// floating over the row's end on hover), its menu, icon picker and New worktree form; its menu creates and manages worktrees while Worktrees is loaded,
	/// for This PC's projects only. Dragging the name moves the project among the others.</summary>
	private Container BuildProject( ProjectInfo project, int index, IReadOnlyList<ConversationInfo> conversations, int archived, bool isFlat,
		IReadOnlyList<WorktreeEntry>? worktrees, WorktreeActions? worktreeActions )
	{
		var host = Host;
		var isCollapsed = _sidebar.IsCollapsed( project.Id );
		var isTidying = module.IsTidying( project.Id );
		var listed = conversations.Where( conversation => !IsToolTask( conversation ) ).ToArray();
		var hasOverview = context.App.Modules.Any( loaded => loaded.Id == OverviewModuleId );
		var icon = module.Projects.BuildProjectIcon( project, host.Id, SidebarRows.GroupIconSize );
		var order = new RowOrder( "projects", index, dragged => host.Projects.Move( dragged, project.Id ), IsHeading: true );
		var heading = Projects.BuildHeading( project, icon, isCollapsed,
			hasOverview ? $"{project.Name}, open overview{(isTidying ? ", tidying" : "")}" : $"{project.Name}, {(isCollapsed ? "collapsed" : "expanded")}",
			isTidying ? [Cell.Mount<Color, ActivityOrb>( Theme.Current.Accent, "tidying" )] : null,
			// Without the overview, the name folds the project like its chevron, so the heading keeps its layout either way.
			hasOverview ? () => OpenOverview( host, project ) : () => _sidebar.ToggleCollapsed( project.Id ),
			drag: _sidebar.BuildRowDrag( project.Id, order ) );
		// A folded project still shows whether one of its chats works or waits.
		var mark = isCollapsed ? BuildStateMark( listed.Select( conversation => host.Ref( conversation.Id ) ).ToArray() ) : null;
		var tools = isFlat && host.IsLocal ? BuildTools( project, project.Directory, conversations ) : null;
		var pullRequests = host.IsLocal ? BuildPullRequests( project, conversations ) : null;
		var row = _sidebar.BuildHoverRow( project.Id,
		[
			heading,
			BuildEndColumns( project.Id, $"{project.Name} options", tools, pullRequests, mark ),
		], order );
		var children = new List<Blob> { row };
		if ( _sidebar.IsMenuOpen( project.Id ) )
		{
			var entries = new List<MenuEntry>
			{
				new MenuAction( "New chat", () => context.Run( () => module.NewConversation( context.App, host, project.Id ) ) ) { AccessKey = Key.N },
				new MenuAction( "New task", () => context.Run( () => module.NewTask( context.App, host, project.Id ) ) ) { AccessKey = Key.T },
			};
			if ( hasOverview )
				entries.Add( new MenuAction( "Overview", () => context.Run( () => OpenOverview( host, project ) ) ) { AccessKey = Key.O } );
			AddWorktreeEntries( project, worktrees, worktreeActions, entries );
			entries.Add( new MenuSeparator() );
			AddArchiveEntry( project.Id, archived, entries );
			entries.Add( new MenuAction( "Tidy chats", () => context.Run( () => BeginTidy( project ) ) ) { AccessKey = Key.Y } );
			entries.Add( new MenuAction( "Rename", () => context.Run( () => Projects.BeginRename( project ) ) ) { AccessKey = Key.R } );
			entries.Add( new MenuAction( "Change folder…", () => context.Run( () => Projects.BeginChangeFolder( project ) ) ) { AccessKey = Key.F } );
			// A folder's own icon image wins, so an icon is chosen only for a project without one.
			if ( !module.Projects.HasImageIcon( project, host.Id ) )
				entries.Add( new MenuAction( project.Icon is null ? "Set icon…" : "Change icon…", () => context.Run( () => Projects.BeginChooseIcon( project ) ) ) { AccessKey = Key.I } );
			entries.Add( new MenuSeparator() );
			entries.Add( new MenuAction( "Remove project", () => context.Run( () => host.Projects.Delete( project.Id ) ) ) { AccessKey = Key.D, IsDestructive = true } );
			children.Add( BuildTrackedMenu( project.Id, $"{project.Name} options", entries ) );
		}
		if ( Projects.BuildIconPicker( project ) is { } picker )
			children.Add( picker );
		if ( worktreeActions is not null && IsCreatingWorktree( project.Id ) )
			children.Add( BuildNewWorktree( project, worktreeActions ) );

		return SidebarRows.BuildGroup( project.Id, children );
	}

	/// <summary>Builds the header: the host switcher, then New project and the buttons other modules contribute, such as Notifications; under them, the wide
	/// New chat button and the Search button.</summary>
	private Container BuildHeader()
	{
		var theme = Theme.Current;
		var top = new List<Blob>();
		if ( Switcher.BuildRow() is { } switcher )
			top.Add( switcher );
		top.Add( new Container { Key = "header-space", FlexGrow = 1 } );
		top.Add( _sidebar.BuildHeaderButton( SidebarRows.NewFolderGlyph, "New project", () => Projects.BeginCreate( project => module.OpenProject( context.App, Host, project ) ) ) );
		_sidebar.AddContributedHeaderButtons( top );
		return new Container
		{
			Key = "header",
			Gap = theme.Spacing,
			Padding = new Edges( 0, 0, theme.Spacing, 0 ),
			Children =
			[
				new Row { Key = "header-top", AlignItems = AlignItems.Center, Gap = 2, Children = top },
				new Row
				{
					Key = "header-new",
					Gap = theme.Spacing / 2 + 2,
					Children =
					[
						_sidebar.BuildPrimaryAction( "New chat", SidebarRows.AddGlyph, () => module.NewConversation( context.App, Host ) ),
						_sidebar.BuildSearchButton(),
					],
				},
			],
		};
	}

	/// <summary>Opens a project's overview through the Overview module's link: <c>&lt;project&gt;</c> on This PC, <c>&lt;project&gt;@&lt;host&gt;</c> on a paired host.</summary>
	private void OpenOverview( ChatHost host, ProjectInfo project ) =>
		context.App.OpenLink( LoknLinks.Create( OverviewModuleId, "project", host.IsLocal ? project.Id.ToString( "N" ) : $"{project.Id:N}@{host.Id}" ), context.Id );

	/// <summary>Adds the Scratch heading, whose menu shows its archived chats while it has some, and the chats outside projects: the latest few, pinned ones
	/// and the open one, then View all when more are hidden; once expanded, every chat, then Show less.</summary>
	/// <param name="ungrouped">The chats outside projects, pinned first, each group most recent first.</param>
	/// <param name="archived">The archived chats outside projects, most recent first, which show under the heading while their archive is open.</param>
	/// <param name="rows">The sidebar rows to add to.</param>
	private void AddScratch( ConversationInfo[] ungrouped, ConversationInfo[] archived, List<SidebarRow> rows )
	{
		var title = ConversationsModule.ChatsTitle;
		rows.Add( new( "scratch-heading", SidebarRows.RowGap, () => archived.Length == 0 ? (Blob)SidebarRows.BuildSectionHeading( title ) : _sidebar.BuildHoverRow( ScratchMenuId,
		[
			SidebarRows.BuildSectionHeading( title ),
			new Container { FlexGrow = 1 },
			BuildEndColumns( ScratchMenuId, $"{title} options", null, null, null ),
		] ) ) );
		if ( _sidebar.IsMenuOpen( ScratchMenuId ) )
		{
			var entries = new List<MenuEntry>();
			AddArchiveEntry( Guid.Empty, archived.Length, entries );
			rows.Add( new( "scratch-menu", 0, () => BuildTrackedMenu( ScratchMenuId, $"{title} options", entries ) ) );
		}
		if ( _openArchive.Value == Guid.Empty )
			AddArchived( archived, rows, 0 );
		var isExpanded = _isScratchExpanded.Value;
		var selected = module.GetSelected( context.App );
		var host = Host;
		var hidden = 0;
		for ( var index = 0; index < ungrouped.Length; index++ )
		{
			var conversation = ungrouped[index];
			// The index stays the chat's place in the whole list, so dragging still orders it among every chat outside projects.
			var place = index;
			if ( isExpanded || index < ScratchLimit || conversation.IsPinned || host.Ref( conversation.Id ) == selected )
				AddConversation( conversation, place, "", 0, rows );
			else
				hidden++;
		}

		// Expanded, Show less stays only while folding would hide something.
		if ( isExpanded ? ungrouped.Length <= ScratchLimit : hidden == 0 )
			return;
		rows.Add( new( "scratch-toggle", SidebarRows.RowGap, () =>
		{
			var toggle = _sidebar.BuildAction( isExpanded ? "Show less" : $"View all ({ungrouped.Length})", () => _isScratchExpanded.Value = !isExpanded,
				isExpanded ? $"Show fewer {title} chats" : $"View all {ungrouped.Length} {title} chats" );
			toggle.Key = "scratch-toggle";
			toggle.Color = Theme.Current.Muted;
			toggle.FontSize = Theme.Current.FontSize - 1;
			return toggle;
		} ) );
	}

	/// <summary>Adds a list's archive entry to its menu, Show archived (n) or Hide archived, which shows or hides its archived chats under its heading;
	/// nothing when the list has none.</summary>
	/// <param name="list">The project's id, or <see cref="Guid.Empty"/> for the chats outside projects.</param>
	/// <param name="count">How many chats are archived.</param>
	/// <param name="entries">The menu's entries.</param>
	private void AddArchiveEntry( Guid list, int count, List<MenuEntry> entries )
	{
		if ( count == 0 )
			return;

		var isOpen = _openArchive.Value == list;
		entries.Add( new MenuAction( isOpen ? "Hide archived" : $"Show archived ({count})", () => context.Run( () => _openArchive.Value = isOpen ? null : list ) )
		{
			AccessKey = Key.H,
		} );
	}

	/// <summary>Adds a list's archived chats, most recent first, each with how long ago it was used; choosing one brings it back and opens it.</summary>
	/// <param name="archived">The archived chats.</param>
	/// <param name="rows">The rows to add to.</param>
	/// <param name="indent">How far the rows are inset, so their titles line up with the list's chats.</param>
	private void AddArchived( IReadOnlyList<ConversationInfo> archived, List<SidebarRow> rows, int indent )
	{
		var host = Host;
		foreach ( var conversation in archived )
		{
			var chat = host.Ref( conversation.Id );
			rows.Add( new( "archived:" + conversation.Id, SidebarRows.RowGap, () =>
			{
				var restore = _sidebar.BuildAction( $"{conversation.Title} · {ComputeAge( conversation.UpdatedAt )}", () => module.RestoreConversation( context.App, chat ),
					$"Restore {conversation.Title}" );
				restore.Key = "archived:" + conversation.Id;
				restore.Color = Theme.Current.Muted;
				restore.Margin = new Edges( 0, 0, 0, indent );
				return restore;
			} ) );
		}
	}

	/// <summary>Formats how long ago a chat was used, such as 3d or 2w.</summary>
	private static string ComputeAge( DateTimeOffset updated )
	{
		var age = DateTimeOffset.UtcNow - updated;
		return age.TotalDays < 1 ? "today" : age.TotalDays < 14 ? $"{(int)age.TotalDays}d" : age.TotalDays < 60 ? $"{(int)(age.TotalDays / 7)}w" : $"{(int)(age.TotalDays / 30)}mo";
	}

	/// <summary>Builds one selectable task row, the same whether or not the task has a chat, its context menu while open, and its title editor while renaming.</summary>
	/// <remarks>
	/// The title fills the row; the state column on the right shows the thread sewing while the agent works, a dot while it waits for the user, a pin
	/// on a pinned task, and the … button instead while the pointer is on the row or its menu is open. Double-click the title, press F2 on it, or
	/// choose Rename in its menu to rename it in place. Drag it onto another task of its list, pinned or not as it is, to move it there.
	/// </remarks>
	/// <param name="conversation">The task.</param>
	/// <param name="index">The task's place in the list it shows in, top first.</param>
	/// <param name="list">The list it shows in among its project's, such as a worktree's; empty for the only one.</param>
	/// <param name="indent">How far the row is inset, so a project's titles start where its name does.</param>
	private Blob BuildConversation( ConversationInfo conversation, int index, string list = "", int indent = 0 )
	{
		var host = Host;
		var history = host.Store;
		var chat = host.Ref( conversation.Id );
		// Pinned tasks lead, so a task moves only among those pinned as it is, and only within the list it shows in.
		var order = new RowOrder( $"{conversation.ProjectId}:{list}:{conversation.IsPinned}", index,
			dragged => history.MoveConversation( dragged, conversation.Id ),
			// A chat dropped onto this one shows beside it, as Arc's split view does.
			dragged => module.SplitConversations( context.App, host.Ref( dragged ), chat ) );
		var isWorking = history.IsWorking( conversation.Id );
		var isWaiting = !isWorking && _waiting.Contains( chat );
		var isMenuOpen = _sidebar.IsMenuOpen( conversation.Id );
		Blob main;
		if ( _sidebar.IsRenaming( conversation.Id ) )
		{
			main = _sidebar.BuildRenameEntry( conversation.Id, conversation.Title, "Rename task", title =>
			{
				// A typed title is the user's choice, which no generated title replaces.
				if ( history.Find( conversation.Id ) is not null )
					history.RenameConversation( conversation.Id, title );
			} );
		}
		else
		{
			var button = _sidebar.BuildRowButton( conversation.Title, () => module.SelectConversation( context.App, chat ),
				() => _sidebar.BeginRename( conversation.Id, conversation.Title ),
				isWorking ? $"{conversation.Title}, working" : isWaiting ? $"{conversation.Title}, waiting for you"
				: conversation.IsPinned ? $"{conversation.Title}, pinned" : null );
			// Dragged onto a pane, a chat opens there, beside the chat it lands next to; a task without a chat brings the panel its workspace shows.
			Action<Guid, PanelPlacement>? openAt = conversation.HasChat ? ( pane, placement ) => module.OpenConversationAt( context.App, chat, pane, placement )
				: module.CanMoveTaskPanel( context.App, chat ) ? ( pane, placement ) => module.MoveTaskPanel( context.App, chat, pane, placement, isTool: false )
				: null;
			button.DragSource = _sidebar.BuildRowDrag( conversation.Id, order, openAt );
			// A long title stays on one line and fades out at the row's end rather than growing the row; a generated title replacing the first line rolls in.
			// Emoji the user typed in it fall back to the emoji face. The chat's emoji comes first, in a column of its own so titles line up.
			button.Children =
			[
				BuildEmoji( conversation ),
				Cell.Mount<RollingTextInput, RollingText>( new( conversation.Title, Theme.Current.FontSize, Theme.Current.Text ) { FontFamily = ViewStyle.FontFamily, Fade = true }, "title" ),
			];
			main = button;
		}
		// A chat dragged onto this one shows it merged while the pointer stays, as the split it makes when dropped; the row keeps its drop target.
		if ( _sidebar.JoinPreview is var (dragged, onto) && onto == conversation.Id )
			main = BuildJoinPreview( conversation, dragged );

		var mark = isWorking ? BuildWorkingMark() : isWaiting ? BuildWaitingDot() : conversation.IsPinned ? BuildPinMark() : null;
		var row = _sidebar.BuildHoverRow( conversation.Id,
		[
			main,
			BuildStateColumn( conversation.Id, $"{conversation.Title} options", mark, hasMore: false ),
		], order );
		row.Margin = new Edges( 0, 0, 0, indent );
		var children = new List<Blob> { row };
		if ( isMenuOpen )
		{
			var entries = new List<MenuEntry>
			{
				new MenuAction( conversation.IsPinned ? "Unpin" : "Pin", () => context.Run( () => history.SetPinned( conversation.Id, !conversation.IsPinned ) ) ) { AccessKey = Key.P },
				new MenuAction( "Rename", () => context.Run( () => _sidebar.BeginRename( conversation.Id, conversation.Title ) ) ) { AccessKey = Key.R },
				new MenuAction( "Archive", () => context.Run( () => module.ArchiveConversation( context.App, chat ) ) ) { AccessKey = Key.A },
			};
			if ( !conversation.HasChat )
				entries.Add( new MenuAction( "Start a chat here", () => context.Run( () => module.StartChat( context.App, chat ) ) ) { AccessKey = Key.C } );
			entries.Add( new MenuSeparator() );
			entries.Add( new MenuAction( "Delete task", () => context.Run( () => module.DeleteConversation( context.App, chat ) ) ) { AccessKey = Key.D, IsDestructive = true } );
			children.Add( BuildTrackedMenu( conversation.Id, $"{conversation.Title} options", entries ) );
		}

		return new Container
		{
			Key = conversation.Id.ToString(),
			Gap = SidebarRows.RowGap,
			Children = children,
		};
	}

	/// <summary>Defines the width of the column a row's emoji sits in, in logical pixels.</summary>
	private const int EmojiWidth = 18;

	/// <summary>Builds the column before a row's title: the chat's emoji, or, until the model picks one, a muted chat or task glyph.</summary>
	internal static Container BuildEmoji( ConversationInfo conversation ) => new()
	{
		Key = "emoji",
		Width = EmojiWidth,
		FlexShrink = 0,
		AlignItems = AlignItems.Center,
		Children =
		[
			conversation.Emoji is { } emoji
				? new Text { Content = emoji, FontFamily = ViewStyle.FontFamily, FontSize = Theme.Current.FontSize, TextMaxLines = 1 }
				: SidebarRows.BuildIcon( conversation.HasChat ? "\uE8BD" : "\uE9D5" ),
		],
	};
}
