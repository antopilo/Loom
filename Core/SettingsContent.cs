using System.Globalization;
using Goo;

namespace Lokn.Core;

/// <summary>Names one tab of <see cref="SettingsContent"/>: a module's settings, several modules' sharing one tab, or a page a shell adds.</summary>
/// <param name="Id">The tab's key; the empty key is the shell's own tab.</param>
/// <param name="Title">The tab's name in the section list.</param>
internal sealed record SettingsTab( string Id, string Title )
{
	/// <summary>Gets the tab's place among the tabs, lowest first; tabs of the same order follow their titles.</summary>
	public int Order { get; init; }

	/// <summary>Gets whether a search result's heading names the tab before the category, as in "Git › Commits".</summary>
	public bool NamesResults { get; init; } = true;
}

/// <summary>Edits registered settings in global defaults, Work, or Personal without duplicating inherited values, one tab per module that registers settings.</summary>
/// <remarks>
/// <para>Each category is a card of rows: the title and description on the left, and on the right the widget the setting's kind asks for: a switch
/// for a Boolean, a stepper for an integer, a field for text, segments for a setting with <see cref="SettingDefinition.Choices"/>, or the setting's
/// own <see cref="SettingDefinition.Editor"/> under the text.</para>
/// <para>On the desktop the sections are a sidebar beside the shown one. On a compact screen (<see cref="LoknApplication.IsCompact"/>) they are one column:
/// the search field and the list of sections, and a tapped section in their place, which the phone's navigation bar names and leaves
/// (<see cref="ICompactNavigation"/>); controls are touch-sized, and a module's own editor takes the screen's width rather than a card.</para>
/// <para>A shell changes which tabs there are and adds pages of its own through the virtual members, as the desktop's Shell and Modules tabs do.</para>
/// </remarks>
/// <param name="context">The panel's context.</param>
internal class SettingsContent( PanelContext context ) : PanelContent, ICompactNavigation
{
	/// <summary>Defines the settings content inset in logical pixels.</summary>
	private const int ContentPadding = 24;

	/// <summary>Defines the content inset at the screen's edges on a compact screen.</summary>
	private const int CompactPadding = CompactMetrics.Margin;

	/// <summary>Defines the right inset that keeps the heading clear of the window's close button and holds the scrollbar beside the settings, in logical pixels.</summary>
	private const int EdgeGutter = 44;

	/// <summary>Defines the widest the settings column grows, in logical pixels.</summary>
	private const int ColumnWidth = 720;

	/// <summary>Defines the settings heading size in logical pixels.</summary>
	private const int HeadingSize = 22;

	/// <summary>Defines the height of fields and steppers in logical pixels.</summary>
	private const int EditorHeight = 32;

	/// <summary>Defines the smallest touch target on a compact screen, as iOS asks.</summary>
	private const int TouchSize = CompactMetrics.TouchTarget;

	/// <summary>Defines the height of a section's row in the compact section list.</summary>
	private const int TouchRowHeight = CompactMetrics.TouchTarget;

	/// <summary>Defines the text field's width in logical pixels.</summary>
	protected const int FieldWidth = 240;

	/// <summary>Defines the stepper value's width in logical pixels.</summary>
	private const int StepperValueWidth = 72;

	/// <summary>Defines the emphasized weight of setting titles.</summary>
	protected const int TitleWeight = 600;

	/// <summary>Defines the narrowest a setting's title and description get before its widget moves under them, in logical pixels.</summary>
	private const int TextMinWidth = 260;

	/// <summary>Defines the narrowest a setting's text gets on a compact screen before its widget moves under it: a switch or a stepper stays at the
	/// row's trailing end, as in iOS's Settings, and only wide widgets such as segments go under the text.</summary>
	private const int CompactTextMinWidth = 150;

	/// <summary>Defines the sidebar's width in logical pixels.</summary>
	private const int SidebarWidth = 220;

	/// <summary>Defines the height of a module's link in the sidebar, in logical pixels.</summary>
	private const int NavItemHeight = 32;

	/// <summary>Defines the space between the sidebar's links, in logical pixels.</summary>
	private const int NavItemGap = 2;

	/// <summary>Defines the sidebar heading size in logical pixels.</summary>
	private const int SidebarHeadingSize = 18;

	/// <summary>Tracks the scope currently being edited independently of the active profile.</summary>
	private readonly State<SettingsScope> _scope = new( SettingsScope.Global );

	/// <summary>Tracks the tab that is shown; empty shows the first tab.</summary>
	private readonly State<string> _tab = new( "" );

	/// <summary>Tracks whether a compact screen shows the tab's settings rather than the list of sections.</summary>
	private readonly State<bool> _isTabOpen = new( false );

	/// <summary>Stores text typed into an editor that has not been submitted with Enter yet.</summary>
	private readonly Dictionary<(SettingsScope Scope, SettingDefinition Definition), string> _drafts = [];

