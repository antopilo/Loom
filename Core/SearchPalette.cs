using Goo;

namespace Lokn.Core;

/// <summary>Supplies the <see cref="SearchPalette"/> with the application it searches, the way to close it, and where it opens.</summary>
/// <param name="App">The application whose <see cref="SearchRegistry"/> the palette searches.</param>
/// <param name="Close">Closes the palette by leaving it out of the next build; runs on Escape, a click on the scrim, the close button, and before a
/// chosen result runs.</param>
/// <param name="TopInset">The room kept clear above the palette in logical pixels, such as a phone's status bar; on a compact screen
/// (<see cref="LoknApplication.IsCompact"/>) the palette fills the screen under it.</param>
internal sealed record SearchPaletteInput( LoknApplication App, Action Close, double TopInset )
{
	/// <summary>Gets the room kept clear under the results on a compact screen in logical pixels, such as a phone's home indicator.</summary>
	public double BottomInset { get; init; }

	/// <summary>Gets the text the palette starts with.</summary>
	public string Query { get; init; } = "";

	/// <summary>Gets the tab the palette starts on, or null for All.</summary>
	public string? Type { get; init; }

	/// <summary>Gets a number the caller raises each time it opens the palette, so opening it again while it is open starts over from
	/// <see cref="Query"/> and <see cref="Type"/>.</summary>
	public int Opening { get; init; }
}

/// <summary>The Search palette: a modal search over every module's <see cref="SearchRegistry"/> providers, with a tab per type.</summary>
/// <remarks>
/// <para>With an empty query, All shows Recents and the first items of each type; a query ranks matches, grouped by type in All and in one list
/// in a type's tab. Up and Down select, Enter runs, Alt+Enter opens the selected item's other actions, Left and Right at either end of the
/// query (or Ctrl+Left and Ctrl+Right anywhere) change tab, <c>/</c> starting the query picks a type, and Escape closes.</para>
/// <para>On a compact screen the palette fills the screen under <see cref="SearchPaletteInput.TopInset"/>, its rows and buttons are touch-sized,
/// a tap runs a result, every result with other actions shows its ••• button, and the key hints are left out.</para>
/// <para>Mount it with <c>Cell.Mount&lt;SearchPaletteInput, SearchPalette&gt;</c> while the palette is open and leave it out to close it. It takes
/// its keys before focused controls, so a shell that routes keys itself first lets them through while the palette is open.</para>
/// </remarks>
internal sealed class SearchPalette : GuardedCell<SearchPaletteInput>
{
	/// <summary>Defines the palette width in logical pixels.</summary>
	private const int PaletteWidth = 640;

	/// <summary>Defines the palette height in logical pixels; it stays the same while the results change.</summary>
	private const int PaletteHeight = 480;

	/// <summary>Defines the palette top offset in logical pixels.</summary>
	private const int PaletteTop = 90;

	/// <summary>Defines the maximum palette height as a viewport percentage.</summary>
	private const int MaximumHeightPercent = 80;

	/// <summary>Defines the maximum palette width as a viewport percentage.</summary>
	private const int MaximumWidthPercent = 95;

	/// <summary>Defines the top inset as a fraction of a small viewport's height.</summary>
	private const double TopInsetFraction = 0.2;

	/// <summary>Defines the search field row height in logical pixels.</summary>
	private const int SearchHeight = 46;

	/// <summary>Defines the search field's text size in logical pixels.</summary>
	private const int SearchFontSize = 15;

	/// <summary>Defines a result row's height in logical pixels.</summary>
	private const int ResultHeight = 36;

	/// <summary>Defines a result row's height on a compact screen: a touch target, 44 points.</summary>
	private const int TouchResultHeight = CompactMetrics.TouchTarget;

	/// <summary>Defines the smallest touch target on a compact screen, as iOS asks.</summary>
	private const int TouchSize = CompactMetrics.TouchTarget;

	/// <summary>Defines the size of a result's icon tile in logical pixels.</summary>
	private const int ResultIconSize = 24;

