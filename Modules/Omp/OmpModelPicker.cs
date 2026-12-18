using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Omp;

/// <summary>Configures a model picker for one account profile.</summary>
/// <param name="Service">The service that lists the profile's models.</param>
/// <param name="Profile">The account profile whose models are listed.</param>
/// <param name="Current">The selector in use where the picker opened, or empty.</param>
/// <param name="Default">The profile's default selector, or empty for Omp's own default.</param>
/// <param name="UseLabel">The label of the main action, such as "Use for this chat".</param>
/// <param name="Use">Applies the chosen model with the main action.</param>
/// <param name="MakeDefault">Saves the chosen model as the profile's default, or null to leave that action out.</param>
/// <param name="OpenSetup">Opens Omp setup for accounts and sign-in, or null to leave that action out.</param>
/// <param name="OpenRouting">Opens Omp's model roles, fallback chains and presets, or null to leave that action out.</param>
/// <param name="Close">Closes the picker.</param>
/// <param name="ReadCatalog">Reads a live session's model stats and picker order (<see cref="OmpModelCatalog.ReadAsync"/>), or null without a session; the
/// picker then shows no scores, roles or frontier.</param>
/// <param name="Effort">The session's effort, such as "high", or empty to leave the effort bar out.</param>
/// <param name="ChangeEffort">Steps the session to its next effort, or null when it cannot change.</param>
public sealed record OmpModelPickerInput(
	OmpService Service,
	SettingsProfile Profile,
	string Current,
	string Default,
	string UseLabel,
	Action<OmpModelInfo> Use,
	Action<OmpModelInfo>? MakeDefault,
	Action? OpenSetup,
	Action? OpenRouting,
	Action Close,
	Func<CancellationToken, Task<System.Text.Json.JsonElement>>? ReadCatalog = null,
	string Effort = "",
	Action? ChangeEffort = null );

/// <summary>Shows a searchable, keyboard-driven model list over its panel, with a rail of providers that filters it, and beside it the frontier of
/// intelligence against price.</summary>
/// <remarks>
/// Recent models come first, then every available one; with a live session (<see cref="OmpModelPickerInput.ReadCatalog"/>) they follow Omp's own
/// picker order and show each model's intelligence score and the roles it holds, and a search starting with <c>@</c> lists the roles.
/// </remarks>
public sealed partial class OmpModelPicker : GuardedCell<OmpModelPickerInput>
{
	/// <summary>Defines how long hover, press and highlight changes take, in milliseconds.</summary>
	private const double FastMs = 140;

	/// <summary>Defines the list card's width in logical pixels, when there is room for it.</summary>
	private const int ListWidth = 540;

	/// <summary>Defines the narrowest the list card shrinks to beside the frontier, in logical pixels.</summary>
	private const int ListMinWidth = 380;

	/// <summary>Defines the widest the frontier card grows, in logical pixels.</summary>
	private const int ChartWidth = 500;

	/// <summary>Defines the narrowest the frontier card shows at, in logical pixels; below it and the list's narrowest, the list shows alone.</summary>
	private const int ChartMinWidth = 280;

	/// <summary>Defines the space between the two cards, in logical pixels.</summary>
	private const int CardGap = 12;

	/// <summary>Defines the cards' share of their panel height.</summary>
	private const double PickerHeightPercent = 85;

	/// <summary>Defines the tallest the cards grow, in logical pixels.</summary>
	private const int PickerMaxHeight = 560;

	/// <summary>Defines the space kept around the cards inside their panel, in logical pixels.</summary>
	private const int PickerMargin = 24;

	/// <summary>Defines the cards' corner radius in logical pixels.</summary>
	private const int PickerRadius = 12;

	/// <summary>Defines the opacity of the backdrop that dims the panel behind the picker.</summary>
	private const double BackdropOpacity = 0.6;

	/// <summary>Defines the provider rail's width in logical pixels.</summary>
	private const int RailWidth = 44;

	/// <summary>Defines a provider badge's size in a list row, in logical pixels.</summary>
	private const int BadgeSize = 18;

	/// <summary>Defines a provider button's size on the rail, in logical pixels.</summary>
	private const int RailButtonSize = 30;

	/// <summary>Defines the intelligence column's width in logical pixels.</summary>
	private const int IntWidth = 30;

	/// <summary>Defines the check column's width in logical pixels.</summary>
	private const int CheckWidth = 18;

	/// <summary>Defines the title and badge emphasis weight.</summary>
	private const int TitleWeight = 600;

	/// <summary>Defines the People glyph from Segoe Fluent Icons, on the rail's roles button.</summary>
	private const string RolesGlyph = "\uE716";

	/// <summary>Defines the Search glyph from Segoe Fluent Icons, before the search field.</summary>
	private const string SearchGlyph = "\uE721";