	/// <summary>Tracks the setting the Search palette opened the panel at, which is highlighted; empty for none.</summary>
	private readonly State<string> _focus = new( "" );

	/// <summary>Targets the highlighted setting's row, which scrolls into view once it is drawn.</summary>
	private readonly ElementHandle _focused = new();

	/// <summary>Tracks whether the highlighted setting still has to scroll into view.</summary>
	private bool _isScrollPending;

	/// <summary>Tracks the text typed into the settings search; empty shows the selected tab.</summary>
	private readonly State<string> _query = new( "" );

	/// <summary>Targets the scrolling page, which returns to the top when another tab is shown.</summary>
	private readonly ElementHandle _main = new();

	/// <summary>Gets the open section's title on a compact screen, which the navigation bar shows, or null over the list of sections.</summary>
	public string? CompactTitle => IsCompact && _isTabOpen.Value && _query.Value.Trim().Length == 0
		? ListTabs( ListOwned() ).FirstOrDefault( tab => tab.Id == _tab.Value )?.Title
		: null;

	/// <summary>Gets Settings, the list of sections an open section returns to on a compact screen, or null over the list.</summary>
	public string? CompactBackTitle => CompactTitle is null ? null : "Settings";

	/// <summary>Returns from an open section to the list of sections.</summary>
	/// <returns>Whether a section was open.</returns>
	public bool GoBackCompact()
	{
		if ( CompactTitle is null )
			return false;

		context.Run( () =>
		{
			_isTabOpen.Value = false;
			_focus.Value = "";
		} );
		return true;
	}

	/// <summary>Groups the settings shown in the editor by the tab that shows them.</summary>
	private Dictionary<string, SettingDefinition[]> ListOwned()
	{
		var settings = context.App.Settings;
		return settings.Definitions.Where( item => !item.IsHidden )
			.GroupBy( item => ComputeTab( settings.FindModule( item ) ?? "", "" ).Id )
			.ToDictionary( group => group.Key, group => group.ToArray() );
	}

	/// <summary>Lists the tabs in their order: each module's that has settings, then the shell's own pages.</summary>
	private SettingsTab[] ListTabs( Dictionary<string, SettingDefinition[]> owned ) => context.App.Modules
		.Select( module => ComputeTab( module.Id, module.Title ) )
		.Where( tab => owned.ContainsKey( tab.Id ) )
		.Concat( ListPages() )
		.DistinctBy( tab => tab.Id )
		.OrderBy( tab => tab.Order )
		.ThenBy( tab => tab.Title, StringComparer.CurrentCulture )
		.ToArray();

	/// <summary>Gets the panel's context.</summary>
	protected PanelContext Context => context;

	/// <summary>Gets whether the content lays out for a narrow touch screen.</summary>
	protected bool IsCompact => context.App.IsCompact;

	/// <summary>Gets the height of fields, steppers and small buttons: touch-sized on a compact screen.</summary>
	protected int ControlHeight => IsCompact ? TouchSize : EditorHeight;

	/// <summary>Shows the tab holding a setting, highlights it, and scrolls it into view.</summary>
	internal void ShowSetting( SettingDefinition definition )
	{
		_tab.Value = ComputeTab( context.App.Settings.FindModule( definition ) ?? "", "" ).Id;
		_isTabOpen.Value = true;
		_query.Value = "";
		_focus.Value = definition.Id;
		_isScrollPending = true;
	}

	/// <summary>Gets the tab a module's settings show on; by default the module's own.</summary>
	/// <param name="moduleId">The module's identifier, or empty for settings no module owns.</param>
	/// <param name="title">The module's title.</param>
	protected virtual SettingsTab ComputeTab( string moduleId, string title ) => new( moduleId, title );

	/// <summary>Lists the tabs shown even without settings of their own, such as the desktop's Modules tab; none by default.</summary>
	protected virtual IEnumerable<SettingsTab> ListPages() => [];

	/// <summary>Builds what a tab shows before its settings, such as the Modules tab's list of modules; nothing by default.</summary>
	/// <param name="tabId">The shown tab's key.</param>
	protected virtual IEnumerable<Blob> BuildPage( string tabId ) => [];

	/// <summary>Gets the choice shown for a setting's value, which may differ from the one stored where this system lacks it; by default the value.</summary>
	/// <param name="definition">The setting.</param>
	/// <param name="value">The stored value.</param>
	protected virtual object ComputeShownChoice( SettingDefinition definition, object value ) => value;

	/// <summary>Gets how long the sidebar's selection slides to another section, in milliseconds; 0 moves it at once.</summary>
	protected virtual int SelectionMoveMs => 0;

