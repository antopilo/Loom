using Goo;
using Lokn.Core;

namespace Lokn;

/// <summary>Opens and closes the Search palette, the shared <see cref="SearchPalette"/>, over the shell.</summary>
internal sealed partial class ShellView
{
	/// <summary>Defines the type the pane menu's "Open a panel…" searches: the Workspace module's commands.</summary>
	private const string ActionsType = "actions";

	/// <summary>Stores the text the palette opened with.</summary>
	private string _paletteQuery = "";

	/// <summary>Stores the tab the palette opened on, or null for All.</summary>
	private string? _paletteType;

	/// <summary>Counts the palette's openings, so opening it again while it is open starts it over.</summary>
	private int _paletteOpening;

	/// <summary>Opens the palette, optionally with text already typed and on one type's tab.</summary>
	/// <param name="query">The text to start with.</param>
	/// <param name="type">The tab to start on, or null for All.</param>
	private void UpdatePalette( string query = "", string? type = null )
	{
		_paletteQuery = query;
		_paletteType = type;
		_paletteOpening++;
		_isPaletteOpen = true;
		MarkChanged();
	}

	/// <summary>Closes the palette and restores eligible prior focus through its scope.</summary>
	private void ReleasePalette()
	{
		_isPaletteOpen = false;
		MarkChanged();
	}

	/// <summary>Builds the open palette.</summary>
	private Blob BuildPalette() => Mount<SearchPaletteInput, SearchPalette>( "palette", new( _app, ReleasePalette, 0 )
	{
		Query = _paletteQuery,
		Type = _paletteType,
		Opening = _paletteOpening,
	} );

	/// <summary>Formats a command's optional keyboard shortcut for display.</summary>
	internal static string ComputeShortcutLabel( CommandShortcut? shortcut ) => shortcut is { } value ? ShortcutLabels.Format( value.Key, value.Modifiers ) : "";
}
