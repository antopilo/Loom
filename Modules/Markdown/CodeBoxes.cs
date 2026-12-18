using System.Runtime.CompilerServices;
using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Markdown;

/// <summary>Describes one range of a text that gets drawn under or beside it: inline code in a box, or a mention led by its icon.</summary>
/// <param name="Range">The range, in UTF-16 offsets of the shown text.</param>
/// <param name="Boxed">Whether the range gets a box behind it.</param>
/// <param name="Glyph">The icon drawn in the room before the range, <see cref="MarkdownView.MentionGap"/>, or null.</param>
/// <param name="IsLink">Whether the range is a link, which shows a hover effect under the pointer: a background for a mention, a thicker underline for others.</param>
internal sealed record CodeMark( TextRange Range, bool Boxed, string? Glyph, bool IsLink = false );

/// <summary>Supplies a text, the handle its layout is read through, and what to draw under or beside it.</summary>
/// <param name="Text">The text.</param>
/// <param name="Handle">The text's handle.</param>
/// <param name="Marks">The boxed code and the mentions, in text order.</param>
internal sealed record CodeBoxesInput( Text Text, ElementHandle Handle, CodeMark[] Marks );

/// <summary>Holds what <see cref="CodeBoxes.Remember"/> recorded for one text.</summary>
/// <param name="Handle">The text's handle.</param>
/// <param name="Marks">The boxed code and the mentions.</param>
internal sealed record CodeBoxesFound( ElementHandle Handle, CodeMark[] Marks );

/// <summary>Places one mention's icon in the text's coordinates.</summary>
/// <param name="X">The icon's left edge.</param>
/// <param name="Y">The top of the mention's line.</param>
/// <param name="Height">The height of the mention's line.</param>
/// <param name="Glyph">The icon.</param>
internal readonly record struct MentionIcon( double X, double Y, double Height, string Glyph );

/// <summary>Draws a rounded box behind each piece of inline code in a text, and the icon before each mention of a file or a web page, as Tern does,
/// once layout has placed its lines.</summary>
/// <remarks>
/// Both are drawn here from the measured rectangles of each range: padded rounded boxes under the text for inline code, and icons in the room letter
/// spacing leaves before a mention. Copied text stays as written. Code that wraps gets one box per line. Both follow the text's layout, so they show
/// from the frame after it is laid out.
/// </remarks>
internal sealed class CodeBoxes : GuardedCell<CodeBoxesInput>
{
	/// <summary>Defines how far a box reaches past its code on the left and right, in logical pixels: about the room set beside the code.</summary>
	private const double InsetX = 4;

	/// <summary>Defines a box's height in logical pixels: the glyphs with a little room, not the whole line, which is taller.</summary>
	private const double BoxHeight = 19;

	/// <summary>Defines how far below the line's middle a box's middle sits, in logical pixels: glyphs sit low in their line, over its descent.</summary>
	private const double BoxDrop = 1.5;

	/// <summary>Defines a mention icon's size in logical pixels.</summary>
	private const int IconSize = 13;

	/// <summary>Remembers the marks of each text <see cref="MarkdownView"/> built, until the text is placed.</summary>
	private static readonly ConditionalWeakTable<Text, CodeBoxesFound> _found = [];

	/// <summary>Stores the boxes of the latest layout, in the text's coordinates; a change rebuilds the view.</summary>
	private readonly State<ElementRect[]> _boxes = new( [] );

	/// <summary>Stores the mention icons of the latest layout, in the text's coordinates; a change rebuilds the view.</summary>
	private readonly State<MentionIcon[]> _icons = new( [] );

	/// <summary>Stores the rectangles of each link of the latest layout by its mark's index, in the text's coordinates; a change rebuilds the view.</summary>
	private readonly State<(int Mark, ElementRect Rect)[]> _links = new( [] );

	/// <summary>Stores the index of the link mark under the pointer, or -1.</summary>
	private readonly State<int> _hovered = new( -1 );

	/// <summary>Stores the text handle followed while mounted.</summary>
	private ElementHandle? _followed;