	/// <summary>Builds the sections and the shown one's settings, or the search results, in one card per category: a sidebar beside the page on the
	/// desktop, one column on a compact screen.</summary>
	public override Blob Build()
	{
		var scope = _scope.Value;
		var query = _query.Value.Trim();
		var owned = ListOwned();
		var tabs = ListTabs( owned );
		var shown = tabs.FirstOrDefault( tab => tab.Id == _tab.Value ) ?? tabs.FirstOrDefault();

		var children = new List<Blob>();
		if ( query.Length > 0 )
		{
			var found = tabs.Where( tab => owned.ContainsKey( tab.Id ) )
				.SelectMany( tab => owned[tab.Id]
					.Where( item => Matches( item, query ) )
					.GroupBy( item => item.Category )
					.OrderBy( group => group.Key, StringComparer.CurrentCulture )
					.Select( group => (Title: tab.NamesResults ? $"{tab.Title} › {group.Key}" : group.Key, Items: group.ToArray()) ) )
				.ToArray();
			if ( found.Length == 0 )
				children.Add( new Text { Content = "No setting matches the search.", Color = Theme.Current.Muted, Margin = new Edges( Theme.Current.Spacing * 2, 0, 0, 0 ) } );
			foreach ( var (title, items) in found )
				children.AddRange( BuildCategory( title, items, scope ) );
		}
		else if ( shown is not null )
		{
			children.AddRange( BuildPage( shown.Id ) );
			var categories = (owned.TryGetValue( shown.Id, out var definitions ) ? definitions : [])
				.GroupBy( item => item.Category )
				.OrderBy( group => group.Key, StringComparer.CurrentCulture );
			foreach ( var category in categories )
				children.AddRange( BuildCategory( category.Key, [.. category], scope ) );
		}

		// The highlighted row mounts its handle with this build, so it scrolls into view after it.
		if ( _isScrollPending )
			context.Post( () => _isScrollPending = !_focused.ScrollIntoView() );

		return IsCompact ? BuildCompact( tabs, shown, query, scope, children ) : BuildWide( tabs, shown, query, scope, children );
	}

	/// <summary>Builds the desktop layout: the sidebar with search and the sections, and beside it the heading and the settings.</summary>
	private Row BuildWide( IReadOnlyList<SettingsTab> tabs, SettingsTab? shown, string query, SettingsScope scope, List<Blob> children )
	{
		var theme = Theme.Current;
		var header = BuildHeader( query.Length > 0 ? $"Results for “{query}”" : shown?.Title ?? "Settings", scope );
		header.Width = Length.Percent( 100 );
		header.MaxWidth = ContentPadding + ColumnWidth + EdgeGutter;
		header.Padding = new Edges( 0, EdgeGutter, 0, ContentPadding );
		return new Row
		{
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = "Settings editor",
			FlexGrow = 1,
			MinWidth = 0,
			MinHeight = 0,
			Children =
			[
				BuildSidebar( tabs, query.Length > 0 ? null : shown?.Id ),
				new Container
				{
					Key = "page",
					FlexGrow = 1,
					MinWidth = 0,
					MinHeight = 0,
					Padding = new Edges( ContentPadding, 0, 0, 0 ),
					Gap = theme.Spacing,
					AlignItems = AlignItems.Center,
					Children =
					[
						header,
						new Container
						{
							Key = "settings",
							Handle = _main,
							Width = Length.Percent( 100 ),
							FlexGrow = 1,
							MinHeight = 0,
							Padding = new Edges( 0, EdgeGutter, ContentPadding, ContentPadding ),
							OverflowY = Overflow.Scroll,
							ScrollbarY = ViewStyle.GetScrollbar(),
							AlignItems = AlignItems.Center,
							Children =
							[
								new Container
								{
									Width = Length.Percent( 100 ),
									MaxWidth = ColumnWidth,
									Gap = theme.Spacing,
									Children = children,
								},
							],
						},
					],
				},
			],
		};
	}

	/// <summary>Builds the compact layout, one column that scrolls: the search field and the sections, the search results under the field, or the open
	/// section under a back row that stays at its top.</summary>
	private Container BuildCompact( IReadOnlyList<SettingsTab> tabs, SettingsTab? shown, string query, SettingsScope scope, List<Blob> children )
	{
		var theme = Theme.Current;
		var isTabOpen = _isTabOpen.Value && shown is not null && query.Length == 0;
		var column = new List<Blob>();
		if ( isTabOpen )
		{
			// The navigation bar names the section; the defaults are what a phone edits.
			column.AddRange( children );
		}
		else
		{
			column.Add( BuildSearchField() );
			if ( query.Length > 0 )
			{
				column.Add( BuildHeader( $"Results for “{query}”", scope ) );
				column.AddRange( children );
			}
			else
			{
				column.Add( BuildSectionList( tabs ) );
			}
		}

		var page = new Container
		{
			// Another key for each section and for the list starts each at its top.
			Key = isTabOpen ? "settings:" + shown!.Id : "sections",
			Handle = _main,
			FlexGrow = 1,
			MinHeight = 0,
			Padding = new Edges( theme.Spacing, CompactPadding, CompactPadding * 2, CompactPadding ),
			OverflowY = Overflow.Scroll,
			OverflowX = Overflow.Hidden,
			ScrollbarY = ViewStyle.GetScrollbar(),
			Children = [new Container { Width = Length.Percent( 100 ), Gap = theme.Spacing, Children = column }],
		};
		return new Container
		{
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = "Settings editor",
			FlexGrow = 1,
			MinWidth = 0,
			MinHeight = 0,
			Children = [page],
		};
	}