	/// <summary>Defines the size of a result's icon glyph in logical pixels.</summary>
	private const int ResultGlyphSize = 13;

	/// <summary>Defines the size of the quiet text in headings, details and the footer in logical pixels.</summary>
	private const int SmallFontSize = 12;

	/// <summary>Defines the weight of a selected tab's name.</summary>
	private const int TabWeight = 600;

	/// <summary>Defines the Segoe Fluent Cancel glyph of the close button.</summary>
	private const string CloseSearchGlyph = "\uE711";

	/// <summary>Defines the Segoe Fluent More glyph of the button that opens an item's other actions.</summary>
	private const string MoreActionsGlyph = "\uE712";

	/// <summary>Retains the search input handle across palette rebuilds.</summary>
	private readonly ElementHandle _searchHandle = new();

	/// <summary>Targets the results list, which keyboard moves scroll to the selected row.</summary>
	private readonly ElementHandle _resultsHandle = new();

	/// <summary>Stores the key of each selectable row the last build listed, in selection order.</summary>
	private IReadOnlyList<string> _resultKeys = [];

	/// <summary>Builds a results list row from its own builder.</summary>
	private static readonly Func<BuiltRow, Blob> BuildPaletteRow = row => new Container { Padding = new Edges( 0, 0, 1, 0 ), Children = [row.Build()] };

	/// <summary>Anchors the selected result's actions menu to its ••• button.</summary>
	private readonly ElementHandle _actionsHandle = new();

	/// <summary>Stores the <see cref="SearchPaletteInput.Opening"/> the palette last started over for, or null before its first input.</summary>
	private int? _opening;

	/// <summary>Stores the text in the search field.</summary>
	private string _query = "";

	/// <summary>Stores the shown tab's type, or null for All.</summary>
	private string? _searchType;

	/// <summary>Stores the selected row's position among the results or type choices.</summary>
	private int _selectedResult;

	/// <summary>Stores the result whose actions menu is open, or null.</summary>
	private SearchHit? _actionsHit;

	/// <summary>Describes what the palette shows for the current text and tab.</summary>
	/// <param name="Types">The tabs after All.</param>
	/// <param name="Type">The shown tab's type, or null for All.</param>
	/// <param name="Groups">The result headings and their items.</param>
	/// <param name="Hits">The results in order, which the selection moves through.</param>
	/// <param name="Choices">The types a <c>/</c> prefix is choosing between, or null.</param>
	private sealed record SearchView( IReadOnlyList<SearchType> Types, string? Type, IReadOnlyList<SearchGroup> Groups, IReadOnlyList<SearchHit> Hits, IReadOnlyList<SearchType>? Choices )
	{
		/// <summary>Gets how many rows can be selected.</summary>
		internal int Count => Choices?.Count ?? Hits.Count;
	}

	/// <summary>Gets whether the palette lays out for a narrow touch screen.</summary>
	private bool IsCompact => Input.App.IsCompact;

	/// <summary>Starts over from the input's text and tab each time the caller opens the palette.</summary>
	protected override void InputChanged( SearchPaletteInput input )
	{
		if ( _opening == input.Opening )
			return;

		_opening = input.Opening;
		_query = input.Query;
		_searchType = input.Type;
		_selectedResult = 0;
		_actionsHit = null;
	}

	/// <summary>Takes the palette's keys before focused controls see them.</summary>
	protected override void Mounted() => Host.PreviewKeyPressed += UpdateKey;

	/// <summary>Stops taking keys.</summary>
	protected override void Unmounting() => Host.PreviewKeyPressed -= UpdateKey;

	/// <summary>Computes the tabs and what the text finds in the shown one; a tab that lists nothing now falls back to All.</summary>
	private SearchView ComputeSearch()
	{
		var search = Input.App.Search;
		var types = search.ComputeTypes();
		var type = types.Any( item => item.Id == _searchType ) ? _searchType : null;
		var filter = SearchRegistry.ReadFilter( _query, types );
		if ( filter.Choices is { } choices )
			return new( types, type, [], [], choices );

		var groups = search.Search( filter.Query, type );
		return new( types, type, groups, [.. groups.SelectMany( group => group.Hits )], null );
	}

