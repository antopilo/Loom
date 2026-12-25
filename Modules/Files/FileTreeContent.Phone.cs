using Goo;
using Goo.Gestures;
using Lokn.Core;

namespace Lokn.Modules.Files;

/// <summary>Fits the tree to a phone (<see cref="LoknApplication.IsCompact"/>), where it has the whole screen and no pointer: rows a finger can hit, Up
/// to the folder above, a terminal opened in the shown folder, and a long press on a row for what a desktop reaches beside the tree.</summary>
internal sealed partial class FileTreeContent
{
	/// <summary>Defines a row's height on a phone: a fingertip's, 44 points.</summary>
	private const int CompactRowHeight = CompactMetrics.TouchTarget;

	/// <summary>Defines the Terminal panel's type, opened through its link so this module needs no reference to it.</summary>
	private const string TerminalPanel = "terminal.shell";

	/// <summary>Defines the glyph of the button that opens a terminal in the shown folder, the Terminal module's own.</summary>
	private const string TerminalGlyph = "\uE756";

	/// <summary>Defines the arrow of the button that shows the folder above, drawn in the text font, as the icon font has no upward arrow.</summary>
	private const string UpGlyph = "\u2191";

	/// <summary>Defines the width of a row's long-press menu, in logical pixels.</summary>
	private const int MenuWidth = 240;

	/// <summary>Stores the folder the user went to with Up or Show this folder, or null to follow the session's folder.</summary>
	private string? _browsed;

	/// <summary>Stores the session's folder when the user went to <see cref="_browsed"/>; once that changes, the tree follows the session again.</summary>
	private string? _browsedFrom;

	/// <summary>Stores the path whose row's menu is open, or null.</summary>
	private string? _menuPath;

	/// <summary>Stores where in its row the long press that opened the menu was, so the menu opens there.</summary>
	private ElementRect _menuAt;

	/// <summary>Anchors the open menu to its row.</summary>
	private readonly ElementHandle _menuRow = new();

	/// <summary>Stores each row's long-press recognizer by path, kept across rebuilds as Goo asks; forgotten when the shown folder changes.</summary>
	private readonly Dictionary<string, GestureRecognizer[]> _rowGestures = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Stores the path being typed in the header to go to a folder, or null while the header shows the folder's name.</summary>
	private string? _pathDraft;

	/// <summary>Gets the height of a row and of a header button: a fingertip's on a phone.</summary>
	private int ItemHeight => _context.App.IsCompact ? CompactRowHeight : RowHeight;

	/// <summary>Reports whether the Terminal module is loaded, so the tree can open a terminal.</summary>
	private bool HasTerminal => _context.App.Panels.Types.Any( type => type.Id == TerminalPanel );

	/// <summary>Shows another folder of the host in place of the session's, until the session's folder changes.</summary>
	private void Browse( string folder )
	{
		_browsed = folder;
		_browsedFrom = _context.WorkingFolder ?? (_context.Host.IsLocal ? Environment.CurrentDirectory : _context.Host.Home);
		_version.Value++;
	}

	/// <summary>Opens a terminal in a folder on the tree's host, through the Terminal module's link.</summary>
	private void OpenTerminal( string folder ) =>
		_context.App.OpenLink( new Uri( $"lokn://terminal/open?cwd={Uri.EscapeDataString( folder )}" ), _context.Id );