	/// <summary>Builds the heading over a section or the search results: its title and the scope picker, and what editing the scope means.</summary>
	private Container BuildHeader( string title, SettingsScope scope )
	{
		var theme = Theme.Current;
		return new Container
		{
			Gap = theme.Spacing,
			Children =
			[
				new Row
				{
					AlignItems = AlignItems.Center,
					FlexWrap = FlexWrap.Wrap,
					Gap = theme.Spacing,
					Children =
					[
						new Text
						{
							Content = title,
							FontSize = HeadingSize,
							FontWeight = TitleWeight,
							FlexGrow = 1,
							MinWidth = 0,
							TextMaxLines = 1,
							TextTrimming = TextTrimming.Ellipsis,
						},
						BuildSegments( "Scope", [.. Enum.GetValues<SettingsScope>().Select( item => new SettingChoice( item, item == SettingsScope.Global ? "Defaults" : item.ToString() ) )],
							scope, value => _scope.Value = (SettingsScope)value ),
					],
				},
				new Text
				{
					Content = scope == SettingsScope.Global
						? $"Editing the defaults every profile inherits. Active profile: {context.App.Settings.ActiveProfile}."
						: $"Editing {scope}: a changed setting overrides the default for this profile only.",
					Color = theme.Muted,
				},
			],
		};
	}

	/// <summary>Builds the field that searches every setting.</summary>
	private TextEntry BuildSearchField()
	{
		var theme = Theme.Current;
		return new TextEntry
		{
			Key = "search",
			Value = _query.Value,
			Controlled = true,
			Placeholder = "Search settings…",
			AccessibilityName = "Search settings",
			Height = ControlHeight,
			Margin = new Edges( 0, 0, theme.Spacing, 0 ),
			Padding = new Edges( 0, theme.Spacing ),
			BackgroundColor = theme.Canvas,
			BorderColor = theme.Border,
			BorderWidth = theme.BorderWidth,
			BorderRadius = theme.Radius,
			FocusStyle = new Style { BorderColor = theme.Accent },
			OnChange = text => context.Run( () => _query.Value = text ),
		};
	}

	/// <summary>Builds the compact list of sections: a card with a touch-sized row per tab, each opening its section.</summary>
	private Container BuildSectionList( IReadOnlyList<SettingsTab> tabs )
	{
		var theme = Theme.Current;
		var rows = new List<Blob>();
		foreach ( var tab in tabs )
		{
			void Open() => context.Run( () =>
			{
				_tab.Value = tab.Id;
				_isTabOpen.Value = true;
				_focus.Value = "";
			} );
			rows.Add( new Button
			{
				Key = "section:" + tab.Id,
				FlexDirection = FlexDirection.Row,
				AlignItems = AlignItems.Center,
				Gap = theme.Spacing,
				MinHeight = TouchRowHeight,
				Padding = new Edges( 0, theme.Spacing * 2 ),
				BackgroundColor = Color.Transparent,
				BorderColor = theme.Border,
				BorderWidth = new Edges( rows.Count == 0 ? 0 : theme.BorderWidth, 0, 0, 0 ),
				Color = theme.Text,
				Focusable = true,
				Cursor = Cursor.Pointer,
				AccessibilityName = $"{tab.Title} settings",
				OnClick = Open,
				KeyBindings =
				[
					new( Key.Enter, KeyModifiers.None, Open ),
					new( Key.Space, KeyModifiers.None, Open ),
				],
				FocusStyle = new Style { BackgroundColor = theme.Hover },
				Children =
				[
					new Text { Content = tab.Title, FlexGrow = 1, MinWidth = 0, TextWrap = TextWrap.NoWrap, TextTrimming = TextTrimming.Ellipsis },
					theme.BuildChevron( isOpen: false ),
				],
			} );
		}

		var list = BuildCard( "sections", "Settings sections", rows );
		list.FlexShrink = 0;
		return list;
	}

	/// <summary>Reports whether a setting's title, description or category contains the search text.</summary>
	private static bool Matches( SettingDefinition definition, string query ) =>
		definition.Title.Contains( query, StringComparison.CurrentCultureIgnoreCase )
		|| definition.Description.Contains( query, StringComparison.CurrentCultureIgnoreCase )
		|| definition.Category.Contains( query, StringComparison.CurrentCultureIgnoreCase );