	/// <summary>Builds the palette's modal window: the search field, the type tabs, the results and, on the desktop, the key hints.</summary>
	protected override Blob BuildView( SearchPaletteInput input )
	{
		var view = ComputeSearch();
		var selected = Math.Clamp( _selectedResult, 0, Math.Max( 0, view.Count - 1 ) );
		var content = new List<Blob>
		{
			BuildSearchHeader(),
			BuildSearchTabs( view ),
			BuildSearchResults( view, selected ),
		};
		if ( !IsCompact )
			content.Add( BuildSearchFooter() );
		if ( _actionsHit is { } hit )
		{
			content.Add( Mount<ContextMenuInput, ContextMenu>( "search-actions", new( _actionsHandle, $"{hit.Item.Title} actions",
				[.. hit.Item.Actions.Select( action => action with { Run = () => UpdateSearchAction( hit, action ) } )], ReleaseSearchActions )
			{
				Placement = PortalPlacement.BottomEnd,
				Width = 220,
			} ) );
		}

		var window = new ModalWindowInput( input.App, "Search", content, ReleasePalette ) { InitialFocus = _searchHandle };
		var size = Host.Size;
		window = IsCompact
			? window with
			{
				Width = size.Width,
				Height = Math.Max( 0, size.Height - input.TopInset ),
				MaxWidthPercent = 100,
				MaxHeightPercent = 100,
				Top = input.TopInset,
			}
			: window with
			{
				Width = PaletteWidth,
				Height = PaletteHeight,
				MaxWidthPercent = MaximumWidthPercent,
				MaxHeightPercent = MaximumHeightPercent,
				Top = Math.Max( input.TopInset, Math.Min( PaletteTop, size.Height * TopInsetFraction ) ),
			};
		return Mount<ModalWindowInput, ModalWindow>( "palette-window", window );
	}

	/// <summary>Builds the search field and the close button.</summary>
	private Row BuildSearchHeader()
	{
		var theme = Theme.Current;
		return new Row
		{
			Key = "search-header",
			Height = IsCompact ? Math.Max( SearchHeight, TouchSize + theme.Spacing ) : SearchHeight,
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing,
			Padding = new Edges( 0, theme.Spacing, 0, theme.Spacing * 2 ),
			Children =
			[
				new TextEntry
				{
					Key = "search",
					Handle = _searchHandle,
					AutoFocus = true,
					Value = _query,
					Controlled = true,
					Placeholder = "Search",
					FontSize = IsCompact ? SearchFontSize + 2 : SearchFontSize,
					FlexGrow = 1,
					MinWidth = 0,
					Padding = 0,
					BorderWidth = 0,
					BackgroundColor = Color.Transparent,
					AccessibilityName = "Search",
					OnChange = UpdateSearchQuery,
				},
				BuildSearchIcon( "Close search", CloseSearchGlyph, ReleasePalette ),
			],
		};
	}

	/// <summary>Builds the tab row: All, then each type that lists something now.</summary>
	private Row BuildSearchTabs( SearchView view )
	{
		var theme = Theme.Current;
		var children = new List<Blob> { BuildSearchTab( null, "All", view.Type is null ) };
		foreach ( var type in view.Types )
			children.Add( BuildSearchTab( type.Id, type.Title, view.Type == type.Id ) );

		return new Row
		{
			Key = "search-tabs",
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing / 2,
			Padding = new Edges( 0, theme.Spacing * 1.5, theme.Spacing, theme.Spacing * 1.5 ),
			BorderColor = theme.Border,
			BorderWidth = new Edges( 0, 0, theme.BorderWidth, 0 ),
			OverflowX = Overflow.Scroll,
			AccessibilityRole = AccessibilityRole.TabList,
			AccessibilityName = "Result types",
			Children = children,
		};
	}