	/// <summary>Records the marks of a text and the handle the text was given, for <see cref="Wrap"/>.</summary>
	internal static void Remember( Text text, ElementHandle handle, CodeMark[] marks ) => _found.AddOrUpdate( text, new( handle, marks ) );

	/// <summary>Returns the text itself when it has nothing to draw beside it, or a container whose cell draws its boxes and icons.</summary>
	/// <remarks>
	/// The container takes the text's place in its parent's layout and the text fills it, so the layout the caller wants goes to whichever is
	/// outermost. A container, not the cell, because a mounted cell drops the margin <see cref="MarkdownView"/> spaces blocks with.
	/// </remarks>
	/// <param name="text">The text <see cref="MarkdownView"/> built.</param>
	/// <param name="key">The key of the container, unique among its siblings.</param>
	/// <param name="grow">Whether the outer element grows along its parent's main axis.</param>
	/// <param name="layout">Sets the outer element's other place in its parent, such as a table column's width.</param>
	internal static Element Wrap( Text text, string key, bool grow = false, Action<Element>? layout = null )
	{
		if ( !_found.TryGetValue( text, out var found ) )
		{
			layout?.Invoke( text );
			return text;
		}

		text.FlexGrow = 0;
		var outer = new Container
		{
			Key = key,
			FlexGrow = grow ? 1 : 0,
			MinWidth = 0,
			Children = [Cell.Mount<CodeBoxesInput, CodeBoxes>( new( text, found.Handle, found.Marks ), "code-boxes" )],
		};
		layout?.Invoke( outer );
		return outer;
	}

	/// <summary>Follows the new text's layout.</summary>
	protected override void InputChanged( CodeBoxesInput input )
	{
		_measuredSize = null;
		Follow( input.Handle );
		UpdateBoxes();
	}

	/// <summary>Stores the text's size the boxes were last measured at, or null to measure again.</summary>
	private (double Width, double Height)? _measuredSize;

	/// <summary>Starts following the text's layout.</summary>
	protected override void Mounted() => Follow( Input.Handle );

	/// <summary>Stops following the text's layout.</summary>
	protected override void Unmounting() => Follow( null );

	/// <summary>Builds the boxes and the hovered link's background, the text over them, then the icons and the hovered link's underline.</summary>
	protected override Blob BuildView( CodeBoxesInput input )
	{
		var theme = Theme.Current;
		var children = new List<Blob>( _boxes.Value.Length + _icons.Value.Length + 3 );
		foreach ( var (index, box) in _boxes.Value.Index() )
		{
			children.Add( new Container
			{
				Key = "box:" + index,
				Position = PositionType.Absolute,
				Left = box.X - InsetX,
				Top = box.Y + (box.Height - BoxHeight) / 2 + BoxDrop,
				Width = box.Width + 2 * InsetX,
				Height = BoxHeight,
				// A soft fill without an outline, as Tern draws it.
				BorderRadius = theme.Radius + 1,
				BackgroundColor = theme.Raised,
				HitTestSelf = false,
			} );
		}
		var hovered = _hovered.Value is var mark and >= 0 && mark < input.Marks.Length ? input.Marks[mark] : null;
		var hoveredRects = hovered is null ? [] : _links.Value.Where( link => link.Mark == _hovered.Value ).Select( link => link.Rect ).ToArray();
		// A mention, such as a file, sits in a soft pill like a read's file chip, brighter under the pointer.
		foreach ( var (index, (markIndex, rect)) in _links.Value.Index() )
		{
			if ( markIndex >= input.Marks.Length || input.Marks[markIndex].Glyph is null )
				continue;
			children.Add( new Container
			{
				Key = "pill:" + index,
				Position = PositionType.Absolute,
				Left = rect.X - InsetX,
				Top = rect.Y + (rect.Height - BoxHeight) / 2 + BoxDrop,
				Width = rect.Width + 2 * InsetX,
				Height = BoxHeight,
				BorderRadius = BoxHeight / 2,
				BackgroundColor = markIndex == _hovered.Value ? theme.Hover : theme.Text.WithOpacity( 0.045 ),
				HitTestSelf = false,
			} );
		}
		children.Add( input.Text );
		foreach ( var (index, icon) in _icons.Value.Index() )
		{
			// The icon centers in a box the pill's height and place, so it sits in the pill's middle whatever the line height.
			children.Add( new Container
			{
				Key = "icon:" + index,
				Position = PositionType.Absolute,
				Left = icon.X,
				Top = icon.Y + (icon.Height - BoxHeight) / 2 + BoxDrop,
				Width = IconSize,
				Height = BoxHeight,
				AlignItems = AlignItems.Center,
				JustifyContent = JustifyContent.Center,
				HitTestSelf = false,
				Children =
				[
					new Text
					{
						Content = icon.Glyph,
						FontFamily = ViewStyle.IconFontFamily,
						FontSize = IconSize - 1,
						LineHeight = 1,
						Color = theme.Muted,
					},
				],
			} );
		}
		// Another link already underlined gets a thicker underline under the pointer.
		if ( hovered is { Glyph: null } )
		{
			foreach ( var (index, rect) in hoveredRects.Index() )
				children.Add( new Container
				{
					Key = "underline:" + index,
					Position = PositionType.Absolute,
					Left = rect.X,
					Top = rect.Y + rect.Height - 3,
					Width = rect.Width,
					Height = 2,
					BackgroundColor = theme.AnsiGreen,
					HitTestSelf = false,
				} );
		}
		return new Container
		{
			MinWidth = 0,
			OnPointerMove = e => UpdateHovered( e.WindowPosition ),
			OnPointerLeave = _ => _hovered.Value = -1,
			Children = children,
		};
	}