	/// <summary>Builds a category's heading and its card of rows; on a compact screen, modules' own editors follow the card at the screen's width, each
	/// under its own heading, with no card around their own groups.</summary>
	private IEnumerable<Blob> BuildCategory( string title, IReadOnlyList<SettingDefinition> items, SettingsScope scope )
	{
		var editors = IsCompact ? items.Where( item => item.Editor is not null ).ToArray() : [];
		var rows = new List<Blob>();
		foreach ( var definition in items.Except( editors ) )
			rows.Add( BuildSetting( definition, scope, isFirst: rows.Count == 0 ) );
		if ( rows.Count > 0 )
		{
			yield return BuildHeading( title );
			yield return BuildCard( "category:" + title, title, rows );
		}

		var settings = context.App.Settings;
		foreach ( var definition in editors )
		{
			// Keyed by the setting: a category often shares its editor's title, as Theme does.
			var heading = BuildHeading( definition.Title );
			heading.Key = "editor:" + definition.Id;
			yield return heading;
			if ( definition.Description.Length > 0 )
				yield return new Text { Key = "editor-note:" + definition.Id, Content = definition.Description, Color = Theme.Current.Muted, FontSize = ViewStyle.SmallSize, TextWrap = TextWrap.Wrap };
			yield return BuildEditor( definition, scope, settings.GetValue( definition, scope ) );
		}
	}

	/// <summary>Builds a section's heading, with controls such as a search field at its right.</summary>
	/// <param name="title">The heading, shown in capitals.</param>
	/// <param name="tools">The controls at its right.</param>
	protected static Row BuildHeading( string title, params Blob[] tools )
	{
		var theme = Theme.Current;
		return new Row
		{
			Key = "heading:" + title,
			AlignItems = AlignItems.Center,
			FlexWrap = FlexWrap.Wrap,
			Gap = theme.Spacing,
			Margin = new Edges( theme.Spacing * 2.5, 0, 0, theme.Spacing ),
			Children =
			[
				new Text { Content = title.ToUpper( CultureInfo.CurrentCulture ), Color = theme.Muted, FontSize = theme.FontSize - 1, FlexGrow = 1 },
				.. tools,
			],
		};
	}

	/// <summary>Builds a section's card, which holds its rows.</summary>
	/// <param name="key">The card's key.</param>
	/// <param name="name">The card's accessible name.</param>
	/// <param name="rows">The card's rows, top to bottom.</param>
	protected static Container BuildCard( string key, string name, List<Blob> rows )
	{
		var theme = Theme.Current;
		return new Container
		{
			Key = key,
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = name,
			BackgroundColor = theme.Raised,
			BorderColor = theme.Border,
			BorderWidth = theme.BorderWidth,
			BorderRadius = ViewStyle.IsCompact ? CompactMetrics.GroupRadius : theme.Radius * 2,
			Overflow = Overflow.Hidden,
			Children = rows,
		};
	}

	/// <summary>Builds one row of a card: its lines, and beside them its control, which moves under the lines when the row is narrow,
	/// or always under them when <paramref name="isBelow"/> is set.</summary>
	/// <remarks>The row never shrinks: Goo holds a shrinking row at a smallest height it measures with the text at its basis width, so a long
	/// line wrapped there made the row taller than its card, and the card cut off the rows under it.</remarks>
	/// <param name="key">The row's key.</param>
	/// <param name="name">The row's accessible name.</param>
	/// <param name="lines">The title first, then the lines that describe it.</param>
	/// <param name="control">The row's widget or buttons, or null for a row of text.</param>
	/// <param name="isFirst">Whether the row is the card's first, which has no line above it.</param>
	/// <param name="isBelow">Whether the control always takes its own line under the text.</param>
	protected static Container BuildRow( string key, string name, IList<Blob> lines, Blob? control, bool isFirst, bool isBelow = false )
	{
		var theme = Theme.Current;
		var text = new Container
		{
			// Beside a control, the text keeps at least this width; with less room the control wraps under it instead of squeezing it. Over a control
			// that takes its own line the column's main axis is height, so a basis there would leave a tall empty gap under the text.
			FlexBasis = control is null || isBelow ? Length.Auto : ViewStyle.IsCompact ? CompactTextMinWidth : TextMinWidth,
			FlexGrow = control is null || isBelow ? 0 : 1000,
			FlexShrink = 1,
			MinWidth = 0,
			Gap = theme.Spacing / 2,
			Children = lines,
		};
		return new Container
		{
			Key = key,
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = name,
			FlexShrink = 0,
			Padding = new Edges( theme.Spacing * 1.5, theme.Spacing * 2 ),
			Gap = theme.Spacing,
			BorderColor = theme.Border,
			BorderWidth = new Edges( isFirst ? 0 : theme.BorderWidth, 0, 0, 0 ),
			Children = control is null ? [text]
				: isBelow ? [text, control]
				:
				[
					new Row
					{
						AlignItems = AlignItems.Center,
						FlexWrap = FlexWrap.Wrap,
						Gap = theme.Spacing * 2,
						// Growing a little lets the control take the whole line once it wraps, where it sits at the right edge.
						Children = [text, new Row { FlexGrow = 1, FlexShrink = 0, JustifyContent = JustifyContent.FlexEnd, Children = [control] }],
					},
				],
		};
	}