	/// <summary>Defines what starts a search of roles rather than models.</summary>
	private const string RolePrefix = "@";

	/// <summary>Holds the check drawn beside the model in use.</summary>
	private static readonly VectorPath Check = VectorPath.Parse( "M2.5 6.5 L5 9 L9.5 3.5", new ElementRect { Width = 12, Height = 12 } );

	/// <summary>Registers Segoe Fluent Icons for the rail's and the search's glyphs.</summary>
	private static readonly FontSource IconFont = SystemFonts.Register( "Lokn Picker Icons", 400, italic: false, "SegoeIcons.ttf" );

	/// <summary>Retains the listed models; empty until the first list arrives.</summary>
	private readonly State<IReadOnlyList<OmpModelInfo>> _models = new( [] );

	/// <summary>Retains the live session's stats and order, or <see cref="OmpPickerCatalog.Empty"/> without one.</summary>
	private readonly State<OmpPickerCatalog> _catalog = new( OmpPickerCatalog.Empty );

	/// <summary>Reports whether a list has arrived, so an empty one reads as "none available" rather than "loading".</summary>
	private readonly State<bool> _isLoaded = new( false );

	/// <summary>Retains why the models could not be listed.</summary>
	private readonly State<string> _error = new( "" );

	/// <summary>Retains the search text.</summary>
	private readonly State<string> _query = new( "" );

	/// <summary>Retains the provider the rail filters the list to, or empty for every provider.</summary>
	private readonly State<string> _provider = new( "" );

	/// <summary>Retains the highlighted row's position in the visible list.</summary>
	private readonly State<int> _highlight = new( 0 );

	/// <summary>Targets the search field, which takes focus when the picker opens.</summary>
	private readonly ElementHandle _search = new();

	/// <summary>Targets the model list, which keyboard moves scroll to the highlighted row.</summary>
	private readonly ElementHandle _list = new();

	/// <summary>Measures the available overlay area to decide whether the frontier chart fits beside the list.</summary>
	private readonly ElementHandle _surface = new();

	/// <summary>Stores the last measured overlay content size.</summary>
	private readonly State<LayoutSize> _surfaceSize = new( default );

	/// <summary>Builds one list row; the same delegate on every build lets unchanged rows be reused.</summary>
	private readonly Func<PickerListRow, Blob> _buildListRow;

	/// <summary>Creates the picker and its list row builder.</summary>
	public OmpModelPicker() => _buildListRow = BuildListRow;

	/// <summary>Shows the last catalog for the profile at once, when there is one, before the first build.</summary>
	protected override void InputChanged( OmpModelPickerInput input )
	{
		if ( !_isLoaded.Value && input.Service.GetCachedModels( input.Profile ) is { } cached )
			UpdateModels( cached );
	}

	/// <summary>Focuses the search, lists the profile's models again, so a new sign-in or account shows up, and reads the live session's stats.</summary>
	protected override void Mounted()
	{
		_surface.MetricsChanged += UpdateSurfaceSize;
		_search.Focus();
		_ = UpdateModelsAsync();
		if ( Input.ReadCatalog is { } read )
			_ = UpdateCatalogAsync( read );
	}

	/// <summary>Stops listening for overlay size changes.</summary>
	protected override void Unmounting() => _surface.MetricsChanged -= UpdateSurfaceSize;

	/// <summary>Records the overlay's inner size when it changes.</summary>
	private void UpdateSurfaceSize( ElementMetrics metrics )
	{
		var next = new LayoutSize( metrics.ContentBox.Width, metrics.ContentBox.Height );
		if ( _surfaceSize.Value != next )
			_surfaceSize.Value = next;
	}

	/// <summary>Builds the dimmed backdrop and the cards: the list beside the frontier when there is room for both, else the list alone.</summary>
	protected override Blob BuildView( OmpModelPickerInput input )
	{
		var rows = ComputeRows( input );
		var highlight = rows.Count == 0 ? -1 : Math.Clamp( _highlight.Value, 0, rows.Count - 1 );
		var chosen = highlight < 0 ? null : rows[highlight].Model;
		var theme = Theme.Current;
		var measured = _surfaceSize.Value;
		var size = measured.Width > 0 && measured.Height > 0
			? measured
			: new LayoutSize( Math.Max( 0, Host.Size.Width - PickerMargin * 2 ), Math.Max( 0, Host.Size.Height - PickerMargin * 2 ) );
		var isWide = size.Width >= ListMinWidth + CardGap + ChartMinWidth;
		var cards = new List<Blob> { BuildListCard( rows, highlight, chosen, input, isWide ) };
		if ( isWide )
			cards.Add( BuildFrontier( rows, chosen, input ) );
		return new Container
		{
			Key = "model-picker",
			Handle = _surface,
			Position = PositionType.Absolute,
			Left = 0,
			Top = 0,
			Right = 0,
			Bottom = 0,
			Padding = PickerMargin,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			Children =
			[
				// The backdrop sits behind the cards as a sibling, so a click on a card never reaches it.
				new Container
				{
					Position = PositionType.Absolute,
					Left = 0,
					Top = 0,
					Right = 0,
					Bottom = 0,
					BackgroundColor = theme.Canvas.WithOpacity( BackdropOpacity ),
					OnPointerDown = _ => UpdateClose(),
				},
				new Container
				{
					FlexGrow = 1,
					MinHeight = 0,
					MinWidth = 0,
					Width = Length.Percent( 100 ),
					Height = Length.Percent( 100 ),
					AlignItems = AlignItems.Center,
					JustifyContent = JustifyContent.Center,
					Children =
					[
						new Row
						{
							Key = "model-picker-cards",
							Gap = CardGap,
							Width = Length.Percent( 100 ),
							MaxWidth = ListWidth + CardGap + ChartWidth,
							Height = Math.Min( PickerMaxHeight, size.Height * PickerHeightPercent / 100 ),
							JustifyContent = JustifyContent.Center,
							Children = cards,
						},
					],
				},
			],
		};
	}