	/// <summary>Builds one tab; the shown one is raised and bold.</summary>
	private Button BuildSearchTab( string? type, string title, bool isShown )
	{
		var theme = Theme.Current;
		return new Button
		{
			Key = "tab:" + (type ?? ""),
			FlexShrink = 0,
			Height = IsCompact ? TouchSize : theme.ControlHeight - 4,
			Padding = new Edges( 0, theme.Spacing * (IsCompact ? 1.75 : 1.25) ),
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BorderRadius = theme.Radius,
			BackgroundColor = isShown ? theme.Hover : Color.Transparent,
			Color = isShown ? theme.Text : theme.Muted,
			Focusable = false,
			Cursor = Cursor.Pointer,
			AccessibilityRole = AccessibilityRole.Tab,
			AccessibilityName = isShown ? $"{title}, shown" : title,
			OnClick = () => UpdateSearchType( type ),
			HoverStyle = new Style { Color = theme.Text },
			Children = [new Text { Content = title, FontWeight = isShown ? TabWeight : 400 }],
		};
	}

	/// <summary>Builds the virtualized results: headings and rows, the type choices while <c>/</c> picks one, or a note when nothing matches.</summary>
	private Virtual BuildSearchResults( SearchView view, int selected )
	{
		var theme = Theme.Current;
		var rows = new List<BuiltRow>();
		var keys = new List<string>();
		if ( view.Choices is { } choices )
		{
			rows.Add( new( "heading:Filter by type", () => BuildSearchHeading( "Filter by type", isFirst: true ) ) );
			foreach ( var (index, type) in choices.Index() )
			{
				var key = "type:" + type.Id;
				keys.Add( key );
				rows.Add( new( key, () => BuildSearchRow( key, index, index == selected, null, type.Title, "/" + type.Id, null, () => UpdateSearchChoice( type ) ) ) );
			}
			if ( choices.Count == 0 )
				rows.Add( new( "note", () => BuildSearchNote( "No type has that name." ) ) );
		}
		else
		{
			var index = 0;
			foreach ( var group in view.Groups )
			{
				var isFirst = rows.Count == 0;
				rows.Add( new( "heading:" + group.Title, () => BuildSearchHeading( group.Title, isFirst ) ) );
				foreach ( var hit in group.Hits )
				{
					var row = index;
					var key = $"{group.Title}:{hit.ProviderId}:{hit.Item.Id}";
					keys.Add( key );
					rows.Add( new( key, () => BuildSearchRow( key, row, row == selected, hit.Item.Glyph, hit.Item.Title, hit.Item.Detail, hit, () => UpdateSearchRun( hit ) ) ) );
					index++;
				}
			}

			if ( view.Hits.Count == 0 )
			{
				var note = _query.Trim().Length > 0 ? "Nothing matches your search." : "Nothing to show yet.";
				rows.Add( new( "note", () => BuildSearchNote( note ) ) );
			}
		}

		_resultKeys = keys;
		var rowHeight = IsCompact ? TouchResultHeight : ResultHeight;
		return new Virtual
		{
			Key = "search-results",
			Handle = _resultsHandle,
			Source = new MeasuredRowsSource<BuiltRow>( rows, BuildPaletteRow, _ => rowHeight, FollowEnd: false ),
			AccessibilityName = "Results",
			FlexGrow = 1,
			MinHeight = 0,
			Padding = new Edges( theme.Spacing / 2, theme.Spacing, theme.Spacing / 2 + (IsCompact ? Input.BottomInset : 0), theme.Spacing ),
			OverflowX = Overflow.Hidden,
			ScrollbarY = ViewStyle.GetScrollbar(),
		};
	}

	/// <summary>Builds a group heading, such as Recents or a type's name.</summary>
	private static Text BuildSearchHeading( string title, bool isFirst )
	{
		var theme = Theme.Current;
		return new Text
		{
			Key = "heading:" + title,
			Content = title,
			FontSize = SmallFontSize,
			Color = theme.Muted,
			Padding = new Edges( isFirst ? theme.Spacing / 2 : theme.Spacing * 1.5, theme.Spacing, theme.Spacing / 2, theme.Spacing ),
		};
	}