	/// <summary>Builds one setting's row: the title, description and where the value comes from, beside its widget, or above a module's own editor.</summary>
	private Container BuildSetting( SettingDefinition definition, SettingsScope scope, bool isFirst )
	{
		var theme = Theme.Current;
		var settings = context.App.Settings;
		var isFocused = definition.Id == _focus.Value;
		// A module's own editor, such as the theme picker, takes its own line; segments sit beside the text, as other widgets do.
		var row = BuildRow( $"{scope}:{definition.Id}", definition.Title,
			[
				new Text { Content = definition.Title, FontWeight = TitleWeight },
				.. definition.Description.Length > 0 ? [new Text { Content = definition.Description, Color = theme.Muted }] : Array.Empty<Blob>(),
				.. definition.Note?.Invoke( context.App ) is { } note ? [note] : Array.Empty<Blob>(),
				.. BuildSource( definition, scope ) is { } source ? [source] : Array.Empty<Blob>(),
			],
			BuildEditor( definition, scope, settings.GetValue( definition, scope ) ), isFirst, isBelow: definition.Editor is not null );
		row.Handle = isFocused ? _focused : null;
		row.BackgroundColor = isFocused ? theme.Hover : Color.Transparent;
		// A value changed in the scope shown is marked with an accent bar at the row's left edge.
		if ( settings.HasValue( definition, scope ) )
			row.Children.Insert( 0, new Container { Position = PositionType.Absolute, Left = 0, Top = 0, Bottom = 0, Width = 2, BackgroundColor = theme.Accent } );
		return row;
	}

	/// <summary>Builds the quiet line that tells a changed value from an inherited one, with the action that resets or overrides it; null for an untouched default.</summary>
	private Row? BuildSource( SettingDefinition definition, SettingsScope scope )
	{
		var settings = context.App.Settings;
		var hasValue = settings.HasValue( definition, scope );
		if ( !hasValue && scope == SettingsScope.Global )
			return null;

		var (label, action, run) = hasValue
			? (scope == SettingsScope.Global ? "Changed from the built-in default" : $"{scope} override", scope == SettingsScope.Global ? "Reset" : "Use default",
				(Action)(() => settings.Reset( definition, scope )))
			: ("Inherits the default", "Override", () => settings.SetValue( definition, scope, settings.GetValue( definition, scope ) ));
		var button = BuildQuiet( action, () => context.Run( run ) );
		button.AccessibilityName = $"{action} {definition.Title}";
		return new Row
		{
			AlignItems = AlignItems.Center,
			FlexWrap = FlexWrap.Wrap,
			Gap = Theme.Current.Spacing,
			Children = [new Text { Content = label, Color = hasValue ? Theme.Current.Accent : Theme.Current.Muted, FontSize = Theme.Current.FontSize - 1 }, button],
		};
	}

	/// <summary>Builds the widget for a setting: its module's own view, segments for choices, a switch, a stepper, or a text field.</summary>
	private Blob BuildEditor( SettingDefinition definition, SettingsScope scope, object value )
	{
		if ( definition.Editor is { } editor )
			return editor( context.App, scope );
		if ( definition.Choices is { Count: > 0 } choices )
			return BuildSegments( definition.Title, choices, ComputeShownChoice( definition, value ), picked => context.App.Settings.SetValue( definition, scope, picked ) );

		return definition.Kind switch
		{
			SettingKind.Boolean => BuildSwitch( definition, scope, (bool)value ),
			SettingKind.Integer => BuildStepper( definition, scope, (int)value ),
			_ => BuildField( definition, scope, value, FieldWidth ),
		};
	}