	/// <summary>Builds the list card: the provider rail, then the search, the list and the bottom bar.</summary>
	private Row BuildListCard( IReadOnlyList<PickerRow> rows, int highlight, OmpModelInfo? chosen, OmpModelPickerInput input, bool isWide ) => new()
	{
		Key = "model-picker-list-card",
		AccessibilityRole = AccessibilityRole.Group,
		AccessibilityName = "Switch model",
		Width = isWide ? ListWidth : Length.Percent( 100 ),
		MaxWidth = ListWidth,
		MinWidth = isWide ? ListMinWidth : 0,
		FlexShrink = 1,
		MinHeight = 0,
		Overflow = Overflow.Hidden,
		BackgroundColor = Theme.Current.Raised,
		BorderColor = Theme.Current.Border,
		BorderWidth = Theme.Current.BorderWidth,
		BorderRadius = PickerRadius,
		Children =
		[
			BuildRail(),
			new Container
			{
				FlexGrow = 1,
				MinWidth = 0,
				MinHeight = 0,
				Children =
				[
					BuildHeader( highlight, rows, input ),
					BuildList( rows, highlight, input ),
					BuildFooter( chosen, input ),
				],
			},
		],
	};

	/// <summary>Builds the rail: the roles button, then a badge per provider that filters the list to it.</summary>
	private Container BuildRail()
	{
		var theme = Theme.Current;
		var isRoles = _query.Value.StartsWith( RolePrefix, StringComparison.Ordinal );
		var buttons = new List<Blob>
		{
			BuildRailButton( "roles", "Roles: models by the role they hold", isRoles, () =>
			{
				_query.Value = isRoles ? "" : RolePrefix;
				_highlight.Value = 0;
				_search.Focus();
			}, new Text { Content = RolesGlyph, FontFamily = IconFont.Family, FontSize = 14, Color = isRoles ? theme.Text : theme.Muted } ),
		};
		foreach ( var provider in _models.Value.Select( model => model.Provider ).Distinct( StringComparer.Ordinal ) )
		{
			var isOn = _provider.Value == provider;
			buttons.Add( BuildRailButton( "provider:" + provider, isOn ? $"Show every provider, not only {provider}" : $"Show only {provider}", isOn, () =>
			{
				_provider.Value = isOn ? "" : provider;
				_highlight.Value = 0;
			}, BuildBadge( provider, BadgeSize ) ) );
		}

		return new Container
		{
			Key = "model-picker-rail",
			Width = RailWidth,
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing / 2,
			Padding = new Edges( theme.Spacing, 0 ),
			BorderWidth = new Edges( 0, theme.BorderWidth, 0, 0 ),
			BorderColor = theme.Border,
			OverflowY = Overflow.Scroll,
			Children = buttons,
		};
	}

	/// <summary>Builds one rail button around its icon, filled while it is on.</summary>
	private static Button BuildRailButton( string key, string name, bool isOn, Action action, Blob icon )
	{
		var theme = Theme.Current;
		return new Button
		{
			Key = key,
			AccessibilityName = name,
			Focusable = false,
			Cursor = Cursor.Pointer,
			Width = RailButtonSize,
			Height = RailButtonSize,
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BorderRadius = theme.Radius,
			BackgroundColor = isOn ? theme.Hover : Color.Transparent,
			TransitionDuration = TimeSpan.FromMilliseconds( FastMs ),
			TransitionEasing = Easing.EaseOut,
			TransitionProperties = [TransitionProperty.BackgroundColor, TransitionProperty.Transform],
			HoverStyle = new Style { BackgroundColor = theme.Hover },
			ActiveStyle = new Style { Transform = new Transform { Scale = 0.9 } },
			OnClick = action,
			Children = [icon],
		};
	}

