using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;
using Lokn.Modules.Chat;
using Lokn.Modules.Git;
using Lokn.Modules.Projects;
using Lokn.Modules.Workspaces;

namespace Lokn.Modules.Conversations;

/// <summary>Lists a project's chats under its git worktrees, and creates, opens and removes worktrees through the <see cref="WorktreeActions"/> the Worktrees module contributes.</summary>
/// <remarks>
/// With those actions loaded, a project's chats list under a label per worktree they work in, in git's order; a worktree without chats is
/// left out. Without them, chats group by the folders they work in the same way. The listing is read again after Worktrees creates or removes
/// a worktree from anywhere (sidebar, panel or tool) and when the main checkout's git state changes while its label shows; nothing polls.
/// A label whose folder stops being a worktree, as when git removed it from a shell, moves its chats back to the main checkout.
/// </remarks>
internal sealed partial class HistoryContent
{
	/// <summary>Holds the git watches of the folders worktree headings name, by folder, for their branch.</summary>
	private readonly Dictionary<string, GitWatch> _worktreeWatches = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Collects the folders the current build's worktree headings name, so watches of folders no longer shown stop.</summary>
	private readonly HashSet<string> _shownWorktrees = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Holds the latest worktree listing of each project's repository, by project directory.</summary>
	private readonly Dictionary<string, WorktreeListing> _listings = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Counts finished listings, so the sidebar rebuilds when one arrives.</summary>
	private readonly State<int> _listingVersion = new( 0 );

	/// <summary>Tracks the project whose New worktree form is open, or <see cref="Guid.Empty"/>.</summary>
	private readonly State<Guid> _worktreeForm = new( Guid.Empty );

	/// <summary>Retains the branch typed for a new worktree.</summary>
	private readonly State<string> _worktreeBranch = new( "" );

	/// <summary>Retains where a new worktree's branch starts, or empty for the main checkout's commit.</summary>
	private readonly State<string> _worktreeStart = new( "" );

	/// <summary>Tracks the worktree whose removal waits for the user's confirmation, or empty.</summary>
	private readonly State<string> _removingWorktree = new( "" );

	/// <summary>Holds why the last worktree creation or removal failed, shown in its form or confirmation; empty when it did not.</summary>
	private readonly State<string> _worktreeError = new( "" );

	/// <summary>Tracks whether a worktree is being created or removed, which disables the buttons that would start another.</summary>
	private readonly State<bool> _isWorktreeBusy = new( false );

	/// <summary>Stops watching every worktree heading's folder when the sidebar closes.</summary>
	public override void Closed()
	{
		foreach ( var watch in _worktreeWatches.Values )
			watch.Dispose();
		_worktreeWatches.Clear();
	}

	/// <summary>Finds the worktree operations the Worktrees module contributes, or null while it is not loaded.</summary>
	private WorktreeActions? FindWorktreeActions() => context.App.Extensions.Get<WorktreeActions>( WorktreeActions.Point ).FirstOrDefault();

