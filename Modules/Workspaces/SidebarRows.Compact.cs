using Goo;
using Lokn.Core;

namespace Lokn.Modules.Workspaces;

/// <summary>Fits the sidebar to a phone (<see cref="LoknApplication.IsCompact"/>), after docs/proposals/mobile.md's Phone design rules: rows a finger can hit,
/// lit only while pressed, every title past one icon column, groups as inset rounded cards with hairlines inset to the text, section headers in small
/// muted capitals, and the header's bar buttons, compose button and search field.</summary>
public sealed partial class SidebarRows
{
	/// <summary>Defines the width of the column before a row's title on a phone, such as a chat's emoji or a project's icon, so every title starts at one place.</summary>
	public const int CompactIconColumn = 20;

	/// <summary>Defines the drawn size of a header button's glyph on a phone, as iOS draws a navigation bar's symbols.</summary>
	private const int CompactGlyphSize = 17;

	/// <summary>Defines the folder glyph from Segoe Fluent Icons, which stands in for a group without its own icon on a phone, so every row of a list has one.</summary>
	private const string FolderGlyph = "\uE8B7";

	/// <summary>Defines the thickness of the hairlines between a card's rows on a phone: one point.</summary>
	private const double HairlineWidth = 1 / CompactMetrics.Zoom;

	/// <summary>Defines how strongly the hairlines between a card's rows show on a phone, as iOS's separators show on a grouped card.</summary>
	private const double HairlineAlpha = 0.1;

	/// <summary>Defines how strongly a card's background lifts it off the sidebar on a phone.</summary>
	private const double CardAlpha = 0.05;

	/// <summary>Defines how strongly the search field's background lifts it off the sidebar on a phone.</summary>
	private const double FieldAlpha = 0.08;

	/// <summary>Defines the opacity of a bar button while pressed, as iOS dims a tapped navigation bar button.</summary>
	private const double PressedOpacity = 0.4;

	/// <summary>Defines the view box of the compose glyph.</summary>
	private const double ComposeBox = 16;

	/// <summary>Defines the compose glyph's stroke width at its view box's size.</summary>
	private const double ComposeStroke = 1.3;

	/// <summary>Holds the compose glyph, a pencil over an open square, as iOS's compose button draws it.</summary>
	private static readonly VectorPath ComposePath = VectorPath.Parse(
		"M7.5 2.5 L4 2.5 Q2.5 2.5 2.5 4 L2.5 12 Q2.5 13.5 4 13.5 L12 13.5 Q13.5 13.5 13.5 12 L13.5 8.5 "
		+ "M6.5 9.5 L7 7.3 L12.6 1.7 Q13.4 0.9 14.2 1.7 Q15 2.5 14.2 3.3 L8.6 8.9 Z",
		new ElementRect { Width = ComposeBox, Height = ComposeBox } );

	/// <summary>Gets where a row's title starts in its card on a phone, past the side margin, the icon column and the gap after it; the hairlines between
	/// rows start there.</summary>
	public static double CompactTextInset => CompactMetrics.Margin + CompactIconColumn + Theme.Current.Spacing;

	/// <summary>Makes an action a touch target: nothing hovers and a tapped one keeps no focus color, so only a pressed one is lit, and its content keeps the
	/// side margin from its card's edge.</summary>
	private static void ApplyTouch( Button button )
	{
		button.HoverStyle = null;
		button.FocusStyle = null;
		button.ActiveStyle = new Style { BackgroundColor = Theme.Current.Hover };
		button.MinHeight = CompactMetrics.TouchTarget;
		button.Padding = new Edges( 0, CompactMetrics.Margin );
	}

	/// <summary>Makes a button a bar button: a square touch target whose glyph dims while pressed, with no background.</summary>
	private static void ApplyBarButton( Button button )
	{
		button.Width = CompactMetrics.TouchTarget;
		button.Height = CompactMetrics.TouchTarget;
		button.Padding = 0;
		button.HoverStyle = null;
		button.FocusStyle = null;
		button.ActiveStyle = new Style { Opacity = PressedOpacity };
	}