	/// <summary>Builds the search field that drives the list from the keyboard, and the intelligence column's label.</summary>
	private Row BuildHeader( int highlight, IReadOnlyList<PickerRow> rows, OmpModelPickerInput input )
	{
		var theme = Theme.Current;
		void Move( int step )
		{
			if ( rows.Count == 0 )
				return;
			var next = Math.Clamp( highlight + step, 0, rows.Count - 1 );
			_highlight.Value = next;
			// The list takes the new rows on the next build, so it scrolls to the highlighted one after that.
			Post( () => _list.ScrollToItem( rows[next].Key, ScrollAlignment.Nearest, true ) );
		}

		var children = new List<Blob>
		{
			new Text { Content = SearchGlyph, FontFamily = IconFont.Family, FontSize = 12, Color = theme.Muted, FlexShrink = 0 },
			new TextEntry
			{
				Handle = _search,
				Value = _query.Value,
				Placeholder = _catalog.Value.Stats.Count > 0 ? "Search, @ for roles…" : "Search models…",
				AccessibilityName = "Search models",
				FlexGrow = 1,
				MinWidth = 0,
				Padding = 0,
				BorderWidth = 0,
				BackgroundColor = Color.Transparent,
				OnChange = value =>
				{
					_query.Value = value;
					_highlight.Value = 0;
				},
				OnSubmit = _ =>
				{
					if ( highlight >= 0 )
						UpdateUse( rows[highlight].Model, input );
				},
				OnKeyDown = e =>
				{
					if ( e.Modifiers != KeyModifiers.None )
						return false;
					switch ( e.Key )
					{
						case Key.Down: Move( 1 ); break;
						case Key.Up: Move( -1 ); break;
						case Key.PageDown: Move( 10 ); break;
						case Key.PageUp: Move( -10 ); break;
						case Key.Escape: UpdateClose(); break;
						default: return false;
					}
					e.StopPropagation();
					e.PreventDefault();
					return true;
				},
			},
		};
		if ( _catalog.Value.Stats.Count > 0 )
			children.Add( BuildColumn( "Int", IntWidth + CheckWidth + theme.Spacing / 2, theme.Muted ) );

		return new Row
		{
			Key = "model-picker-header",
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing,
			Padding = new Edges( theme.Spacing * 1.25, theme.Spacing * 2 ),
			BorderWidth = new Edges( 0, 0, theme.BorderWidth, 0 ),
			BorderColor = theme.Border,
			Children = children,
		};
	}

	/// <summary>Builds the virtual list: section headings with their counts, then one row per model; or a note when there is no model to show.</summary>
	private Blob BuildList( IReadOnlyList<PickerRow> rows, int highlight, OmpModelPickerInput input )
	{
		var theme = Theme.Current;
		if ( rows.Count == 0 )
		{
			var note = !_isLoaded.Value ? (_error.Value.Length > 0 ? _error.Value : "Loading models…")
				: _models.Value.Count == 0 ? $"No models are available for {input.Profile}. Sign in to its Omp account in setup, then open this again."
				: _query.Value.StartsWith( RolePrefix, StringComparison.Ordinal ) ? "No model holds a role that matches."
				: "No models match your search.";
			return new Container { Key = "model-picker-list", FlexGrow = 1, MinHeight = 0, Padding = new Edges( theme.Spacing / 2, theme.Spacing ), Children = [BuildNote( note )] };
		}

		var stats = _catalog.Value.Stats;
		var items = new List<PickerListRow>();
		string? section = null;
		foreach ( var (index, row) in rows.Index() )
		{
			if ( row.Section != section )
			{
				section = row.Section;
				items.Add( new( "section:" + section, section, rows.Count( item => item.Section == section ), -1, null, null, null, false, false, false ) );
			}

			items.Add( new( row.Key, row.Section, 0, index, row.Model, row.Role, stats.GetValueOrDefault( row.Model.Selector ), index == highlight,
				row.Model.Selector == input.Current, row.Model.Selector == input.Default ) );
		}

		return new Virtual
		{
			Key = "model-picker-list",
			Handle = _list,
			Source = new MeasuredRowsSource<PickerListRow>( items, _buildListRow, static _ => Theme.Current.ControlHeight, FollowEnd: false ),
			AccessibilityName = "Models",
			FlexGrow = 1,
			MinHeight = 0,
			Padding = new Edges( theme.Spacing / 2, theme.Spacing ),
			OverflowX = Overflow.Hidden,
			ScrollbarY = ViewStyle.GetScrollbar(),
		};
	}

	/// <summary>Builds one list row: a section heading or a model.</summary>
	private Blob BuildListRow( PickerListRow row ) => row.Model is { } model ? BuildRow( row, model ) : BuildSection( row.Section, row.Count );