	/// <summary>Finds the link mark under the pointer, by the text offset under it.</summary>
	private void UpdateHovered( Point position )
	{
		var hovered = -1;
		if ( _links.Value.Length > 0 && (FindLinkAt( Input.Handle, position ) is { } drawn ? (int?)drawn
			: Input.Handle.GetTextPositionAt( position, TextCoordinateSpace.Window ) is { } found ? found.Offset : null) is { } offset )
		{
			for ( var index = 0; index < Input.Marks.Length; index++ )
			{
				var range = Input.Marks[index].Range;
				if ( Input.Marks[index].IsLink && offset >= range.Start && offset < range.Start + range.Length )
				{
					hovered = index;
					break;
				}
			}
		}
		if ( hovered != _hovered.Value )
			_hovered.Value = hovered;
	}

	/// <summary>Moves the layout subscription to another text handle.</summary>
	private void Follow( ElementHandle? handle )
	{
		if ( ReferenceEquals( handle, _followed ) )
			return;
		if ( _followed is not null )
			_followed.MetricsChanged -= UpdateMetrics;
		_followed = handle;
		if ( handle is not null )
		{
			handle.MetricsChanged += UpdateMetrics;
			UpdateBoxes();
		}
	}

	/// <summary>Reads the boxes again after the text wrapped differently: only a change of its size can move them, since they are in its own
	/// coordinates; a scroll moves the text, not its lines, and measuring every text on screen at each scroll step made scrolling stall.</summary>
	private void UpdateMetrics( ElementMetrics metrics )
	{
		var size = (metrics.BorderBox.Width, metrics.BorderBox.Height);
		if ( _measuredSize == size )
			return;
		_measuredSize = size;
		UpdateBoxes();
	}