	/// <summary>Groups a project's chats by the folder they work in: the linked worktrees that hold chats, in git's order when the listing is known, then
	/// the other worktrees its chats work in, in the order their first chat is listed, then the project's own directory when chats work there.</summary>
	/// <param name="project">The project.</param>
	/// <param name="conversations">The project's chats in the order the sidebar lists them, which each group keeps.</param>
	/// <param name="worktrees">The working trees of the project's repository, or null when they are not known.</param>
	internal static IReadOnlyList<WorktreeGroup> ComputeWorktreeGroups( ProjectInfo project, IReadOnlyList<ConversationInfo> conversations, IReadOnlyList<WorktreeEntry>? worktrees = null )
	{
		// The checkout the project's directory is in (the main one, or the project lies in a linked one) is the project's own group.
		WorktreeEntry[] listed = worktrees is not null && worktrees.Any( worktree => !worktree.IsMain )
			? [.. worktrees.Where( worktree => !IsInside( project.Directory, worktree.Path ) )]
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

	/// <summary>Gets the working trees of a project's repository from the latest listing, and lists them again when Worktrees created or removed one
	/// or the main checkout's watched git state changed; null without Worktrees or before the first listing, and empty outside a repository.</summary>
	private IReadOnlyList<WorktreeEntry>? ReadWorktrees( ProjectInfo project, WorktreeActions? actions )
	{
		if ( actions is null )
			return null;

		_ = _listingVersion.Value;
		var key = NormalizeFolder( project.Directory );
		var version = actions.ReadVersion();
		var state = _worktreeWatches.GetValueOrDefault( key )?.State;
		var listing = _listings.GetValueOrDefault( key );
		if ( listing is null || !listing.IsLoading && (listing.Version != version || !ReferenceEquals( listing.State, state )) )
		{
			_listings[key] = new( version, state, listing?.Worktrees, IsLoading: true );
			_ = UpdateListingAsync( key, actions, version, state );
		}

		return listing?.Worktrees;
	}

	/// <summary>Lists a repository's working trees off the UI thread and keeps the result; a folder outside any repository lists none.</summary>
	private async Task UpdateListingAsync( string key, WorktreeActions actions, int version, GitState? state )
	{
		IReadOnlyList<WorktreeEntry> worktrees;
		try
		{
			worktrees = await Task.Run( () => actions.ListAsync( key, context.Lifetime ) ).ConfigureAwait( false );
		}
		catch ( OperationCanceledException )
		{
			return;
		}
		catch ( Exception error ) when ( error is not OutOfMemoryException )
		{
			worktrees = [];
		}

		context.Post( () =>
		{
			_listings[key] = new( version, state, worktrees, IsLoading: false );
			_listingVersion.Value++;
		} );
	}

	/// <summary>Adds a project's chats below its heading, its tools' tasks left out: flat while they all work in the project's own directory, otherwise under a
	/// label per worktree, the main checkout last, each with its tools and menu; a worktree's removal confirmation goes to the dialogs, outside the list.</summary>
	/// <param name="project">The project.</param>
	/// <param name="groups">The project's chats by worktree, from <see cref="ComputeShownGroups"/>.</param>
	/// <param name="worktrees">The working trees of the project's repository, or null when they are not known.</param>
	/// <param name="actions">The worktree operations, or null while Worktrees is not loaded or the host is a paired one.</param>
	/// <param name="indent">How far the flat list's rows are inset, such as <see cref="SidebarRows.ChildIndent"/>.</param>
	/// <param name="rows">The rows to add to.</param>
	/// <param name="dialogs">The dialogs to add to, shown outside the list.</param>
	private void AddProjectChats( ProjectInfo project, IReadOnlyList<WorktreeGroup> groups, IReadOnlyList<WorktreeEntry>? worktrees, WorktreeActions? actions, int indent,
		List<SidebarRow> rows, List<Blob> dialogs )
	{
		// A paired host's worktrees are grouped by the folder its chats work in: its disk and its Worktrees panel are not this PC's, so neither the git
		// listing nor the worktree actions apply there.
		var isLocal = Host.IsLocal;
		if ( groups.All( group => group.IsMain ) )
		{
			AddChats( groups.SelectMany( group => group.Conversations ), "", indent, rows );
			return;
		}

		var mainPath = worktrees?.FirstOrDefault( worktree => worktree.IsMain )?.Path ?? project.Directory;
		foreach ( var group in groups )
		{
			var id = ComputeWorktreeId( group.Directory );
			var name = ComputeWorktreeName( group.Directory );
			if ( isLocal && !group.IsMain && IsWorktreeGone( group.Directory ) )
				context.Post( () => Local.Store.ReleaseWorktree( group.Directory, mainPath ) );
			rows.Add( new( $"worktree:{project.Id}:{id}", SidebarRows.RowGap, () =>
			{
				var children = new List<Blob> { BuildWorktreeHeading( project, group, id, name ) };
				if ( isLocal && _sidebar.IsMenuOpen( id ) )
				{
					var isCheckout = group.IsMain || ConversationStore.IsSameFolder( group.Directory, mainPath );
					children.Add( BuildWorktreeMenu( project, group, id, name, isCheckout ? null : actions ) );
				}
				return SidebarRows.BuildGroup( id, children );
			} ) );
			if ( actions is not null && _removingWorktree.Value.Length > 0 && ConversationStore.IsSameFolder( _removingWorktree.Value, group.Directory ) )
				dialogs.Add( BuildRemoveWorktree( project, group, name, actions, mainPath ) );
			// Worktree labels keep the icon column for their branch icon, so their chats line up with them.
			AddChats( group.Conversations, group.Directory, SidebarRows.ChildIndent, rows );
		}
	}

	/// <summary>Adds a list's chats inset under their project's name, its tools' tasks left out; each keeps its place among the listed ones for dragging.</summary>
	/// <remarks>Chats a workspace shows side by side merge into one row split in two, as Arc shows a split view, at the place of the first of them, whether
	/// or not that workspace is on screen; their own rows give way to it.</remarks>
	/// <param name="indent">How far the rows are inset, such as <see cref="SidebarRows.ChildIndent"/>.</param>
	private void AddChats( IEnumerable<ConversationInfo> conversations, string list, int indent, List<SidebarRow> rows )
	{
		var listed = conversations.Where( conversation => !IsToolTask( conversation ) ).ToList();
		var splits = module.ComputeSplits( context.App )
			.Select( split => split.Where( shown => shown.Chat.HostId == Host.Id && listed.Any( conversation => conversation.Id == shown.Chat.ConversationId ) ).ToList() )
			.Where( split => split.Count >= 2 ).ToList();
		var added = new HashSet<int>();
		var index = 0;
		foreach ( var conversation in listed )
		{
			var place = index++;
			var at = splits.FindIndex( split => split.Any( shown => shown.Chat.ConversationId == conversation.Id ) );
			if ( at >= 0 )
			{
				if ( added.Add( at ) )
				{
					var pair = splits[at].Select( shown => (listed.First( item => item.Id == shown.Chat.ConversationId ), shown.PanelId) ).ToList();
					rows.Add( new( $"split:{list}:{pair[0].Item2:N}", SidebarRows.RowGap, () => BuildSplitRow( pair, indent ) ) );
				}
				continue;
			}
			AddConversation( conversation, place, list, indent, rows );
		}
	}

	/// <summary>Defines how long a split row's halves take to slide as one leaves or returns, in milliseconds.</summary>
	private const double SplitSlideMs = 160;

	/// <summary>Defines the inset of a split row's halves from its edge, in logical pixels.</summary>
	private const int SplitInset = 3;

	/// <summary>Holds the split half being dragged, by its panel, or empty while none is.</summary>
	private readonly State<Guid> _draggedHalf = new( Guid.Empty );

	/// <summary>Reports whether the dragged half is over its split row, where letting go keeps it in the split.</summary>
	private readonly State<bool> _isHalfInside = new( true );

	/// <summary>Identifies a split half being dragged out of its row.</summary>
	/// <param name="PanelId">The half's panel.</param>
	/// <param name="Title">The half's chat title, which its ghost shows while it follows the pointer.</param>
	private sealed record SplitHalfDrag( Guid PanelId, string Title );

	/// <summary>Targets the sidebar's list, so the dragged half's ghost is placed in its coordinates.</summary>
	private readonly ElementHandle _historyRoot = new();

	/// <summary>Holds where the pointer is in the window while a split half is dragged over the sidebar but out of its row, or null.</summary>
	private readonly State<Point?> _halfPointer = new( null );

	/// <summary>Stores the dragged half's title for its ghost.</summary>
	private string _halfTitle = "";

	/// <summary>Follows a dragged split half: over its row it is back in the split; elsewhere over the sidebar its ghost follows the pointer.</summary>
	private void UpdateHalfPointer( DragEvent drop, bool isOverRow )
	{
		if ( drop.Data.Value is not SplitHalfDrag dragged )
			return;
		_halfTitle = dragged.Title;
		if ( isOverRow )
		{
			// The row's own target sees the pointer first; leaving it hands over to the list's target, which follows on.
			if ( drop.Kind != DragEventKind.Leave )
				_halfPointer.Value = null;
			if ( _isHalfInside.Value != (drop.Kind != DragEventKind.Leave) )
				_isHalfInside.Value = drop.Kind != DragEventKind.Leave;
			return;
		}
		Point? at = drop.Kind is DragEventKind.Leave or DragEventKind.Drop ? null : drop.WindowPosition;
		if ( _halfPointer.Value != at )
			_halfPointer.Value = at;
	}

	/// <summary>Ends a split half's drag: the row shows both halves again and the ghost goes.</summary>
	private void EndHalfDrag() => (_draggedHalf.Value, _isHalfInside.Value, _halfPointer.Value) = (Guid.Empty, true, null);

	/// <summary>Clears a lingering split half drag once the pointer moves over the sidebar with no button held.</summary>
	private void UpdateStrayHalfDrag( PointerEvent pointer )
	{
		if ( _draggedHalf.Value != Guid.Empty && pointer.Buttons == default )
			context.Run( EndHalfDrag );
	}

	/// <summary>Builds the dragged half's ghost at the pointer while it is out of its row: its tile lifted over the list, held level, so nothing overlaps it.</summary>
	private Blob? BuildHalfGhost()
	{
		if ( _halfPointer.Value is not { } at || _draggedHalf.Value == Guid.Empty || _historyRoot.BorderBox is not { Width: > 0 } box )
			return null;
		var theme = Theme.Current;
		var width = Math.Max( 80, box.Width - SidebarRows.ChildIndent - SidebarRows.ContentPadding );
		var height = theme.ControlHeight;
		var tile = BuildSplitTile( "ghost", _halfTitle, true, () => { } );
		tile.FlexGrow = 0;
		return new Container
		{
			Key = "half-ghost",
			Position = PositionType.Absolute,
			// Held level in the list's column, as a row being dragged is; only its height follows the pointer.
			Left = SidebarRows.ChildIndent,
			Top = at.Y - box.Y - height / 2,
			Width = width,
			Height = height,
			HitTestSelf = false,
			BorderRadius = theme.Radius,
			BackgroundColor = theme.Hover,
			BoxShadow = new BoxShadow { OffsetY = 4, Blur = 12, Color = Color.Black.WithOpacity( 0.35 ) },
			Transform = new Transform { Scale = 1.02 },
			Children = [Cell.Mount<RevealInput, Reveal>( new( tile, true ), "ghost-in" )],
		};
	}

	/// <summary>Builds one row split into a half per chat shown side by side; clicking a half focuses its chat, and dragging a half out of the row takes
	/// its chat out of the split, the row showing it gone while the pointer is outside and back while it returns.</summary>
	private Blob BuildSplitRow( IReadOnlyList<(ConversationInfo Conversation, Guid PanelId)> chats, int indent )
	{
		var theme = Theme.Current;
		var active = context.App.Panels.ActivePanelId;
		var leaving = _isHalfInside.Value ? Guid.Empty : _draggedHalf.Value;
		var halves = new List<Blob>();
		// The dragged half stays mounted while it is out of the row, only shrunk to nothing: removing it ended the drag Goo runs from it, so a half
		// could never be dragged out. The halves slide as it leaves and comes back.
		var motion = new LayoutTransition( TimeSpan.FromMilliseconds( SplitSlideMs ), Easing.EaseOut );
		foreach ( var (conversation, panelId) in chats )
		{
			var isLeaving = panelId == leaving;
			if ( halves.Count > 0 )
				halves.Add( new Container { Key = "gap:" + panelId, Width = isLeaving ? 0 : 4, FlexShrink = 0, LayoutTransition = motion } );
			// A half opens the workspace that holds the split, wherever it is, and focuses that chat in it.
			var half = BuildSplitTile( "half:" + panelId, conversation.Title, panelId == active,
				() => module.SelectConversation( context.App, Host.Ref( conversation.Id ) ) );
			half.DragSource = new DragSource( _ =>
			{
				context.Run( () => (_draggedHalf.Value, _isHalfInside.Value) = (panelId, true) );
				return new DragData( new SplitHalfDrag( panelId, conversation.Title ), DragEffect.Move );
			}, _ => context.Run( () =>
			{
				// The drag's look ends first, so a failing close cannot leave the row showing one half in its frame.
				var isOut = !_isHalfInside.Value && _draggedHalf.Value == panelId;
				EndHalfDrag();
				// Let go outside the row, the chat leaves the split: its panel closes and the other chat fills the space; the chat stays in the list.
				if ( isOut )
					context.App.Panels.Close( panelId );
			} ) );
			half.LayoutTransition = motion;
			if ( isLeaving )
			{
				half.FlexGrow = 0;
				half.Padding = 0;
				half.Opacity = 0;
			}
			halves.Add( half );
		}
		return BuildSplitFrame( "split:" + chats[0].PanelId.ToString( "N" ), indent, chats.Any( item => item.PanelId == active ), halves, new DropTarget(
			drop => drop.Data.Value is SplitHalfDrag ? DragEffect.Move : DragEffect.None,
			drop => context.Run( () => UpdateHalfPointer( drop, isOverRow: true ) ) ) );
	}

	/// <summary>Builds the split row's frame, as Arc draws it, set around its tiles rather than inside a plain row's box, so each title keeps a plain
	/// row's height and starts where other titles do. Focused it is lit; otherwise only a hairline outlines it, so its two tiles read as a pair and not
	/// as one lit row like the selected chat.</summary>
	private static Row BuildSplitFrame( string key, int indent, bool isFocused, List<Blob> halves, DropTarget? drop = null ) => new()
	{
		Key = key,
		AccessibilityRole = AccessibilityRole.Group,
		AccessibilityName = isFocused ? "Chats side by side, focused" : "Chats side by side",
		Height = Theme.Current.ControlHeight + SplitInset * 2,
		// Reaching out by its inset on every side keeps the tiles where a plain row's text sits, and the list's spacing unchanged.
		Margin = new Edges( -SplitInset, -SplitInset, -SplitInset, indent - SplitInset ),
		Padding = SplitInset,
		BorderRadius = Theme.Current.Radius + SplitInset,
		BackgroundColor = isFocused ? Theme.Current.Hover : Color.Transparent,
		BorderWidth = isFocused ? 0 : Theme.Current.BorderWidth,
		BorderColor = Theme.Current.Border,
		AlignItems = AlignItems.Stretch,
		DropTarget = drop,
		Children = halves,
	};

	/// <summary>Builds one half of a split row: the chat's title on its own tile, as Arc draws it. The focused chat's tile is lit; the other halves keep a
	/// faint tile and muted title, so even an unfocused split shows its two halves.</summary>
	private Button BuildSplitTile( string key, string title, bool isActive, Action click )
	{
		var theme = Theme.Current;
		return new Button
		{
			Key = key,
			FlexGrow = 1,
			FlexBasis = 0,
			MinWidth = 0,
			Padding = new Edges( 0, theme.Spacing ),
			// Nested in the row's padding, so the tile's corners follow the row's.
			BorderRadius = theme.Radius,
			BackgroundColor = theme.Text.WithOpacity( isActive ? 0.1 : 0.045 ),
			HoverStyle = new Style { BackgroundColor = theme.Text.WithOpacity( isActive ? 0.12 : 0.08 ) },
			Cursor = Cursor.Pointer,
			AccessibilityName = isActive ? $"{title}, active in split" : $"{title}, in split",
			OnClick = () => context.Run( click ),
			FlexDirection = FlexDirection.Row,
			AlignItems = AlignItems.Center,
			Children =
			[
				SidebarFade.Apply( new Text { Content = title, Color = isActive ? theme.Text : theme.Muted, MinWidth = 0, FlexShrink = 1, TextWrap = TextWrap.NoWrap } ),
			],
		};
	}

	/// <summary>Builds a chat's row content as it would look merged with the chat dragged onto it: both titles side by side, the dragged one lit.</summary>
	private Row BuildJoinPreview( ConversationInfo conversation, Guid dragged ) => new()
	{
		Key = "join-preview",
		FlexGrow = 1,
		MinWidth = 0,
		Margin = -SplitInset,
		Padding = SplitInset,
		BorderRadius = Theme.Current.Radius + SplitInset,
		BackgroundColor = Theme.Current.Hover,
		AlignItems = AlignItems.Stretch,
		Children =
		[
			BuildSplitTile( "half:" + conversation.Id, conversation.Title, false, () => { } ),
			new Container { Width = 4, FlexShrink = 0 },
			BuildSplitTile( "half:" + dragged, Host.Store.Find( dragged )?.Title ?? "", true, () => { } ),
		],
	};

	/// <summary>Builds the label of a worktree: a branch icon in the project icon's column, its branch or folder name, then on This PC its tools, and its …
	/// button on hover.</summary>
	private Row BuildWorktreeHeading( ProjectInfo project, WorktreeGroup group, Guid id, string name )
	{
		var theme = Theme.Current;
		var row = _sidebar.BuildHoverRow( id,
		[
			new Row
			{
				FlexGrow = 1,
				MinWidth = 0,
				AlignItems = AlignItems.Center,
				Gap = theme.Spacing / 2,
				// The branch icon sits in the project icon's column, so the name starts where chat titles do.
				Padding = new Edges( 0, 0, 0, SidebarRows.ChevronColumn + theme.Spacing / 2 ),
				Children =
				[
					new Container
					{
						Width = SidebarRows.GroupIconSize,
						FlexShrink = 0,
						AlignItems = AlignItems.Center,
						Children = [SidebarRows.BuildIcon( WorktreeGlyph )],
					},
					new Text
					{
						Key = $"worktree:{group.Directory}",
						Content = name,
						Color = theme.Muted,
						FontSize = theme.FontSize - 1,
						FlexShrink = 1,
						MinWidth = 0,
						TextWrap = TextWrap.NoWrap,
						TextTrimming = TextTrimming.Ellipsis,
						AccessibilityName = group.IsMain ? $"Main checkout, {name}" : $"Worktree {name}",
					},
				],
			},
			BuildEndColumns( id, $"{name} options", Host.IsLocal ? BuildTools( project, group.Directory, group.Conversations ) : null, null, null ),
		] );
		row.Height = WorktreeRowHeight;
		return row;
	}

	/// <summary>Builds a worktree label's menu: New chat, New task and Open folder, then Remove worktree while Worktrees is loaded, greyed out for the main checkout.</summary>
	/// <param name="project">The project.</param>
	/// <param name="group">The worktree.</param>
	/// <param name="id">The label's row.</param>
	/// <param name="name">The worktree's name.</param>
	/// <param name="removal">The operations that remove it, or null when it cannot be removed here.</param>
	private Blob BuildWorktreeMenu( ProjectInfo project, WorktreeGroup group, Guid id, string name, WorktreeActions? removal )
	{
		var entries = new List<MenuEntry>
		{
			new MenuAction( "New chat", () => context.Run( () => module.NewConversation( context.App, Local, project.Id, group.Directory ) ) ) { AccessKey = Key.N },
			new MenuAction( "New task", () => context.Run( () => module.NewTask( context.App, Local, project.Id, worktree: group.Directory ) ) ) { AccessKey = Key.T },
			new MenuAction( "Open folder", () => context.Run( () => OpenFolder( group.Directory ) ) ) { AccessKey = Key.O },
		};
		if ( FindWorktreeActions() is not null )
		{
			entries.Add( new MenuSeparator() );
			entries.Add( new MenuAction( "Remove worktree", () => context.Run( () => BeginRemoveWorktree( group.Directory ) ) )
			{
				AccessKey = Key.D,
				IsDestructive = true,
				IsEnabled = removal is not null,
			} );
		}

		return BuildTrackedMenu( id, $"{name} options", entries );
	}

	/// <summary>Asks the user, in a dialog, to confirm removing a worktree.</summary>
	private void BeginRemoveWorktree( string directory )
	{
		_sidebar.CloseMenu();
		_worktreeError.Value = "";
		_removingWorktree.Value = directory;
	}

	/// <summary>Builds the removal dialog: what removing deletes and keeps, git's refusal when it refused, and Cancel and Remove; it stays open while git works.</summary>
	private Blob BuildRemoveWorktree( ProjectInfo project, WorktreeGroup group, string name, WorktreeActions actions, string mainPath )
	{
		var moved = group.Conversations.Count switch
		{
			0 => "",
			1 => " Its chat moves back to the main checkout.",
			var count => $" Its {count} chats move back to the main checkout.",
		};
		var isBusy = _isWorktreeBusy.Value;
		return BuildTrackedDialog( new( context.App, $"Remove the worktree {name}?",
			$"Its folder is deleted and its branch is kept.{moved}", isBusy ? "Removing…" : "Remove",
			() => context.Run( () => ConfirmRemoveWorktree( project, group.Directory, actions, mainPath ) ),
			() => context.Run( CancelRemoveWorktree ) )
		{
			IsBusy = isBusy,
			Error = _worktreeError.Value.Length > 0 ? _worktreeError.Value : null,
		}, "remove-worktree" );
	}

	/// <summary>Closes the removal dialog, unless git is removing the worktree now.</summary>
	private void CancelRemoveWorktree()
	{
		if ( _isWorktreeBusy.Value )
			return;

		_removingWorktree.Value = "";
		_worktreeError.Value = "";
	}

	/// <summary>Removes a worktree as confirmed; once git removed it, its chats move back to the main checkout, and when git refuses, as with uncommitted changes, nothing changes and its reason shows.</summary>
	private void ConfirmRemoveWorktree( ProjectInfo project, string path, WorktreeActions actions, string mainPath )
	{
		if ( _isWorktreeBusy.Value )
			return;

		_ = UpdateWorktreeAsync( async () =>
		{
			await actions.RemoveAsync( project.Directory, path, context.Lifetime ).ConfigureAwait( false );
			return path;
		}, removed =>
		{
			Local.Store.ReleaseWorktree( removed, mainPath );
			_removingWorktree.Value = "";
		} );
	}

	/// <summary>Adds the project menu's worktree entries while Worktrees is loaded and the project is in a repository: New worktree… and Manage worktrees.</summary>
	private void AddWorktreeEntries( ProjectInfo project, IReadOnlyList<WorktreeEntry>? worktrees, WorktreeActions? actions, List<MenuEntry> entries )
	{
		if ( actions is null || worktrees is not { Count: > 0 } )
			return;

		entries.Add( new MenuAction( "New worktree…", () => context.Run( () => BeginNewWorktree( project.Id ) ) ) { AccessKey = Key.W } );
		entries.Add( new MenuAction( "Manage worktrees", () => context.Run( () => actions.OpenManager( context.App, project.Directory ) ) ) { AccessKey = Key.M } );
	}

	/// <summary>Opens the New worktree form under a project's heading, empty.</summary>
	private void BeginNewWorktree( Guid projectId )
	{
		_sidebar.CloseMenu();
		_worktreeBranch.Value = "";
		_worktreeStart.Value = "";
		_worktreeError.Value = "";
		_worktreeForm.Value = projectId;
	}

	/// <summary>Closes the New worktree form.</summary>
	private void CancelWorktreeAction()
	{
		_worktreeForm.Value = Guid.Empty;
		_worktreeError.Value = "";
	}

	/// <summary>Reports whether a project's New worktree form is open, subscribing the building view.</summary>
	private bool IsCreatingWorktree( Guid projectId ) => _worktreeForm.Value == projectId;

	/// <summary>Builds the New worktree form under a project's heading: the branch, where a new branch starts, git's refusal when it refused, and Cancel and Create; Escape cancels.</summary>
	private Container BuildNewWorktree( ProjectInfo project, WorktreeActions actions )
	{
		var theme = Theme.Current;
		var isBusy = _isWorktreeBusy.Value;
		var children = new List<Blob>
		{
			new TextEntry
			{
				Key = "worktree-branch",
				AutoFocus = true,
				Value = _worktreeBranch.Value,
				Placeholder = "Branch",
				AccessibilityName = "New worktree branch",
				MinHeight = theme.ControlHeight,
				OnChange = value => context.Run( () => _worktreeBranch.Value = value ),
				OnSubmit = _ => context.Run( () => CreateWorktree( project, actions ) ),
				OnKeyDown = e =>
				{
					if ( !e.Is( Key.Escape, KeyModifiers.None ) )
						return false;
					context.Run( CancelWorktreeAction );
					return true;
				},
			},
			new TextEntry
			{
				Key = "worktree-start",
				Value = _worktreeStart.Value,
				Placeholder = "Start from (optional)",
				AccessibilityName = "New worktree start point",
				MinHeight = theme.ControlHeight,
				OnChange = value => context.Run( () => _worktreeStart.Value = value ),
				OnSubmit = _ => context.Run( () => CreateWorktree( project, actions ) ),
				OnKeyDown = e =>
				{
					if ( !e.Is( Key.Escape, KeyModifiers.None ) )
						return false;
					context.Run( CancelWorktreeAction );
					return true;
				},
			},
		};
		if ( _worktreeError.Value.Length > 0 )
			children.Add( new Text { Content = _worktreeError.Value, Selectable = true } );
		var create = _sidebar.BuildAction( isBusy ? "Creating…" : "Create", () => CreateWorktree( project, actions ), $"Create the worktree in {project.Name}" );
		create.Disabled = isBusy || _worktreeBranch.Value.Trim().Length == 0;
		children.Add( new Row
		{
			Gap = theme.Spacing,
			JustifyContent = JustifyContent.End,
			Children = [_sidebar.BuildAction( "Cancel", CancelWorktreeAction ), create],
		} );
		return new Container
		{
			Key = "new-worktree",
			Gap = theme.Spacing,
			Padding = theme.Spacing,
			BackgroundColor = theme.Raised,
			BorderRadius = theme.Radius,
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = $"New worktree in {project.Name}",
			Children = children,
		};
	}

	/// <summary>Creates the typed branch's worktree beside the repository with its saved setup, then opens a new chat working in it.</summary>
	private void CreateWorktree( ProjectInfo project, WorktreeActions actions )
	{
		var branch = _worktreeBranch.Value.Trim();
		if ( _isWorktreeBusy.Value || branch.Length == 0 )
			return;

		var start = _worktreeStart.Value.Trim();
		_ = UpdateWorktreeAsync( () => actions.CreateAsync( project.Directory, branch, start, context.Lifetime ), path =>
		{
			_worktreeForm.Value = Guid.Empty;
			if ( Local.Projects.Find( project.Id ) is not null )
				module.NewConversation( context.App, Local, project.Id, path );
		} );
	}

	/// <summary>Runs a worktree creation or removal off the UI thread, then applies its result, or shows why it failed.</summary>
	private async Task UpdateWorktreeAsync( Func<Task<string>> operation, Action<string> succeeded )
	{
		_isWorktreeBusy.Value = true;
		_worktreeError.Value = "";
		string result;
		try
		{
			result = await Task.Run( operation ).ConfigureAwait( false );
		}
		catch ( OperationCanceledException )
		{
			return;
		}
		catch ( Exception error ) when ( error is not OutOfMemoryException )
		{
			context.Post( () =>
			{
				_isWorktreeBusy.Value = false;
				_worktreeError.Value = error.Message;
			} );
			return;
		}

		context.Post( () =>
		{
			_isWorktreeBusy.Value = false;
			succeeded( result );
		} );
	}

	/// <summary>Opens a worktree's folder in the file manager if it exists.</summary>
	private static void OpenFolder( string path )
	{
		if ( Directory.Exists( path ) )
			FileManager.Open( path );
	}

	/// <summary>Derives a stable row identifier for a worktree label from its folder, for hover, its menu and the + grid.</summary>
	private static Guid ComputeWorktreeId( string directory ) =>
		new( System.Security.Cryptography.MD5.HashData( System.Text.Encoding.UTF8.GetBytes( NormalizeFolder( directory ).ToUpperInvariant() ) ) );

	/// <summary>Names a worktree by the branch checked out in it, watching its folder while a label shows it; without git, or before it answers, by the folder's name.</summary>
	private string ComputeWorktreeName( string directory )
	{
		var key = NormalizeFolder( directory );
		// A paired host's folder is not on this PC, so its label is the folder's name rather than a branch read from this PC's disk.
		if ( !Host.IsLocal )
			return FolderName.Compute( key );
		_shownWorktrees.Add( key );
		if ( !_worktreeWatches.TryGetValue( key, out var watch ) && context.App.Modules.Any( info => info.Id == "git" ) )
			_worktreeWatches[key] = watch = context.App.GetModule<GitModule>().Watch( context.App.Hosts.Local, key );
		return watch?.State?.Branch ?? FolderName.Compute( key );
	}

	/// <summary>Reports whether a worktree label's folder is no longer a worktree, as after git removed it outside Lokn: its watch read the folder
	/// as missing or outside any repository's top level, and no <c>.git</c> is left in it; false before the first read or without Git.</summary>
	private bool IsWorktreeGone( string directory ) =>
		_worktreeWatches.GetValueOrDefault( NormalizeFolder( directory ) )?.State is { } state
		&& !(state.Root is { } root && ConversationStore.IsSameFolder( root, directory ))
		&& !Path.Exists( Path.Combine( directory, ".git" ) );

	/// <summary>Stops watching the folders no worktree label of the finished build names.</summary>
	private void ReleaseWorktreeWatches()
	{
		foreach ( var key in _worktreeWatches.Keys.Where( key => !_shownWorktrees.Contains( key ) ).ToArray() )
		{
			_worktreeWatches[key].Dispose();
			_worktreeWatches.Remove( key );
		}

		_shownWorktrees.Clear();
	}

	/// <summary>Turns a folder into its full path without a trailing separator, the key of its watch, listing and label.</summary>
	private static string NormalizeFolder( string directory ) => Path.TrimEndingDirectorySeparator( Path.GetFullPath( directory ) );

	/// <summary>Reports whether a folder is another one or inside it, whatever the separators or letter case.</summary>
	private static bool IsInside( string folder, string parent )
	{
		var inner = NormalizeFolder( folder );
		var outer = NormalizeFolder( parent );
		return string.Equals( inner, outer, StringComparison.OrdinalIgnoreCase ) || inner.StartsWith( outer + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase );
	}
}

/// <summary>Holds the chats of a project that work in one folder.</summary>
/// <param name="Directory">The worktree, or the project's own directory.</param>
/// <param name="IsMain">Whether the folder is the project's own directory rather than a linked worktree.</param>
/// <param name="Conversations">The chats working there, in sidebar order.</param>
internal sealed record WorktreeGroup( string Directory, bool IsMain, List<ConversationInfo> Conversations );

/// <summary>Holds one listing of a project's repository and what it was read against.</summary>
/// <param name="Version">The Worktrees change count it was read at.</param>
/// <param name="State">The main checkout's watched git state it was read at, or null.</param>
/// <param name="Worktrees">The working trees, or null before the first listing finished.</param>
/// <param name="IsLoading">Whether a listing is running.</param>
internal sealed record WorktreeListing( int Version, GitState? State, IReadOnlyList<WorktreeEntry>? Worktrees, bool IsLoading );