	/// <summary>Builds a section heading with its count.</summary>
	private static Row BuildSection( string title, int count )
	{
		var theme = Theme.Current;
		return new Row
		{
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing / 2,
			Padding = new Edges( theme.Spacing * 0.75, theme.Spacing, theme.Spacing / 4, theme.Spacing ),
			Children =
			[
				new Text { Content = title, FontSize = ViewStyle.SmallSize, Color = theme.Muted },
				new Text { Content = count.ToString(), FontSize = ViewStyle.SmallSize, Color = theme.Inactive },
			],
		};
	}

	/// <summary>Builds one model row: its provider badge, its id with any organization muted, its roles and a context warning, then its intelligence
	/// score and a check on the model in use.</summary>
	private Button BuildRow( PickerListRow row, OmpModelInfo model )
	{
		var theme = Theme.Current;
		var slash = model.Id.LastIndexOf( '/' );
		var label = slash > 0
			? new Text( [new TextSpan( model.Id[..(slash + 1)], new Style { Color = theme.Muted } ), new TextSpan( model.Id[(slash + 1)..], null! )] )
			: new Text { Content = model.Id };
		label.Color = theme.Text;
		// The id keeps its width; the role chips after it are what the row cuts when it runs out of room.
		label.MinWidth = 0;
		label.FlexShrink = 0;
		label.TextWrap = TextWrap.NoWrap;
		label.TextTrimming = TextTrimming.Ellipsis;
		var name = new List<Blob> { BuildBadge( model.Provider, BadgeSize ) };
		if ( row.Role is { } role )
			name.Add( BuildChip( RolePrefix + role.Label, theme.Accent, isExplicit: true ) );
		name.Add( label );
		if ( row.IsDefault )
			name.Add( BuildChip( "default", theme.Muted, isExplicit: true ) );
		foreach ( var held in row.Stats?.Roles ?? [] )
		{
			// The profile's default is Loom's to say, beside Omp's own roles.
			if ( held.Role != "default" && held.Role != row.Role?.Role )
				name.Add( BuildChip( held.Label, theme.Muted, !held.IsAuto ) );
		}
		if ( row.Stats is { IsOverContext: true } )
			name.Add( BuildChip( $"ctx>{FormatTokens( model.ContextWindow )}", theme.AnsiYellow, isExplicit: false, isWarning: true ) );

		return new Button
		{
			AccessibilityName = "Select " + model.Selector,
			Focusable = false,
			Cursor = Cursor.Pointer,
			FlexDirection = FlexDirection.Row,
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing / 2,
			Height = theme.ControlHeight,
			Padding = new Edges( 0, theme.Spacing ),
			BorderRadius = theme.Radius,
			BackgroundColor = row.IsHighlighted ? theme.Hover : Color.Transparent,
			TransitionDuration = TimeSpan.FromMilliseconds( FastMs ),
			TransitionEasing = Easing.EaseOut,
			TransitionProperties = [TransitionProperty.BackgroundColor],
			OnPointerEnter = _ => _highlight.Value = row.Index,
			OnClick = () => UpdateUse( model, Input ),
			Children =
			[
				new Row { AlignItems = AlignItems.Center, Gap = theme.Spacing, FlexGrow = 1, FlexShrink = 1, MinWidth = 0, Overflow = Overflow.Hidden, Children = name },
				BuildColumn( row.Stats?.Intelligence is { } score ? Math.Round( score ).ToString( System.Globalization.CultureInfo.InvariantCulture ) : "", IntWidth, theme.Muted ),
				new Container
				{
					Width = CheckWidth,
					FlexShrink = 0,
					AlignItems = AlignItems.End,
					Children = row.IsCurrent
						?
						[
							new Shape
							{
								Path = Check,
								Fit = ContentFit.Contain,
								Width = 12,
								Height = 12,
								Stroke = new Stroke( new Paint( theme.Success ), 1.5, cap: StrokeCap.Round, join: StrokeJoin.Round ),
							},
						]
						: [],
				},
			],
		};
	}

	/// <summary>Builds the bottom bar: the session's effort, which a click steps, then the default, setup and routing actions.</summary>
	private Row BuildFooter( OmpModelInfo? model, OmpModelPickerInput input )
	{
		var theme = Theme.Current;
		var children = new List<Blob>();
		if ( input.Effort.Length > 0 )
			children.Add( BuildEffort( input ) );
		children.Add( new Container { FlexGrow = 1 } );
		if ( model is not null && input.MakeDefault is { } makeDefault && model.Selector != input.Default )
			children.Add( BuildAction( "Make default", () => InvokeInputCallback( makeDefault, model ) ) );
		if ( input.OpenSetup is { } openSetup )
			children.Add( BuildAction( "Accounts", () => InvokeInputCallback( openSetup ) ) );
		if ( input.OpenRouting is { } openRouting )
			children.Add( BuildAction( "Routing", () => InvokeInputCallback( openRouting ) ) );

		return new Row
		{
			Key = "model-picker-footer",
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing / 2,
			Padding = new Edges( theme.Spacing, theme.Spacing ),
			BorderWidth = new Edges( theme.BorderWidth, 0, 0, 0 ),
			BorderColor = theme.Border,
			Children = children,
		};
	}