	/// <summary>Builds the sidebar: the heading, the search field, and the section list, whose selection slides to the shown section.</summary>
	private Container BuildSidebar( IReadOnlyList<SettingsTab> tabs, string? shown )
	{
		var theme = Theme.Current;
		var children = new List<Blob>
		{
			new Text { Content = "Settings", FontSize = SidebarHeadingSize, FontWeight = TitleWeight, Margin = new Edges( 0, theme.Spacing * 0.75, theme.Spacing, theme.Spacing * 0.75 ) },
			BuildSearchField(),
		};

		var items = new List<Blob>();
		var index = -1;
		foreach ( var tab in tabs )
		{
			var isShown = tab.Id == shown;
			if ( isShown )
				index = items.Count;
			items.Add( BuildNavItem( tab, isShown ) );
		}

		// One selection rectangle behind the items moves between them, rather than each item lighting up on its own.
		if ( index >= 0 )
		{
			var duration = SelectionMoveMs;
			items.Insert( 0, new Container
			{
				Key = "selection",
				Position = PositionType.Absolute,
				Left = 0,
				Right = 0,
				Top = index * (NavItemHeight + NavItemGap),
				Height = NavItemHeight,
				BorderRadius = theme.Radius,
				BackgroundColor = theme.Hover,
				LayoutTransition = duration > 0 ? new( duration, Easing.EaseOut ) : null,
			} );
		}

		children.Add( new Container
		{
			Key = "modules",
			FlexGrow = 1,
			MinHeight = 0,
			Padding = new Edges( 0, ViewStyle.TrackWidth, 0, 0 ),
			OverflowY = Overflow.Scroll,
			ScrollbarY = ViewStyle.GetScrollbar(),
			Children = [new Container { Gap = NavItemGap, Children = items }],
		} );

		return new Container
		{
			Key = "sidebar",
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = "Settings sections",
			Width = SidebarWidth,
			FlexShrink = 0,
			Padding = new Edges( ContentPadding * 0.75, theme.Spacing * 1.25 ),
			MinHeight = 0,
			Gap = 0,
			BorderColor = theme.Divider,
			BorderWidth = new Edges( 0, theme.BorderWidth, 0, 0 ),
			Children = children,
		};
	}

	/// <summary>Builds one section's link in the sidebar, bright and bold when shown; the selection rectangle behind it marks it.</summary>
	private Button BuildNavItem( SettingsTab tab, bool isShown )
	{
		var theme = Theme.Current;
		void Show() => context.Run( () =>
		{
			_tab.Value = tab.Id;
			_ = _main.ScrollTo( null, 0 );
			_query.Value = "";
			_focus.Value = "";
		} );
		return new Button
		{
			Key = "tab:" + tab.Id,
			Height = NavItemHeight,
			Padding = new Edges( 0, theme.Spacing * 1.25 ),
			JustifyContent = JustifyContent.Center,
			AlignItems = AlignItems.FlexStart,
			BorderRadius = theme.Radius,
			BackgroundColor = Color.Transparent,
			Color = isShown ? theme.Text : theme.Muted,
			Focusable = true,
			Cursor = Cursor.Pointer,
			AccessibilityName = isShown ? $"{tab.Title} settings, shown" : $"{tab.Title} settings",
			OnClick = Show,
			KeyBindings =
			[
				new( Key.Enter, KeyModifiers.None, Show ),
				new( Key.Space, KeyModifiers.None, Show ),
			],
			HoverStyle = isShown ? new Style { Color = theme.Text } : new Style { Color = theme.Text, BackgroundColor = theme.Raised },
			FocusStyle = new Style { Color = theme.Text, BorderColor = theme.Accent },
			BorderWidth = theme.BorderWidth,
			BorderColor = Color.Transparent,
			Children = [new Text { Content = tab.Title, FontWeight = isShown ? TitleWeight : 400, TextWrap = TextWrap.NoWrap, TextTrimming = TextTrimming.Ellipsis }],
		};
	}

	/// <summary>Builds a segmented control with the picked value raised; its segments are touch-sized on a compact screen.</summary>
	private Row BuildSegments( string name, IReadOnlyList<SettingChoice> choices, object picked, Action<object> pick )
	{
		var segments = Theme.Current.BuildSegments( name, [.. choices.Select( choice => (choice.Value, choice.Label) )], picked, value => context.Run( () => pick( value ) ) );
		if ( IsCompact )
		{
			// The control's frame and inset add 4 to its segments' height.
			foreach ( var segment in segments.Children.OfType<Button>() )
				segment.MinHeight = TouchSize - 4;
		}
		return segments;
	}

	/// <summary>Builds an on and off switch for a boolean setting.</summary>
	private Blob BuildSwitch( SettingDefinition definition, SettingsScope scope, bool isOn ) =>
		BuildToggle( definition.Title, isOn, isEnabled: true, () => context.App.Settings.SetValue( definition, scope, !isOn ) );

	/// <summary>Builds an on and off switch whose flip runs guarded by the panel; on a compact screen a touch-sized area around it flips it too.</summary>
	/// <param name="name">What the switch turns on, for screen readers.</param>
	/// <param name="isOn">Whether it is on.</param>
	/// <param name="isEnabled">Whether it takes clicks.</param>
	/// <param name="toggle">Flips it.</param>
	protected Blob BuildToggle( string name, bool isOn, bool isEnabled, Action toggle )
	{
		void Toggle() => context.Run( toggle );
		var button = Theme.Current.BuildSwitch( name, isOn, Toggle, isEnabled );
		if ( !IsCompact )
			return button;

		// The switch is smaller than a finger: a tap beside it, in the touch-sized area around it, flips it too.
		return new Container
		{
			MinWidth = TouchSize,
			Height = TouchSize,
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			OnClick = isEnabled ? Toggle : null,
			Children = [button],
		};
	}

