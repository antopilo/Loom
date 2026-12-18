using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Markdown;

/// <summary>Draws an <c>svg</c> code block as the vector drawing it describes, in a card with its kind and a Copy button, as Tern does.</summary>
internal static class SvgView
{
	/// <summary>Defines how many parsed drawings stay cached, so a rebuilt message does not parse its drawings again.</summary>
	private const int CacheSize = 32;

	/// <summary>Holds a parsed SVG drawing and its logical display size.</summary>
	private sealed record Drawing( SvgSource Source, double Width, double Height );

	/// <summary>Holds parsed drawings by their source, newest last; null marks a source that could not be read.</summary>
	private static readonly List<(string Source, Drawing? Drawing)> _cache = [];

	/// <summary>Guards the cache, which views on several panels share.</summary>
	private static readonly Lock _gate = new();

	/// <summary>Reports whether a code block is SVG: marked <c>svg</c>, or unmarked or marked as XML or HTML with an <c>&lt;svg</c> root.</summary>
	/// <param name="language">The block's language marker.</param>
	/// <param name="code">The block's text.</param>
	internal static bool IsSvg( string language, string code ) =>
		language.Equals( "svg", StringComparison.OrdinalIgnoreCase )
		|| (language is "" or "xml" or "html" && code.TrimStart().StartsWith( "<svg", StringComparison.OrdinalIgnoreCase ));

	/// <summary>Builds the drawing in a card, or null when it cannot be read.</summary>
	/// <param name="source">The SVG text.</param>
	/// <param name="header">The card's header row: its kind and its buttons.</param>
	/// <param name="inset">The space around the drawing inside the card, in logical pixels.</param>
	internal static Container? Build( string source, Row header, double inset )
	{
		if ( Parse( source ) is not { } drawing )
			return null;

		var theme = Theme.Current;
		return CardStyle.Frame( new Container
		{
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = "Drawing",
			Children =
			[
				header,
				new Row
				{
					MinWidth = 0,
					Padding = inset,
					Overflow = Overflow.Scroll,
					ScrollbarX = ViewStyle.GetScrollbar( horizontal: true ),
					Children =
					[
						new Container { FlexGrow = 1, MinWidth = 0 },
						new Svg( drawing.Source, ContentFit.Fill )
						{
							Key = "drawing",
							Width = drawing.Width,
							Height = drawing.Height,
							FlexShrink = 0,
							Color = theme.Text,
							FontFamily = ViewStyle.FontFamily,
						},
						new Container { FlexGrow = 1, MinWidth = 0 },
					],
				},
			],
		} );
	}

	/// <summary>Parses SVG text once and keeps the result, or null when it cannot be read.</summary>
	private static Drawing? Parse( string source )
	{
		lock ( _gate )
		{
			var index = _cache.FindIndex( entry => entry.Source == source );
			if ( index >= 0 )
			{
				var found = _cache[index];
				_cache.RemoveAt( index );
				_cache.Add( found );
				return found.Drawing;
			}
		}

		Drawing? drawing;
		try
		{
			var parsed = SvgSource.Parse( source );
			var width = parsed.ViewBoxWidth > 0 ? parsed.ViewBoxWidth : 640;
			var height = parsed.ViewBoxHeight > 0 ? parsed.ViewBoxHeight : 320;
			drawing = new Drawing( parsed, width, height );
		}
		catch ( Exception error ) when ( error is SvgParseException or FormatException or ArgumentException )
		{
			drawing = null;
		}

		lock ( _gate )
		{
			_cache.Add( (source, drawing) );
			if ( _cache.Count > CacheSize )
				_cache.RemoveAt( 0 );
		}
		return drawing;
	}
}