	/// <summary>Builds the effort bar: the session's effort and the provider of the model in use on a lit band; a click steps to the next effort.</summary>
	private Button BuildEffort( OmpModelPickerInput input )
	{
		var theme = Theme.Current;
		var provider = input.Current.Split( '/' )[0];
		var canChange = input.ChangeEffort is not null;
		var text = new List<TextSpan> { new( input.Effort, new Style { FontWeight = TitleWeight } ) };
		if ( provider.Length > 0 )
			text.Add( new( " · " + provider, null! ) );
		return new Button
		{
			Key = "model-picker-effort",
			AccessibilityName = canChange ? $"Effort {input.Effort}; change it" : $"Effort {input.Effort}",
			Focusable = false,
			Disabled = !canChange,
			Cursor = canChange ? Cursor.Pointer : Cursor.Default,
			FlexGrow = 1,
			MaxWidth = 340,
			Height = 24,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BorderRadius = 12,
			BackgroundGradient = new LinearGradient( 90, theme.AnsiMagenta, theme.AnsiBrightMagenta, theme.AnsiMagenta.WithOpacity( 0.6 ) ),
			TransitionDuration = TimeSpan.FromMilliseconds( FastMs ),
			TransitionEasing = Easing.EaseOut,
			TransitionProperties = [TransitionProperty.Opacity, TransitionProperty.Transform],
			HoverStyle = new Style { Opacity = 0.92, Transform = new Transform { Scale = 1.02 } },
			ActiveStyle = new Style { Transform = new Transform { Scale = 0.97 } },
			OnClick = () =>
			{
				if ( input.ChangeEffort is { } change )
					InvokeInputCallback( change );
			},
			Children = [new Text( [.. text] ) { FontSize = ViewStyle.SmallSize, Color = theme.Panel, TextWrap = TextWrap.NoWrap }],
		};
	}

	/// <summary>Lists the rows the search, the rail's provider and the roles mode leave: in roles mode one row per role held; otherwise recent models
	/// first, then every model, in the live session's picker order when there is one.</summary>
	private List<PickerRow> ComputeRows( OmpModelPickerInput input )
	{
		var rows = new List<PickerRow>();
		if ( _models.Value is not { Count: > 0 } models )
			return rows;

		var catalog = _catalog.Value;
		var bySelector = models.ToDictionary( model => model.Selector );
		var provider = _provider.Value;
		var query = _query.Value;
		if ( query.StartsWith( RolePrefix, StringComparison.Ordinal ) )
		{
			var term = query[RolePrefix.Length..].Trim();
			IEnumerable<string> ordered = catalog.Order.Count > 0 ? catalog.Order : models.Select( model => model.Selector );
			foreach ( var selector in ordered )
			{
				if ( !bySelector.TryGetValue( selector, out var model ) || (provider.Length > 0 && model.Provider != provider) )
					continue;
				foreach ( var role in catalog.Stats.GetValueOrDefault( selector )?.Roles ?? [] )
				{
					if ( role.Label.Contains( term, StringComparison.OrdinalIgnoreCase ) || role.Role.Contains( term, StringComparison.OrdinalIgnoreCase ) )
						rows.Add( new( "Roles", model, role ) );
				}
			}
			return rows;
		}

		var words = query.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
		bool IsMatch( OmpModelInfo model ) => (provider.Length == 0 || model.Provider == provider)
			&& words.All( word => model.Selector.Contains( word, StringComparison.OrdinalIgnoreCase ) || model.Name.Contains( word, StringComparison.OrdinalIgnoreCase ) );
		var recent = catalog.Order.Count > 0
			? catalog.Order.Take( catalog.Recent )
			: new[] { input.Current, input.Default }.Concat( input.Service.GetRecentModels( input.Profile ) );
		var listed = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var selector in recent.Where( selector => selector.Length > 0 ) )
		{
			if ( bySelector.TryGetValue( selector, out var model ) && IsMatch( model ) && listed.Add( selector ) )
				rows.Add( new( "Recent", model, null ) );
		}

