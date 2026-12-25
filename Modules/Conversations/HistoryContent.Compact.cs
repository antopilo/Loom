using Goo;
using Lokn.Core;
using Lokn.Modules.Workspaces;

namespace Lokn.Modules.Conversations;

/// <summary>Builds the chat sidebar as a phone's first screen (<see cref="LoknApplication.IsCompact"/>), after docs/proposals/mobile.md's Phone design rules.</summary>
internal sealed partial class HistoryContent
{
	/// <summary>Defines the gear glyph of the Settings button.</summary>
	private const string SettingsGlyph = "\uE713";

	/// <summary>Names the shell's Open Settings command, run by ID so this module never references the shell.</summary>
	private const string OpenSettingsCommand = "shell.open.settings";

	/// <summary>Builds the phone's header as iOS starts a first screen: a bar with Settings on the leading side and the trailing bar buttons (the
	/// contributed ones, New project, then New chat as the compose button), the current host's name as the large title that opens the host switcher,
	/// then the search field that opens Search.</summary>
	private Container BuildCompactHeader()
	{
		var theme = Theme.Current;
		var bar = new List<Blob>
		{
			_sidebar.BuildHeaderButton( SettingsGlyph, "Settings", () => _ = context.App.Commands.ExecuteAsync( OpenSettingsCommand ) ),
			new Container { Key = "header-space", FlexGrow = 1 },
		};
		_sidebar.AddContributedHeaderButtons( bar );
		bar.Add( _sidebar.BuildHeaderButton( SidebarRows.NewFolderGlyph, "New project", () => Projects.BeginCreate( project => module.OpenCoordinator( context.App, Host, project.Id ) ) ) );
		bar.Add( _sidebar.BuildComposeButton( "New chat", () => module.NewConversation( context.App, Host ) ) );
		return new Container
		{
			Key = "header",
			Gap = theme.Spacing / 2,
			Children =
			[
				new Row { Key = "header-bar", Height = CompactMetrics.BarHeight, AlignItems = AlignItems.Center, Children = bar },
				Switcher.BuildLargeTitle(),
				new Container { Key = "header-search", Padding = new Edges( theme.Spacing / 2, 0, 0, 0 ), Children = [_sidebar.BuildSearchField()] },
			],
		};
	}

	/// <summary>Builds the phone's View all or Show less row at the end of the chats outside projects: accent-colored text aligned with the titles, as iOS
	/// shows a list's More row.</summary>
	/// <param name="toggle">The row's button.</param>
	private static void ApplyCompactToggle( Button toggle )
	{
		toggle.Color = Theme.Current.Accent;
		toggle.FontSize = Theme.Current.FontSize;
		toggle.Padding = new Edges( 0, CompactMetrics.Margin, 0, SidebarRows.CompactTextInset );
	}
}