	/// <summary>Builds the muted line shown when there is nothing to list.</summary>
	private static Text BuildSearchNote( string text ) => new()
	{
		Key = "note",
		Content = text,
		Padding = Theme.Current.Spacing,
		Color = Theme.Current.Muted,
	};

	/// <summary>Builds one result row: its icon, title and detail. On the desktop the selected row also shows ••• for its other actions and the Enter
	/// hint, and the pointer selects the row it moves over; on a compact screen every row with other actions shows its ••• button.</summary>
	/// <param name="key">The row's key.</param>
	/// <param name="index">The row's position among the selectable rows.</param>
	/// <param name="isSelected">Whether the row is selected.</param>
	/// <param name="glyph">The icon glyph, or null for a dot.</param>
	/// <param name="title">The title.</param>
	/// <param name="detail">The quiet text at the right, or null.</param>
	/// <param name="hit">The result the row shows, or null for a type choice.</param>
	/// <param name="run">Runs the row.</param>
	private Row BuildSearchRow( string key, int index, bool isSelected, string? glyph, string title, string? detail, SearchHit? hit, Action run )
	{
		var theme = Theme.Current;
		var isCompact = IsCompact;
		var children = new List<Blob>
		{
			new Button
			{
				Key = "run",
				FlexGrow = 1,
				FlexShrink = 1,
				MinWidth = 0,
				Height = isCompact ? TouchResultHeight : ResultHeight,
				FlexDirection = FlexDirection.Row,
				AlignItems = AlignItems.Center,
				Gap = theme.Spacing,
				Padding = new Edges( 0, theme.Spacing ),
				BackgroundColor = Color.Transparent,
				Focusable = false,
				Cursor = Cursor.Pointer,
				AccessibilityName = detail is { Length: > 0 } ? $"{title}, {detail}" : title,
				OnClick = run,
				Children =
				[
					BuildSearchGlyph( glyph ),
					new Text
					{
						Content = title,
						Color = theme.Text,
						MinWidth = 0,
						FlexShrink = 1,
						TextWrap = TextWrap.NoWrap,
						TextMaxLines = 1,
						TextTrimming = TextTrimming.Ellipsis,
					},
					new Spacer(),
					.. detail is { Length: > 0 }
						? [new Text
						{
							Content = detail,
							FontSize = SmallFontSize,
							Color = theme.Muted,
							FlexShrink = isCompact ? 1 : 0,
							MinWidth = 0,
							MaxWidth = isCompact ? Host.Size.Width / 3 : PaletteWidth / 3,
							TextWrap = TextWrap.NoWrap,
							TextMaxLines = 1,
							TextTrimming = TextTrimming.Ellipsis,
						}]
						: Array.Empty<Blob>(),
				],
			},
		};
		if ( hit is { Item.Actions.Count: > 0 } && (isSelected || isCompact) )
		{
			var more = BuildSearchIcon( $"{title} actions", MoreActionsGlyph, () => UpdateSearchActions( index ) );
			// The menu opens beside the selected row's ••• button; opening it selects the row first.
			more.Handle = isSelected ? _actionsHandle : null;
			children.Add( more );
		}
		if ( isSelected && !isCompact )
			children.Add( new Text { Content = "↵", Color = theme.Muted, FlexShrink = 0, Padding = new Edges( 0, theme.Spacing, 0, theme.Spacing / 2 ) } );

		var row = new Row
		{
			Key = key,
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			BorderRadius = theme.Radius,
			// The palette sits on the raised color, which some themes' hover color matches; an accent tint shows on every theme.
			BackgroundColor = isSelected ? theme.Accent.WithAlpha( 0.16 ) : Color.Transparent,
			Children = children,
		};
		// A touch passing over rows is a scroll, not a choice; only a pointer selects the row it moves over.
		if ( !isCompact )
		{
			row.OnPointerEnter = _ =>
			{
				if ( _selectedResult == index )
					return;

				_selectedResult = index;
				Rebuild();
			};
		}
		return row;
	}