	/// <summary>Builds a stepper: minus, the value with its unit, which takes typing too, and plus; each button moves by the setting's step within its bounds.</summary>
	private Row BuildStepper( SettingDefinition definition, SettingsScope scope, int value )
	{
		var theme = Theme.Current;
		Button BuildStep( string glyph, string name, int target )
		{
			var step = BuildQuiet( glyph, () => context.Run( () => context.App.Settings.SetValue( definition, scope, target ) ),
				isEnabled: target != value && definition.IsValidValue( target ), name: $"{name} {definition.Title}" );
			if ( IsCompact )
			{
				step.MinWidth = TouchSize;
				step.JustifyContent = JustifyContent.Center;
			}
			return step;
		}
		var down = BuildStep( "−", "Decrease", Math.Max( definition.Minimum, value - definition.Step ) );
		var up = BuildStep( "+", "Increase", Math.Min( definition.Maximum, value + definition.Step ) );
		var field = BuildField( definition, scope, value, StepperValueWidth );
		field.BorderWidth = 0;
		field.BackgroundColor = Color.Transparent;
		var children = new List<Blob> { down, field };
		if ( definition.Unit is { } unit )
			children.Add( new Text { Content = unit, Color = theme.Muted, Margin = new Edges( 0, theme.Spacing, 0, 0 ) } );
		children.Add( up );
		return new Row
		{
			Height = ControlHeight,
			AlignItems = AlignItems.Center,
			Padding = new Edges( 0, 2 ),
			BackgroundColor = theme.Canvas,
			BorderColor = theme.Border,
			BorderWidth = theme.BorderWidth,
			BorderRadius = theme.Radius + 2,
			Children = children,
		};
	}

	/// <summary>Builds a text field that saves on Enter or when it loses focus.</summary>
	private TextEntry BuildField( SettingDefinition definition, SettingsScope scope, object value, int width ) => new()
	{
		Value = Convert.ToString( value, CultureInfo.InvariantCulture ) ?? "",
		Width = width,
		MaxWidth = Length.Percent( 100 ),
		Height = ControlHeight,
		Padding = new Edges( 0, Theme.Current.Spacing ),
		BackgroundColor = Theme.Current.Canvas,
		BorderColor = Theme.Current.Border,
		BorderWidth = Theme.Current.BorderWidth,
		BorderRadius = Theme.Current.Radius + 2,
		AccessibilityName = definition.Title,
		OnChange = text => _drafts[(scope, definition)] = text,
		OnBlur = _ => context.Run( () => UpdateDraft( definition, scope ) ),
		OnSubmit = text => context.Run( () =>
		{
			_drafts.Remove( (scope, definition) );
			UpdateValue( definition, scope, text );
		} ),
	};

	/// <summary>Builds a small borderless button that lights up under the pointer; touch-sized on a compact screen.</summary>
	/// <param name="label">The button's text.</param>
	/// <param name="action">What it does.</param>
	/// <param name="isEnabled">Whether it takes clicks.</param>
	/// <param name="name">Its accessible name, or null for its text.</param>
	protected Button BuildQuiet( string label, Action action, bool isEnabled = true, string? name = null )
	{
		var theme = Theme.Current;
		var button = theme.BuildButton( label, action, isEnabled );
		button.BackgroundColor = Color.Transparent;
		button.BorderWidth = 0;
		button.Height = IsCompact ? TouchSize : EditorHeight - 4;
		button.Padding = new Edges( 0, theme.Spacing );
		button.HoverStyle = new Style { BackgroundColor = theme.Hover };
		if ( name is not null )
			button.AccessibilityName = name;
		return button;
	}

	/// <summary>Saves edits still pending when the panel closes, so they are not silently discarded.</summary>
	public override void Closed()
	{
		foreach ( var (scope, definition) in _drafts.Keys.ToArray() )
		{
			// At application exit a feature module may already be unloaded; its setting can no longer be stored.
			if ( context.App.Settings.Definitions.Contains( definition ) )
				UpdateDraft( definition, scope );
		}
	}

	/// <summary>Saves text left in an editor without Enter, unless it still matches the displayed value.</summary>
	private void UpdateDraft( SettingDefinition definition, SettingsScope scope )
	{
		if ( !_drafts.Remove( (scope, definition), out var text ) )
			return;

		// Storing an unchanged value would turn an inherited setting into an explicit override.
		var shown = Convert.ToString( context.App.Settings.GetValue( definition, scope ), CultureInfo.InvariantCulture );
		if ( text == shown )
			return;

		UpdateValue( definition, scope, text );
	}

	/// <summary>Parses a submitted editor value before applying the definition's validation rules.</summary>
	private void UpdateValue( SettingDefinition definition, SettingsScope scope, string text )
	{
		if ( definition.Kind == SettingKind.Integer )
		{
			if ( int.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value ) )
				context.App.Settings.SetValue( definition, scope, value );
			else
				context.App.ReportError( definition.Title, new ArgumentException( "Enter a whole number." ) );

			return;
		}

		context.App.Settings.SetValue( definition, scope, text );
	}
}