	/// <summary>Stores the box rectangles and icon places of every mark, rebuilding only when they changed.</summary>
	private void UpdateBoxes()
	{
		if ( _followed is not { IsMounted: true } handle )
			return;

		var boxes = new List<ElementRect>();
		var icons = new List<MentionIcon>();
		var links = new List<(int Mark, ElementRect Rect)>();
		foreach ( var (markIndex, mark) in Input.Marks.Index() )
		{
			var rawRects = handle.GetTextRangeRects( mark.Range, TextCoordinateSpace.Element );
			if ( rawRects.Count == 0 )
				continue;

			// Join split styled runs that belong to the same mark on the same line.
			var merged = new List<ElementRect>( 2 );
			for ( var i = 0; i < rawRects.Count; i++ )
			{
				var part = rawRects[i];
				if ( part.Width <= 0 )
					continue;
				if ( merged.Count > 0 && Math.Abs( merged[^1].Y - part.Y ) < 1 )
				{
					var last = merged[^1];
					var left = Math.Min( last.X, part.X );
					merged[^1] = last with { X = left, Width = Math.Max( last.X + last.Width, part.X + part.Width ) - left };
				}
				else
					merged.Add( part );
			}
			for ( var index = 0; index < merged.Count; index++ )
			{
				var rect = merged[index];
				if ( index == 0 && mark.Glyph is { } glyph && IsOnLine( handle, mark.Range.Start - 1, rect.Y ) )
				{
					icons.Add( new( rect.X - MarkdownView.MentionGap + 3, rect.Y, rect.Height, glyph ) );
					if ( mark.IsLink )
						links.Add( (markIndex, rect with { X = rect.X - MarkdownView.MentionGap, Width = MarkdownView.MentionGap }) );
				}
				// The last character of a boxed code span carries CodePad trailing letter spacing; trim it so padding stays symmetric.
				var width = mark.Boxed && index == merged.Count - 1
					? Math.Max( 0, rect.Width - MarkdownView.CodePad )
					: rect.Width;
				if ( mark.Boxed )
					boxes.Add( rect with { Width = width } );
				if ( mark.IsLink )
					links.Add( (markIndex, rect with { Width = width }) );
			}
		}
		if ( !boxes.SequenceEqual( _boxes.Value ) )
			_boxes.Value = [.. boxes];
		if ( !icons.SequenceEqual( _icons.Value ) )
			_icons.Value = [.. icons];
		// A mention's icon room and its text on one line join into one rectangle.
		var joined = new List<(int Mark, ElementRect Rect)>();
		foreach ( var link in links )
		{
			if ( joined.Count > 0 && joined[^1] is var last && last.Mark == link.Mark && Math.Abs( last.Rect.Y - link.Rect.Y ) < 1 )
				joined[^1] = (last.Mark, last.Rect with { Width = link.Rect.X + link.Rect.Width - last.Rect.X });
			else
				joined.Add( link );
		}
		if ( !joined.SequenceEqual( _links.Value ) )
			_links.Value = [.. joined];
		_drawnLinks.AddOrUpdate( handle, [.. joined.Select( link => (Input.Marks[link.Mark].Range.Start, link.Rect) )] );
	}

	/// <summary>Holds where each text's links are drawn, by the text's handle: each link's first offset and a rectangle of it, in the text's coordinates.</summary>
	private static readonly ConditionalWeakTable<ElementHandle, (int Start, ElementRect Rect)[]> _drawnLinks = [];

	/// <summary>Finds the link drawn under a point of a text (including a mention's leading icon) and returns its first offset, or null.</summary>
	/// <param name="handle">The text's handle.</param>
	/// <param name="window">The point, in window coordinates.</param>
	internal static int? FindLinkAt( ElementHandle handle, Point window )
	{
		if ( !handle.IsMounted || !_drawnLinks.TryGetValue( handle, out var links ) )
			return null;
		var box = handle.BorderBox;
		var (x, y) = (window.X - box.X, window.Y - box.Y);
		foreach ( var (start, rect) in links )
		{
			if ( x >= rect.X - InsetX && x < rect.X + rect.Width + InsetX && y >= rect.Y && y < rect.Y + rect.Height )
				return start;
		}
		return null;
	}

	/// <summary>Reports whether the character at an offset sits on the line at a given top, in the text's coordinates.</summary>
	private static bool IsOnLine( ElementHandle handle, int offset, double top )
	{
		if ( offset < 0 )
			return false;
		var rects = handle.GetTextRangeRects( new TextRange( offset, 1 ), TextCoordinateSpace.Element );
		return rects.Count > 0 && Math.Abs( rects[0].Y - top ) < 1;
	}
}