		// Omp's order first, then any model it did not rank, in the catalog's order.
		var rest = catalog.Order.Count > 0
			? catalog.Order.Where( bySelector.ContainsKey ).Select( selector => bySelector[selector] ).Concat( models )
			: models;
		var all = catalog.Order.Count > 0 ? "Models" : "All";
		foreach ( var model in rest )
		{
			if ( IsMatch( model ) && listed.Add( model.Selector ) )
				rows.Add( new( all, model, null ) );
		}
		return rows;
	}

	/// <summary>Lists the profile's models off the UI thread and shows them; a failure only shows when there is nothing to show instead.</summary>
	private async Task UpdateModelsAsync()
	{
		var input = Input;
		try
		{
			var models = await input.Service.GetModelsAsync( input.Profile, Lifetime ).ConfigureAwait( false );
			Post( () => UpdateModels( models ) );
		}
		catch ( Exception error ) when ( error is not OperationCanceledException )
		{
			Post( () => _error.Value = "Could not list models: " + error.Message );
		}
	}

	/// <summary>Reads the live session's stats and order off the UI thread; without them the list shows as it would without a session.</summary>
	private async Task UpdateCatalogAsync( Func<CancellationToken, Task<System.Text.Json.JsonElement>> read )
	{
		try
		{
			var catalog = OmpModelCatalog.Read( await read( Lifetime ).ConfigureAwait( false ) );
			Post( () => _catalog.Value = catalog );
		}
		catch ( Exception error ) when ( error is not OperationCanceledException and not OutOfMemoryException )
		{
			// An older Omp, or a session that could not start, leaves the picker without scores, roles and frontier.
		}
	}

	/// <summary>Shows a listed catalog.</summary>
	private void UpdateModels( IReadOnlyList<OmpModelInfo> models )
	{
		_models.Value = models;
		_isLoaded.Value = true;
	}

	/// <summary>Highlights a model's row, if the list shows it, and scrolls to it.</summary>
	private void UpdateHighlight( IReadOnlyList<PickerRow> rows, OmpModelInfo model )
	{
		var index = rows.ToList().FindIndex( row => row.Model.Selector == model.Selector );
		if ( index < 0 )
			return;

		_highlight.Value = index;
		Post( () => _list.ScrollToItem( rows[index].Key, ScrollAlignment.Nearest, true ) );
	}

	/// <summary>Remembers the chosen model as recent, then applies it with the main action.</summary>
	private void UpdateUse( OmpModelInfo model, OmpModelPickerInput input )
	{
		input.Service.RecordRecentModel( input.Profile, model.Selector );
		InvokeInputCallback( input.Use, model );
	}

	/// <summary>Closes the picker.</summary>
	private void UpdateClose() => InvokeInputCallback( Input.Close );

	/// <summary>Builds a muted line in place of the list.</summary>
	private static Text BuildNote( string text ) => new()
	{
		Content = text,
		Color = Theme.Current.Muted,
		Padding = new Edges( Theme.Current.Spacing * 2, Theme.Current.Spacing ),
	};

	/// <summary>Builds a right-aligned metadata column of fixed width.</summary>
	private static Text BuildColumn( string text, double width, Color color ) => new()
	{
		Content = text,
		Width = width,
		FlexShrink = 0,
		TextAlign = TextAlign.Right,
		FontSize = ViewStyle.SmallSize,
		Color = color,
		TextWrap = TextWrap.NoWrap,
	};

	/// <summary>Builds a small tag such as a role: a dot before its label when it was set on purpose, a tint when it warns.</summary>
	private static Container BuildChip( string text, Color color, bool isExplicit, bool isWarning = false )
	{
		var theme = Theme.Current;
		var children = new List<Blob>();
		if ( isExplicit )
			children.Add( new Container { Width = 5, Height = 5, BorderRadius = 2.5, BackgroundColor = isWarning ? color : theme.Accent, FlexShrink = 0 } );
		children.Add( new Text { Content = text, FontSize = ViewStyle.SmallSize - 1, Color = isWarning ? color : theme.Muted, TextWrap = TextWrap.NoWrap } );
		return new Container
		{
			FlexDirection = FlexDirection.Row,
			AlignItems = AlignItems.Center,
			Gap = 4,
			FlexShrink = 0,
			Padding = new Edges( 1, 6 ),
			BorderRadius = 4,
			BackgroundColor = isWarning ? color.WithOpacity( 0.15 ) : theme.Hover,
			Children = children,
		};
	}

	/// <summary>Builds a provider's badge: its initials on a color of its own.</summary>
	internal static Container BuildBadge( string provider, int size ) => new()
	{
		Width = size,
		Height = size,
		FlexShrink = 0,
		BorderRadius = size / 4.5,
		AlignItems = AlignItems.Center,
		JustifyContent = JustifyContent.Center,
		BackgroundColor = ComputeProviderColor( provider ),
		Accessibility = new Accessibility { Hidden = true },
		Children = [new Text { Content = ComputeInitials( provider ), FontSize = size * 0.5, FontWeight = 700, Color = Theme.Current.Panel, TextWrap = TextWrap.NoWrap }],
	};

	/// <summary>Computes a provider's initials, as Omp's picker does: the first letters of its first two words, or its first two letters.</summary>
	internal static string ComputeInitials( string provider )
	{
		var words = provider.Split( ['-', '_', ' ', '.'], StringSplitOptions.RemoveEmptyEntries );
		if ( words.Length >= 2 )
			return $"{char.ToUpperInvariant( words[0][0] )}{char.ToUpperInvariant( words[1][0] )}";
		var word = words.Length > 0 ? words[0] : "?";
		return word.Length > 1 ? $"{char.ToUpperInvariant( word[0] )}{char.ToLowerInvariant( word[1] )}" : word.ToUpperInvariant();
	}

	/// <summary>Picks a provider's color from the theme's terminal palette by a hash of its name, the same on every run.</summary>
	private static Color ComputeProviderColor( string provider )
	{
		var theme = Theme.Current;
		Color[] palette = [theme.AnsiRed, theme.AnsiGreen, theme.AnsiYellow, theme.AnsiBlue, theme.AnsiMagenta, theme.AnsiCyan, theme.AnsiBrightRed, theme.AnsiBrightGreen,
			theme.AnsiBrightBlue, theme.AnsiBrightMagenta];
		var hash = 2166136261u;
		foreach ( var character in provider )
			hash = (hash ^ character) * 16777619u;
		return palette[hash % (uint)palette.Length];
	}

	/// <summary>Builds a compact footer action.</summary>
	private static Button BuildAction( string label, Action action )
	{
		var theme = Theme.Current;
		return new Button
		{
			AccessibilityName = label,
			Focusable = true,
			Cursor = Cursor.Pointer,
			Height = 24,
			Padding = new Edges( 0, theme.Spacing ),
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BorderRadius = 12,
			TransitionDuration = TimeSpan.FromMilliseconds( FastMs ),
			TransitionEasing = Easing.EaseOut,
			TransitionProperties = [TransitionProperty.BackgroundColor, TransitionProperty.Transform],
			HoverStyle = new Style { BackgroundColor = theme.Hover },
			ActiveStyle = new Style { Transform = new Transform { Scale = 0.95 } },
			OnClick = action,
			Children = [new Text { Content = label, FontSize = ViewStyle.SmallSize, Color = theme.Muted, TextWrap = TextWrap.NoWrap }],
		};
	}

	/// <summary>Formats a token count as "1M", "272k", or nothing when unknown.</summary>
	internal static string FormatTokens( long tokens ) => tokens switch
	{
		<= 0 => "",
		>= 1_000_000 => $"{tokens / 1_000_000.0:0.#}M",
		>= 1_000 => $"{tokens / 1_000.0:0}k",
		_ => tokens.ToString(),
	};

	/// <summary>Formats the price of a million input and output tokens, "free", or nothing when unknown.</summary>
	internal static string FormatPrice( OmpModelInfo model ) => (model.InputCost, model.OutputCost) switch
	{
		(null, null) => "",
		(0 or null, 0 or null) => "free",
		var (input, output) => $"${input ?? 0:0.##} · ${output ?? 0:0.##}",
	};

	/// <summary>Places one model in a section of the list.</summary>
	/// <param name="Section">The section heading, such as "Recent", "Models" or "Roles".</param>
	/// <param name="Model">The model shown.</param>
	/// <param name="Role">The role the row stands for in roles mode, or null.</param>
	private readonly record struct PickerRow( string Section, OmpModelInfo Model, OmpModelRole? Role )
	{
		/// <summary>Gets the row's stable key in the list: its section, model selector and role.</summary>
		public string Key => Section + ":" + Model.Selector + (Role is { } role ? "@" + role.Role : "");
	}

	/// <summary>Places a section heading or a model in the virtual list.</summary>
	/// <param name="Key">The stable key: "section:" and the section name, or the model row's <see cref="PickerRow.Key"/>.</param>
	/// <param name="Section">The section heading.</param>
	/// <param name="Count">How many models the section holds, for a heading.</param>
	/// <param name="Index">The model's position among the visible models, or -1 for a heading.</param>
	/// <param name="Model">The model shown, or null for a heading.</param>
	/// <param name="Role">The role the row stands for in roles mode, or null.</param>
	/// <param name="Stats">What the live session knows of the model, or null.</param>
	/// <param name="IsHighlighted">Whether the model is highlighted.</param>
	/// <param name="IsCurrent">Whether the model is the one in use.</param>
	/// <param name="IsDefault">Whether the model is the profile's default.</param>
	private sealed record PickerListRow( string Key, string Section, int Count, int Index, OmpModelInfo? Model, OmpModelRole? Role, OmpModelStats? Stats,
		bool IsHighlighted, bool IsCurrent, bool IsDefault ) : IMeasuredRow;
}
