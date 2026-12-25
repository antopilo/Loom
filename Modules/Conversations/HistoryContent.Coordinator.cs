using Goo;
using Lokn.Core;
using Lokn.Modules.Projects;
using Lokn.Modules.Workspaces;

namespace Lokn.Modules.Conversations;

/// <summary>Builds what a project's heading adds as its coordinator's row: the coordinator's subagents, and the project's instructions and memory in its menu.</summary>
internal sealed partial class HistoryContent
{
	/// <summary>Adds the subagents a project's coordinator runs under its heading, above its threads.</summary>
	private void AddCoordinatorAgents( ChatListProject item, int indent, List<SidebarRow> rows )
	{
		if ( item.Coordinator is not { } coordinator )
			return;

		foreach ( var agent in coordinator.Agents )
			rows.Add( new( $"agent:{coordinator.Conversation.Id:N}:{agent.Id}", SidebarRows.RowGap, () => BuildAgent( coordinator.Conversation, agent, indent ) ) );
	}

	/// <summary>Adds the project's instructions and memory to its menu; only This PC's, whose files its agents read.</summary>
	private void AddBriefingEntries( ProjectInfo project, List<MenuEntry> entries )
	{
		if ( !Host.IsLocal )
			return;

		entries.Add( new MenuAction( "Project instructions…", () => context.Run( () => OpenBriefing( ProjectBriefing.GetInstructionsPath( project.Id ) ) ) ) { AccessKey = Key.P } );
		entries.Add( new MenuAction( "Project memory…", () => context.Run( () => OpenBriefing( ProjectBriefing.GetMemoryPath( project.Id ) ) ) ) { AccessKey = Key.M } );
	}

	/// <summary>Opens a project's instructions or memory in the editor, creating an empty file the first time.</summary>
	private void OpenBriefing( string path )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( path )! );
		if ( !File.Exists( path ) )
			File.WriteAllText( path, "" );
		context.App.OpenLink( new Uri( $"{LoknLinks.Create( "editor", "open" )}?path={Uri.EscapeDataString( path )}" ), context.Id );
	}
}