	/// <summary>Builds the header's folder name, which a tap turns into a field to type another folder of the host to go to; <c>~</c> stands for the host
	/// user's home folder.</summary>
	private Blob BuildPathField( string name, string root )
	{
		var theme = Theme.Current;
		if ( _pathDraft is not { } draft )
		{
			void Edit() => _context.Run( () =>
			{
				_pathDraft = root;
				_version.Value++;
			} );
			return new Button
			{
				Key = "path",
				FlexGrow = 1,
				FlexShrink = 1,
				MinWidth = 0,
				Height = ItemHeight,
				FlexDirection = FlexDirection.Row,
				AlignItems = AlignItems.Center,
				JustifyContent = JustifyContent.FlexStart,
				BackgroundColor = Color.Transparent,
				AccessibilityName = $"{root}, go to another folder",
				OnClick = Edit,
				KeyBindings = [new( Key.Enter, KeyModifiers.None, Edit )],
				Children = [new Text { Content = name, FontWeight = 600, MinWidth = 0, TextWrap = TextWrap.NoWrap, TextTrimming = TextTrimming.Ellipsis }],
			};
		}

		return new TextEntry
		{
			Key = "path-entry",
			Value = draft,
			Controlled = true,
			AutoFocus = true,
			AccessibilityName = $"Folder on {_context.Host.Name}",
			FlexGrow = 1,
			MinWidth = 0,
			Height = ItemHeight - theme.Spacing,
			Padding = new Edges( 0, theme.Spacing ),
			BackgroundColor = theme.Raised,
			BorderColor = theme.Border,
			BorderWidth = theme.BorderWidth,
			BorderRadius = theme.Radius,
			FocusStyle = new Style { BorderColor = theme.Accent },
			OnChange = text => _context.Run( () => _pathDraft = text ),
			OnSubmit = text => _context.Run( () => GoTo( text ) ),
			OnBlur = _ => _context.Run( CancelPath ),
			KeyBindings = [new( Key.Escape, KeyModifiers.None, () => _context.Run( CancelPath ) )],
		};
	}

	/// <summary>Goes to the folder typed in the header when it is a full path of the host, or under its home folder with <c>~</c>; anything else leaves
	/// the field open to correct.</summary>
	private void GoTo( string typed )
	{
		var path = typed.Trim();
		if ( _context.Host.Home is { } home && (path == "~" || path.StartsWith( "~/", StringComparison.Ordinal )) )
			path = path.Length == 1 ? home : HostPath.Combine( home, path[2..] );
		if ( !HostPath.IsFullyQualified( path ) )
			return;

		_pathDraft = null;
		Browse( HostPath.TrimEndingDirectorySeparator( HostPath.GetFullPath( path ) ) );
	}

	/// <summary>Closes the header's folder field without going anywhere.</summary>
	private void CancelPath()
	{
		if ( _pathDraft is null )
			return;

		_pathDraft = null;
		_version.Value++;
	}

	/// <summary>Gets a row's long-press recognizer on a phone, which opens the row's menu; null on a desktop, where rows have no menu.</summary>
	private GestureRecognizer[]? GetRowGestures( string path )
	{
		if ( !_context.App.IsCompact )
			return null;

		if ( !_rowGestures.TryGetValue( path, out var gestures ) )
			_rowGestures[path] = gestures = [new LongPressGesture( press => _context.Run( () => OpenMenu( path, press ) ) )];
		return gestures;
	}

	/// <summary>Opens a row's menu where a long press on it was, once the press is recognized.</summary>
	private void OpenMenu( string path, PressGestureEvent press )
	{
		if ( press.Phase != GesturePhase.Started )
			return;

		_menuPath = path;
		_menuAt = new ElementRect { X = press.Position.X, Y = press.Position.Y };
		_version.Value++;
	}

	/// <summary>Closes the open row menu.</summary>
	private void CloseMenu()
	{
		if ( _menuPath is null )
			return;

		_menuPath = null;
		_version.Value++;
	}

	/// <summary>Builds the menu of the row whose menu is open: a folder shows its own files or opens a terminal in it, a file opens; either copies its path.</summary>
	private Blob BuildRowMenu( Entry entry )
	{
		void Choose( Action action ) => _context.Run( () =>
		{
			CloseMenu();
			action();
		} );
		var entries = new List<MenuEntry>();
		if ( entry.IsFolder )
		{
			entries.Add( new MenuAction( "Show this folder", () => Choose( () => Browse( entry.Path ) ) ) );
			if ( HasTerminal )
				entries.Add( new MenuAction( "Open a terminal here", () => Choose( () => OpenTerminal( entry.Path ) ) ) );
		}
		else
			entries.Add( new MenuAction( "Open", () => Choose( () => OpenFile( entry.Path ) ) ) );
		entries.Add( new MenuAction( "Copy path", () => Choose( () => _context.App.Window?.Clipboard.WriteText( entry.Path ) ) ) );
		return Cell.Mount<ContextMenuInput, ContextMenu>( "row-menu", new( _menuRow, $"{entry.Name} actions", entries, () => _context.Run( CloseMenu ) )
		{
			AnchorRect = _menuAt,
			Width = MenuWidth,
		} );
	}
}