	/// <summary>Builds the column before a row's title on a phone, holding its icon or nothing, so titles line up with or without one.</summary>
	/// <param name="icon">The icon, or null for an empty column.</param>
	public static Container BuildIconColumn( Blob? icon ) => new()
	{
		Key = "icon",
		Width = CompactIconColumn,
		FlexShrink = 0,
		AlignItems = AlignItems.Center,
		JustifyContent = JustifyContent.Center,
		Children = icon is null ? [] : [icon],
	};

	/// <summary>Builds a section header on a phone: small muted capitals over a card, aligned with the titles' side margin.</summary>
	private static Text BuildCompactSectionHeading( string title ) => new()
	{
		Content = title,
		TextTransform = TextTransform.Uppercase,
		FontSize = CompactMetrics.SectionHeaderSize,
		Color = Theme.Current.Muted,
		Padding = new Edges( Theme.Current.Spacing, CompactMetrics.Margin, Theme.Current.Spacing * 0.75, CompactMetrics.Margin ),
	};

	/// <summary>Builds the sidebar's empty or waiting line on a phone, wrapped and centered with room around it.</summary>
	private static Text BuildCompactEmpty( string message ) => new()
	{
		Content = message,
		Color = Theme.Current.Muted,
		TextAlign = TextAlign.Center,
		TextWrap = TextWrap.Wrap,
		Padding = new Edges( Theme.Current.Spacing * 6, CompactMetrics.Margin ),
	};

	/// <summary>Builds a group's name on a phone: the body size in semibold and the text color, so the heading leads the rows under it.</summary>
	private static Text BuildCompactGroupName( string name ) => new()
	{
		Content = name,
		FontFamily = ViewStyle.FontFamily,
		FontSize = Theme.Current.FontSize,
		FontWeight = CompactMetrics.TitleWeight,
		Color = Theme.Current.Text,
		MinWidth = 0,
		FlexShrink = 1,
		TextWrap = TextWrap.NoWrap,
		TextTrimming = TextTrimming.Ellipsis,
	};

	/// <summary>Builds a group's heading on a phone: its icon in the icon column, its name, its marks, and the chevron at the trailing edge; tapping it folds
	/// or unfolds the group.</summary>
	private Button BuildCompactGroupHeading( Guid id, string name, Blob? icon, bool isCollapsed, string accessibilityName, IEnumerable<Blob>? trailing )
	{
		var heading = BuildAction( name, () => ToggleCollapsed( id ), accessibilityName );
		heading.FlexDirection = FlexDirection.Row;
		heading.JustifyContent = JustifyContent.FlexStart;
		heading.AlignItems = AlignItems.Center;
		heading.Gap = Theme.Current.Spacing;
		heading.FlexGrow = 1;
		heading.MinWidth = 0;
		heading.Children =
		[
			BuildIconColumn( icon ?? BuildIcon( FolderGlyph ) ),
			BuildCompactGroupName( name ),
			new Container { Key = "space", FlexGrow = 1 },
			.. trailing ?? [],
			Theme.Current.BuildChevron( !isCollapsed ),
		];
		return heading;
	}

	/// <summary>Builds a group's heading whose name opens the group on a phone: its icon, name, count and marks, which open it, then a chevron button at the
	/// trailing edge, always shown, that folds or unfolds it.</summary>
	/// <returns>The heading and its name button.</returns>
	private (Row Heading, Button Name) BuildCompactLinkedGroupHeading( Guid id, string name, Blob? icon, bool isCollapsed, string accessibilityName, Action open,
		string? badge, IEnumerable<Blob>? trailing )
	{
		var theme = Theme.Current;
		var label = BuildAction( name, open, accessibilityName );
		label.FlexDirection = FlexDirection.Row;
		label.JustifyContent = JustifyContent.FlexStart;
		label.AlignItems = AlignItems.Center;
		label.Gap = theme.Spacing;
		label.FlexGrow = 1;
		label.MinWidth = 0;
		label.Children =
		[
			BuildIconColumn( icon ?? BuildIcon( FolderGlyph ) ),
			BuildCompactGroupName( name ),
			.. badge is null ? Array.Empty<Blob>() : [new Text { Key = "badge", Content = badge, Color = theme.Muted, FontSize = ViewStyle.SmallSize, FlexShrink = 0 }],
			new Container { Key = "space", FlexGrow = 1 },
			.. trailing ?? [],
		];
		var chevron = new Button
		{
			Key = "chevron",
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			FlexShrink = 0,
			Cursor = Cursor.Pointer,
			Focusable = true,
			AccessibilityName = isCollapsed ? $"Expand {name}" : $"Collapse {name}",
			OnClick = () => context.Run( () => ToggleCollapsed( id ) ),
			Children = [theme.BuildChevron( !isCollapsed )],
		};
		ApplyBarButton( chevron );
		var heading = new Row
		{
			AlignItems = AlignItems.Center,
			FlexGrow = 1,
			MinWidth = 0,
			Children = [label, chevron],
		};
		return (heading, label);
	}

