using Goo;
using Lokn.Core;
using Lokn.Modules.Conversations;
using Lokn.Modules.Git;

namespace Lokn.Modules.Chat;

/// <summary>Fits the line under the prompt to a phone (<see cref="LoknApplication.IsCompact"/>), where the desktop's folder, git, usage, effort, model and
/// connect buttons wrapped over several cramped lines: one line holds the model and the context, and a More button opens a menu with the rest. The
/// phone's navigation bar names the chat.</summary>
public sealed partial class ChatContent : ICompactNavigation
{
	/// <summary>Gets the chat's title, which the phone's navigation bar shows over it; null before the chat has one.</summary>
	public string? CompactTitle => store.Find( conversationId )?.Title is { Length: > 0 } title ? title : null;

	/// <summary>Gets null: a chat has no screens of its own, so back leaves it.</summary>
	public string? CompactBackTitle => null;

	/// <summary>Leaves going back to the shell, as a chat has no screens of its own.</summary>
	/// <returns>False.</returns>
	public bool GoBackCompact() => false;

	/// <summary>Defines the width of the More menu, in logical pixels.</summary>
	private const int MoreMenuWidth = 260;

	/// <summary>Defines the glyph of the More button: three dots.</summary>
	private const string MoreGlyph = "\u2022\u2022\u2022";

	/// <summary>Reports whether the More menu under the prompt is open.</summary>
	private bool _isMoreOpen;

	/// <summary>Builds the phone's line under the prompt: the model, the context chip, the status in the free middle, and the More button.</summary>
	/// <param name="conversation">The chat.</param>
	/// <param name="model">The model button, which opens the model picker.</param>
	/// <param name="modelName">The model's name, which the button shows with a chevron, as a picker.</param>
	/// <param name="status">The session's status text, which takes the free middle.</param>
	private List<Blob> BuildCompactRail( ConversationInfo conversation, Button model, string modelName, Blob status )
	{
		model.FlexShrink = 1;
		model.MinWidth = 0;
		model.FlexDirection = FlexDirection.Row;
		model.Gap = Theme.Current.Spacing / 2;
		model.Children =
		[
			new Text { Content = modelName, FontSize = ViewStyle.SmallSize, TextWrap = TextWrap.NoWrap, TextTrimming = TextTrimming.Ellipsis, FlexShrink = 1, MinWidth = 0 },
			Theme.Current.BuildChevron( true ),
		];
		var rail = new List<Blob> { model };
		if ( BuildContextMeter( isInline: true ) is { } meter )
			rail.Add( meter );
		rail.Add( status );

		// The usage panel opens from the More button, which it anchors to; so does the menu.
		var more = Theme.Current.BuildButton( MoreGlyph, () => context.Run( () =>
		{
			_isMoreOpen = !_isMoreOpen;
			MarkChanged();
		} ) );
		more.Key = "conversation-more";
		more.Handle = _usageHandle;
		more.AccessibilityName = "More chat options";
		more.Width = CompactMetrics.TouchTarget;
		more.Height = CompactMetrics.TouchTarget;
		more.Padding = 0;
		more.FlexShrink = 0;
		more.Color = Theme.Current.Muted;
		var control = new List<Blob> { more };
		if ( _isMoreOpen )
			control.Add( BuildMoreMenu( conversation ) );
		if ( _isUsageOpen )
			control.Add( BuildUsagePanel( conversation.Profile ) );
		rail.Add( new Container { Key = "conversation-more-control", FlexShrink = 0, Children = control } );
		return rail;
	}

	/// <summary>Builds the More menu: usage, the thinking effort, the chat's folder and git, the Agent Hub, and Connect, each where the desktop's line
	/// under the prompt shows it.</summary>
	private Blob BuildMoreMenu( ConversationInfo conversation )
	{
		void Choose( Action action ) => context.Run( () =>
		{
			_isMoreOpen = false;
			MarkChanged();
			action();
		} );
		var entries = new List<MenuEntry> { new MenuAction( BuildUsageLabel(), () => Choose( () => UpdateUsageOpen( conversation.Profile ) ) ) };
		var efforts = session.Efforts;
		if ( session.IsConnected && efforts.Length > 1 )
		{
			var effort = session.Effort.Length > 0 ? session.Effort : "default";
			entries.Add( new MenuAction( $"Thinking effort: {effort}", () => Choose( session.UpdateEffort ) ) );
		}
		if ( conversation.ProjectId is null )
			entries.Add( new MenuAction( ComputeFolderLabel(), () => Choose( UpdateChooseFolder ) ) );
		if ( _gitWatch?.State is { IsRepository: true } state && (state.Branch ?? state.Commit) is { } head && FindGit() is not null )
		{
			var changes = state.Added > 0 || state.Removed > 0 ? $"  +{state.Added:N0} −{state.Removed:N0}" : "";
			entries.Add( new MenuAction( $"Git: {head}{changes}", () => Choose( OpenFolderGit ) ) );
		}
		// The Agent Hub opens over the chat's own Omp process, which a chat running in a host keeps there.
		if ( !session.IsRemote )
			entries.Add( new MenuAction( "Agent Hub", () => Choose( UpdateOpenAgents ) ) );
		if ( !session.IsConnected && !session.IsBusy )
			entries.Add( new MenuAction( "Connect", () => Choose( session.UpdateConnect ) ) );
		return Cell.Mount<ContextMenuInput, ContextMenu>( "more-menu", new( _usageHandle, "Chat options", entries, () => context.Run( () =>
		{
			_isMoreOpen = false;
			MarkChanged();
		} ) )
		{
			Placement = PortalPlacement.TopEnd,
			Width = MoreMenuWidth,
		} );
	}

	/// <summary>Names the chat's folder for the menu entry that chooses another: a chat of its own, whose folder is named after its identifier, says so
	/// rather than show the identifier.</summary>
	private string ComputeFolderLabel()
	{
		var directory = store.GetDirectory( conversationId );
		var name = FolderName.Compute( _gitWatch?.State?.Root is { } root && ConversationStore.IsSameFolder( root, directory ) ? root : directory );
		return Guid.TryParse( name, out _ ) ? "Choose a folder…" : $"Folder: {name}";
	}
}