	/// <summary>Builds a result's icon tile: its glyph from the icon font, or a dot.</summary>
	private static Container BuildSearchGlyph( string? glyph )
	{
		var theme = Theme.Current;
		return new Container
		{
			Width = ResultIconSize,
			Height = ResultIconSize,
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BorderRadius = theme.Radius,
			BorderColor = theme.Border,
			BorderWidth = theme.BorderWidth,
			Color = theme.Muted,
			Children =
			[
				glyph is null
					? new Text { Content = "•" }
					: new Text { Content = glyph, FontFamily = ViewStyle.IconFontFamily, FontSize = ResultGlyphSize },
			],
		};
	}

	/// <summary>Builds a small icon button in the palette, such as close or •••; touch-sized on a compact screen.</summary>
	private Button BuildSearchIcon( string name, string glyph, Action action )
	{
		var theme = Theme.Current;
		var size = IsCompact ? TouchSize : theme.ControlHeight;
		return new Button
		{
			Key = name,
			Width = size,
			Height = size,
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BorderRadius = theme.Radius,
			BackgroundColor = Color.Transparent,
			Color = theme.Muted,
			Focusable = false,
			Cursor = Cursor.Pointer,
			AccessibilityName = name,
			OnClick = action,
			HoverStyle = new Style { BackgroundColor = theme.CaptionHover, Color = theme.Text },
			Children = [new Text { Content = glyph, FontFamily = ViewStyle.IconFontFamily, FontSize = ResultGlyphSize }],
		};
	}

	/// <summary>Builds the key hints along the bottom.</summary>
	private static Row BuildSearchFooter()
	{
		var theme = Theme.Current;
		return new Row
		{
			Key = "search-footer",
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing * 2,
			Padding = new Edges( theme.Spacing, theme.Spacing * 2 ),
			BorderColor = theme.Border,
			BorderWidth = new Edges( theme.BorderWidth, 0, 0, 0 ),
			Children =
			[
				BuildSearchHint( "Close", "Esc" ),
				BuildSearchHint( "Change type", "← →" ),
				BuildSearchHint( "Filters", "/" ),
				new Spacer(),
				BuildSearchHint( "Actions", $"{ShortcutLabels.Alt} ↵" ),
			],
		};
	}

	/// <summary>Builds one key hint: what it does, then the key in a small cap.</summary>
	private static Row BuildSearchHint( string label, string key )
	{
		var theme = Theme.Current;
		return new Row
		{
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing / 2,
			FlexShrink = 0,
			Children =
			[
				new Text { Content = label, FontSize = SmallFontSize, Color = theme.Muted },
				new Text
				{
					Content = key,
					FontSize = SmallFontSize,
					Color = theme.Muted,
					Padding = new Edges( 0, theme.Spacing / 2 ),
					BorderRadius = theme.Radius,
					BorderColor = theme.Border,
					BorderWidth = theme.BorderWidth,
				},
			],
		};
	}

	/// <summary>Closes the palette through its input, which leaves it out of the caller's next build.</summary>
	private void ReleasePalette()
	{
		_actionsHit = null;
		InvokeInputCallback( Input.Close );
	}

	/// <summary>Takes typed text; a finished <c>/type </c> prefix switches to that type's tab and leaves what follows it.</summary>
	private void UpdateSearchQuery( string value )
	{
		if ( SearchRegistry.ReadFilter( value, Input.App.Search.ComputeTypes() ) is { Type: { } type } filter )
		{
			_searchType = type.Id;
			value = filter.Query;
		}

		_query = value;
		_selectedResult = 0;
		Rebuild();
	}

	/// <summary>Shows a type's tab, or All for null.</summary>
	private void UpdateSearchType( string? type )
	{
		_searchType = type;
		_selectedResult = 0;
		Rebuild();
	}

