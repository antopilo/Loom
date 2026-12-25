using Goo;
using Lokn.Core;
using Lokn.Modules.Chat;
using Lokn.Modules.Projects;
using Lokn.Modules.Workspaces;

namespace Lokn.Modules.Conversations;

/// <summary>Builds a compact project sidebar and conversation management controls for the host the user is on, under the host switcher.</summary>
internal sealed partial class HistoryContent( PanelContext context, ConversationsModule module ) : PanelContent
{
	/// <summary>Identifies the Scratch heading's row and menu among the sidebar's rows.</summary>
	private static readonly Guid ScratchMenuId = new( "6c1d9f5e-2b7a-4e0b-9d53-5a0f3c2e8b71" );

	/// <summary>Holds the sidebar's row state, such as the hovered row, the open menu and the search, and builds its rows.</summary>
	private readonly SidebarRows _sidebar = new( context );

	/// <summary>Holds what tidying a project's chats would do while the user is asked to confirm it, or <see cref="TidyPlan.None"/> when nobody is asked.</summary>
	private readonly State<TidyPlan> _tidyPlan = new( TidyPlan.None );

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

	/// <summary>Builds the header (host switcher, New project and the contributed buttons, then New chat and Search), then the current host's projects and
	/// loose chats of the active profile in a virtual list that builds only the rows in view.</summary>
	public override Blob Build()
	{
		var profile = context.App.Settings.ActiveProfile;
		var host = _host = module.Hosts.Current;
		var actions = new List<Blob> { context.App.IsCompact ? BuildCompactHeader() : BuildHeader() };
		if ( Switcher.BuildBanner() is { } banner )
			actions.Add( banner );

		// Projects and chats belong to the profile, so only they swipe on a profile switch; the actions above are shared and keep still.
		var worktreeActions = host.IsLocal ? FindWorktreeActions() : null;
		var list = ChatList.Compute( host, profile, module.ComputeWaiting( context.App ), project => ReadWorktrees( project, worktreeActions ) );
		var rows = new List<SidebarRow>();
		var dialogs = new List<Blob>();
		for ( var index = 0; index < list.Projects.Count; index++ )
			AddProject( list.Projects[index], index, worktreeActions, rows, dialogs );

		if ( !list.Scratch.IsEmpty )
		{
			// A line parts the project cards from the chats outside projects.
			if ( list.Projects.Count > 0 && !context.App.IsCompact )
				rows.Add( new( "scratch-separator", Theme.Current.Spacing, SidebarRows.BuildSeparator ) );
			AddScratch( list.Scratch, rows );
		}

		if ( list.IsEmpty )
		{
			var message = host.IsSynced ? "Start a chat or add a project to organize your work." : $"Waiting for {host.Name}'s chats…";
			rows.Add( new( "empty", SidebarRows.RowGap, () => SidebarRows.BuildEmpty( message ) ) );
		}

		// A project's heading is its coordinator's row, so it is the selected one while the coordinator is open.
		var selectedId = module.GetSelected( context.App ) is { } active && active.HostId == host.Id
			? list.Projects.FirstOrDefault( item => item.Coordinator?.Conversation.Id == active.ConversationId )?.Project.Id ?? active.ConversationId
			: (Guid?)null;
		var children = new List<Blob>
		{
			SidebarRows.BuildActions( actions ),
			Cell.Mount<ProfileSlideInput, ProfileSlide>( "profile-rows", new( profile, _sidebar.BuildRows( rows, selectedId ) ) ),
		};
		children.AddRange( dialogs );
		if ( HostFolderPrompt.Build( context ) is { } prompt )
			children.Add( prompt );
		if ( BuildHalfGhost() is { } ghost )
			children.Add( ghost );
		ReleaseWorktreeWatches();
		return new Container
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
	}

