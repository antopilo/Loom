using Lokn.Modules.Markdown;

namespace Lokn.Modules.Chat;

/// <summary>Defines chat text sizing alongside the shared theme; small text and the scrollbar are <see cref="Lokn.Core.ViewStyle"/>'s.</summary>
internal static class ChatStyle
{
	/// <summary>Gets assistant prose text size in logical pixels, the Markdown body's, which a phone draws at iOS's body size.</summary>
	internal static int BodySize => MarkdownView.BodySize;

	/// <summary>Gets assistant prose line height as a multiple of its font size, the Markdown body's.</summary>
	internal static double BodyLineHeight => MarkdownView.BodyLineHeight;

	/// <summary>Defines the widest reading column for the transcript and composer in logical pixels.</summary>
	internal const int ColumnWidth = 760;

	/// <summary>Defines the corner radius of message bubbles and the prompt box in logical pixels.</summary>
	internal const int BubbleRadius = 16;

	/// <summary>Defines the radius of the user bubble's bottom-right corner, its speech tail, in logical pixels.</summary>
	internal const int BubbleTailRadius = 4;
}