	/// <summary>Shows the tab a step away from the shown one, wrapping around past All.</summary>
	private void UpdateSearchType( SearchView view, int step )
	{
		string?[] tabs = [null, .. view.Types.Select( type => type.Id )];
		var index = Array.IndexOf( tabs, view.Type );
		UpdateSearchType( tabs[((index + step) % tabs.Length + tabs.Length) % tabs.Length] );
	}

	/// <summary>Shows the type a <c>/</c> prefix chose and clears the prefix.</summary>
	private void UpdateSearchChoice( SearchType type )
	{
		_query = "";
		UpdateSearchType( type.Id );
	}

	/// <summary>Closes the palette, then remembers and runs a result.</summary>
	private void UpdateSearchRun( SearchHit hit )
	{
		var app = Input.App;
		ReleasePalette();
		app.Search.Run( hit );
	}

	/// <summary>Closes the palette, then remembers the result and runs one of its other actions.</summary>
	private void UpdateSearchAction( SearchHit hit, MenuAction action )
	{
		var app = Input.App;
		ReleasePalette();
		app.Search.Run( hit, action );
	}

	/// <summary>Selects a result and opens its actions menu, when it has other actions.</summary>
	/// <param name="index">The result's position among the results.</param>
	private void UpdateSearchActions( int index )
	{
		var view = ComputeSearch();
		if ( view.Choices is not null || view.Hits.Count == 0 )
			return;

		_selectedResult = Math.Clamp( index, 0, view.Hits.Count - 1 );
		var hit = view.Hits[_selectedResult];
		if ( hit.Item.Actions.Count == 0 )
			return;

		_actionsHit = hit;
		Rebuild();
	}

	/// <summary>Closes the actions menu and returns focus to the search field.</summary>
	private void ReleaseSearchActions()
	{
		_actionsHit = null;
		Rebuild();
		_searchHandle.Focus();
	}

	/// <summary>Routes palette keys before the search field sees them: selection, running, tabs, actions and closing.</summary>
	/// <remarks>While the actions menu is open, the menu handles every key.</remarks>
	private bool UpdateKey( Key key, KeyModifiers modifiers )
	{
		if ( _actionsHit is not null )
			return false;

		var view = ComputeSearch();
		if ( key is Key.Left or Key.Right && (modifiers == KeyModifiers.Primary || (modifiers == KeyModifiers.None && IsCaretAtEdge( key == Key.Left ))) )
		{
			UpdateSearchType( view, key == Key.Left ? -1 : 1 );
			return true;
		}

		if ( key == Key.Enter && modifiers == new KeyModifiers { Alt = true } )
		{
			UpdateSearchActions( _selectedResult );
			return true;
		}

		if ( modifiers != KeyModifiers.None )
			return false;

		if ( key == Key.Escape )
		{
			// Escape first leaves a type being chosen, then closes.
			if ( view.Choices is not null )
				UpdateSearchQuery( "" );
			else
				ReleasePalette();
			return true;
		}

		if ( key is Key.Up or Key.Down )
		{
			_selectedResult = Math.Clamp( _selectedResult + (key == Key.Down ? 1 : -1), 0, Math.Max( 0, view.Count - 1 ) );
			Rebuild();
			if ( _selectedResult < _resultKeys.Count )
				_resultsHandle.ScrollToItem( _resultKeys[_selectedResult], ScrollAlignment.Nearest );
			return true;
		}

		if ( key != Key.Enter )
			return false;

		var selected = Math.Clamp( _selectedResult, 0, Math.Max( 0, view.Count - 1 ) );
		if ( view.Choices is { Count: > 0 } choices )
			UpdateSearchChoice( choices[selected] );
		else if ( view.Hits.Count > 0 )
			UpdateSearchRun( view.Hits[selected] );
		return true;
	}

	/// <summary>Reports whether the caret is at the start (or end) of the search text with nothing selected, so Left (or Right) changes tab.</summary>
	private bool IsCaretAtEdge( bool isStart )
	{
		if ( Host.Focus.Selection is not { } selection )
			return true;

		var edge = isStart ? 0 : _query.Length;
		return selection.Anchor.Offset == edge && selection.Active.Offset == edge;
	}
}