	/// <summary>Adds a project's rows: its heading, then its archived chats while its archive is open, then its chats unless it is collapsed, flat or under a
	/// label per worktree once its repository has a linked worktree or its chats work in several; its tidy confirmation goes to the dialogs, outside the list.</summary>
	/// <param name="item">The project and its chats.</param>
	/// <param name="index">Its place among the profile's projects, top first, where dragging its heading moves it from.</param>
	/// <param name="worktreeActions">The worktree operations, or null while Worktrees is not loaded or the host is a paired one.</param>
	/// <param name="rows">The sidebar rows to add to.</param>
	/// <param name="dialogs">The dialogs outside the list to add to.</param>
	private void AddProject( ChatListProject item, int index, WorktreeActions? worktreeActions, List<SidebarRow> rows, List<Blob> dialogs )
	{
		var project = item.Project;
		// A project's chats start at the row's edge, as those outside projects do: their icons line up with its name at rest, their titles with it on hover.
		const int indent = 0;
		var isCompact = context.App.IsCompact;
		// Each project starts a visibly separate block.
		var start = rows.Count;
		rows.Add( new( "project:" + project.Id, isCompact ? Theme.Current.Spacing * 2 : Theme.Current.Spacing, () => BuildProject( item, index, worktreeActions ) ) );
		if ( _tidyPlan.Value.ProjectId == project.Id )
			dialogs.Add( BuildTidy( project, _tidyPlan.Value ) );
		if ( _openArchive.Value == project.Id )
			AddArchived( item.Archived, rows, indent );
		if ( !_sidebar.IsCollapsed( project.Id ) )
		{
			AddCoordinatorAgents( item, indent, rows );
			AddProjectChats( item, worktreeActions, indent, rows, dialogs );
		}
		// The project's heading and chats share one rounded card.
		SidebarRows.MarkCard( rows, start );
	}