	/// <summary>Builds one list row on a phone with the space above it; a row in a card draws its part of an inset rounded card, clipped to its corners, and
	/// every row after the card's first starts with a hairline inset to the titles.</summary>
	private static Blob BuildCompactListRow( SidebarRow row )
	{
		if ( row.Card == SidebarCard.None )
			return new Container { Padding = new Edges( row.Gap, 0, 0, 0 ), Children = [row.Build()] };

		var theme = Theme.Current;
		var isTop = row.Card is SidebarCard.Top or SidebarCard.Single;
		var isBottom = row.Card is SidebarCard.Bottom or SidebarCard.Single;
		var radius = CompactMetrics.GroupRadius;
		Blob[] children = isTop ? [row.Build()]
			: [new Container { Key = "hairline", Height = HairlineWidth, Margin = new Edges( 0, 0, 0, CompactTextInset ), BackgroundColor = theme.Text.WithAlpha( HairlineAlpha ) }, row.Build()];
		return new Container
		{
			Padding = new Edges( isTop ? row.Gap : 0, 0, 0, 0 ),
			Children =
			[
				new Container
				{
					BackgroundColor = theme.Text.WithAlpha( CardAlpha ),
					BorderTopLeftRadius = isTop ? radius : 0,
					BorderTopRightRadius = isTop ? radius : 0,
					BorderBottomLeftRadius = isBottom ? radius : 0,
					BorderBottomRightRadius = isBottom ? radius : 0,
					// A pressed row's light stops at the card's rounded corners.
					Overflow = Overflow.Hidden,
					Children = children,
				},
			],
		};
	}

	/// <summary>Builds the compose button of a phone's header, iOS's pencil over a square, in the accent color, such as New chat.</summary>
	/// <param name="accessibilityName">What the button does, such as "New chat".</param>
	/// <param name="action">Runs on a tap.</param>
	public Button BuildComposeButton( string accessibilityName, Action action )
	{
		var button = BuildAction( accessibilityName, action );
		button.Key = $"header:{accessibilityName}";
		button.FlexShrink = 0;
		button.AlignItems = AlignItems.Center;
		button.JustifyContent = JustifyContent.Center;
		ApplyBarButton( button );
		button.Children =
		[
			new Shape
			{
				Path = ComposePath,
				Fit = ShapeFit.Contain,
				Width = CompactGlyphSize,
				Height = CompactGlyphSize,
				Stroke = new VectorStroke( ComposeStroke, Theme.Current.Accent ) { Cap = StrokeCap.Round, Join = StrokeJoin.Round },
			},
		];
		return button;
	}

	/// <summary>Builds the search field of a phone's header: a full-width rounded, muted field reading Search, which opens the Search palette.</summary>
	public Button BuildSearchField()
	{
		var theme = Theme.Current;
		var button = BuildAction( "Search", context.App.Search.Open );
		button.Key = "search-field";
		button.FlexDirection = FlexDirection.Row;
		button.JustifyContent = JustifyContent.FlexStart;
		button.AlignItems = AlignItems.Center;
		button.Gap = theme.Spacing * 0.75;
		button.Height = CompactMetrics.TouchTarget;
		button.Padding = new Edges( 0, theme.Spacing );
		button.BorderRadius = CompactMetrics.GroupRadius;
		button.BackgroundColor = theme.Text.WithAlpha( FieldAlpha );
		button.ActiveStyle = new Style { BackgroundColor = theme.Text.WithAlpha( FieldAlpha * 2 ) };
		var glyph = BuildIcon( SearchGlyph );
		glyph.FontSize = theme.FontSize;
		button.Children =
		[
			glyph,
			new Text { Content = "Search", Color = theme.Muted, MinWidth = 0, TextMaxLines = 1 },
		];
		return button;
	}
}