	/// <summary>Builds a project's heading, which is its coordinator's row (its chevron on hover, icon, name that opens the coordinator, then its tools,
	/// pull requests and menu floating over the row's end on hover), its menu, icon picker and New worktree form; its menu creates and manages worktrees while
	/// Worktrees is loaded, for This PC's projects only. Dragging the name moves the project among the others, or opens the coordinator on a pane.</summary>
	private Container BuildProject( ChatListProject item, int index, WorktreeActions? worktreeActions )
	{
		var host = Host;
		var project = item.Project;
		var isCollapsed = _sidebar.IsCollapsed( project.Id );
		var isTidying = module.IsTidying( project.Id );
		void Open() => module.OpenCoordinator( context.App, host, project.Id );
		var icon = module.Projects.BuildProjectIcon( project, host.Id, SidebarRows.GroupIconSize );
		var order = new RowOrder( "projects", index, dragged => host.Projects.Move( dragged, project.Id ), IsHeading: true );
		// The heading shows whether the coordinator works or waits, and folded, whether any of the project's chats does; on a phone the mark sits before the
		// heading's trailing chevron.
		var state = isCollapsed ? item.Mark : item.Coordinator is { } coordinator ? coordinator.IsWorking ? ChatMark.Working : coordinator.IsWaiting ? ChatMark.Waiting : ChatMark.None : ChatMark.None;
		var mark = BuildMark( state );
		var isCompact = context.App.IsCompact;
		List<Blob> marks = [.. isTidying ? [Cell.Mount<Color, ActivityOrb>( "tidying", Theme.Current.Accent )] : Array.Empty<Blob>(), .. isCompact && mark is not null ? [mark] : Array.Empty<Blob>()];
		var heading = Projects.BuildHeading( project, icon, isCollapsed,
			$"{project.Name}, open coordinator{(state == ChatMark.Working ? ", working" : state == ChatMark.Waiting ? ", waiting for you" : "")}{(isTidying ? ", tidying" : "")}",
			marks.Count > 0 ? marks : null, Open,
			drag: _sidebar.BuildRowDrag( project.Id, order,
				( pane, placement ) => module.OpenConversationAt( context.App, ConversationsModule.EnsureCoordinator( host, project.Id ), pane, placement ) ) );
		var tools = item.IsFlat && host.IsLocal ? BuildTools( project, project.Directory, item.Tasks ) : null;
		var pullRequests = host.IsLocal ? BuildPullRequests( project, item.Tasks ) : null;
		var row = _sidebar.BuildHoverRow( project.Id,
		[
			heading,
			BuildEndColumns( project.Id, $"{project.Name} options", tools, pullRequests, isCompact ? null : mark ),
		], order );
		var children = new List<Blob> { row };
		if ( _sidebar.IsMenuOpen( project.Id ) )
		{
			var entries = new List<MenuEntry>
			{
				new MenuAction( "Open", () => context.Run( Open ) ) { AccessKey = Key.O },
				new MenuAction( "New task", () => context.Run( () => module.NewTask( context.App, host, project.Id ) ) ) { AccessKey = Key.T },
			};
			AddBriefingEntries( project, entries );
			AddWorktreeEntries( project, item.Worktrees, worktreeActions, entries );
			entries.Add( new MenuSeparator() );
			AddArchiveEntry( project.Id, item.Archived.Count, entries );
			entries.Add( new MenuAction( "Tidy chats", () => context.Run( () => BeginTidy( project ) ) ) { AccessKey = Key.Y } );
			entries.Add( new MenuAction( "Rename", () => context.Run( () => Projects.BeginRename( project ) ) ) { AccessKey = Key.R } );
			entries.Add( new MenuAction( "Change folder…", () => context.Run( () => Projects.BeginChangeFolder( project ) ) ) { AccessKey = Key.F } );
			// A folder's own icon image wins, so an icon is chosen only for a project without one.
			if ( !module.Projects.HasImageIcon( project, host.Id ) )
				entries.Add( new MenuAction( project.Icon is null ? "Set icon…" : "Change icon…", () => context.Run( () => Projects.BeginChooseIcon( project ) ) ) { AccessKey = Key.I } );
			entries.Add( new MenuSeparator() );
			if ( item.Coordinator is { } started )
				entries.Add( new MenuAction( "Delete coordinator chat", () => context.Run( () => module.DeleteConversation( context.App, started.Chat ) ) ) { AccessKey = Key.C, IsDestructive = true } );
			entries.Add( new MenuAction( "Remove project", () => context.Run( () => host.Projects.Delete( project.Id ) ) ) { AccessKey = Key.D, IsDestructive = true } );
			children.Add( _sidebar.BuildMenu( project.Id, $"{project.Name} options", entries ) );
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
		top.Add( _sidebar.BuildHeaderButton( SidebarRows.NewFolderGlyph, "New project", () => Projects.BeginCreate( project => module.OpenCoordinator( context.App, Host, project.Id ) ) ) );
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

	/// <summary>Adds the Scratch heading, whose menu shows its archived chats while it has some, and the chats outside projects: the latest few, pinned ones
	/// and the open one, then View all when more are hidden; once expanded, every chat, then Show less.</summary>
	/// <param name="scratch">The chats outside projects and their archive.</param>
	/// <param name="rows">The sidebar rows to add to.</param>
	private void AddScratch( ChatListScratch scratch, List<SidebarRow> rows )
	{
		var title = ConversationsModule.ChatsTitle;
		var archived = scratch.Archived;
		var chats = scratch.Chats;
		var isCompact = context.App.IsCompact;
		rows.Add( new( "scratch-heading", isCompact ? Theme.Current.Spacing * 2 : SidebarRows.RowGap, () => archived.Count == 0 ? (Blob)SidebarRows.BuildSectionHeading( title ) : _sidebar.BuildHoverRow( ScratchMenuId,
		[
			SidebarRows.BuildSectionHeading( title ),
			new Container { FlexGrow = 1 },
			BuildEndColumns( ScratchMenuId, $"{title} options", null, null, null ),
		] ) ) );
		if ( _sidebar.IsMenuOpen( ScratchMenuId ) )
		{
			var entries = new List<MenuEntry>();
			AddArchiveEntry( Guid.Empty, archived.Count, entries );
			rows.Add( new( "scratch-menu", 0, () => _sidebar.BuildMenu( ScratchMenuId, $"{title} options", entries ) ) );
		}
		// On a phone the chats outside projects, with their archive and View all, are one inset card under their section header.
		var start = rows.Count;
		if ( _openArchive.Value == Guid.Empty )
			AddArchived( archived, rows, 0 );
		var isExpanded = _isScratchExpanded.Value;
		var selected = module.GetSelected( context.App ) is { } chosen && chosen.HostId == Host.Id ? chosen.ConversationId : (Guid?)null;
		var shown = scratch.ComputeShown( isExpanded, selected );
		// The index stays the chat's place in the whole list, so dragging still orders it among every chat outside projects.
		foreach ( var index in shown )
			AddConversation( chats[index], index, "", 0, rows );

		// Expanded, Show less stays only while folding would hide something.
		if ( isExpanded ? chats.Count > ChatListScratch.Limit : shown.Count < chats.Count )
		{
			rows.Add( new( "scratch-toggle", SidebarRows.RowGap, () =>
			{
				var toggle = _sidebar.BuildAction( isExpanded ? "Show less" : $"View all ({chats.Count})", () => _isScratchExpanded.Value = !isExpanded,
					isExpanded ? $"Show fewer {title} chats" : $"View all {chats.Count} {title} chats" );
				toggle.Key = "scratch-toggle";
				toggle.Color = Theme.Current.Muted;
				toggle.FontSize = Theme.Current.FontSize - 1;
				if ( isCompact )
					ApplyCompactToggle( toggle );
				return toggle;
			} ) );
		}
		if ( isCompact )
			SidebarRows.MarkCard( rows, start );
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
				// On a phone an archived chat's title lines up with the titles past the icon column.
				restore.Margin = new Edges( 0, 0, 0, context.App.IsCompact ? SidebarRows.CompactIconColumn + Theme.Current.Spacing : indent );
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
	/// <param name="item">The task's row.</param>
	/// <param name="index">The task's place in the list it shows in, top first.</param>
	/// <param name="list">The list it shows in among its project's, such as a worktree's; empty for the only one.</param>
	/// <param name="indent">How far the row is inset, so a project's titles start where its name does.</param>
	private Blob BuildConversation( ChatListRow item, int index, string list = "", int indent = 0 )
	{
		var host = Host;
		var history = host.Store;
		var conversation = item.Conversation;
		var chat = item.Chat;
		// Pinned tasks lead, so a task moves only among those pinned as it is, and only within the list it shows in.
		var order = new RowOrder( $"{conversation.ProjectId}:{list}:{conversation.IsPinned}", index,
			dragged => history.MoveConversation( dragged, conversation.Id ),
			// A chat dropped onto this one shows beside it, as Arc's split view does.
			dragged => module.SplitConversations( context.App, host.Ref( dragged ), chat ) );
		var mark = item.Mark;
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
				mark == ChatMark.Working ? $"{conversation.Title}, working" : mark == ChatMark.Waiting ? $"{conversation.Title}, waiting for you"
				: mark == ChatMark.Pinned ? $"{conversation.Title}, pinned" : null );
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
				Cell.Mount<RollingTextInput, RollingText>( "title", new( conversation.Title, Theme.Current.FontSize, Theme.Current.Text ) { FontFamily = ViewStyle.FontFamily, Fade = true } ),
			];
			main = button;
		}
		// A chat dragged onto this one shows it merged while the pointer stays, as the split it makes when dropped; the row keeps its drop target.
		if ( _sidebar.JoinPreview is var (dragged, onto) && onto == conversation.Id )
			main = BuildJoinPreview( conversation, dragged );

		var row = _sidebar.BuildHoverRow( conversation.Id,
		[
			main,
			BuildStateColumn( conversation.Id, $"{conversation.Title} options", BuildMark( mark ), hasMore: false ),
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
			children.Add( _sidebar.BuildMenu( conversation.Id, $"{conversation.Title} options", entries ) );
		}

		return new Container
		{
			Key = conversation.Id.ToString(),
			Gap = SidebarRows.RowGap,
			Children = children,
		};
	}

	/// <summary>Builds the column before a row's title: the chat's emoji, or, until the model picks one, a muted chat or task glyph.</summary>
	internal static Container BuildEmoji( ConversationInfo conversation ) => new()
	{
		Key = "emoji",
		Width = ViewStyle.IsCompact ? SidebarRows.CompactIconColumn : SidebarRows.IconColumn,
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
