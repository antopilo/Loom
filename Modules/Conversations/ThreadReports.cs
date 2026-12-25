using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Lokn.Modules.Conversations;

/// <summary>Holds what one thread tells its coordinator.</summary>
/// <param name="Thread">The thread's chat.</param>
/// <param name="Title">The thread's title.</param>
/// <param name="State">What happened: <c>finished</c>, <c>failed</c> or <c>asks the user</c>.</param>
/// <param name="Text">The thread's last message, why it failed, or its question.</param>
internal sealed record ThreadReport( Guid Thread, string Title, string State, string Text );

/// <summary>Writes and reads the message that hands a coordinator its threads' reports.</summary>
internal static partial class ThreadReports
{
	/// <summary>Defines the most characters of a thread's last message its report carries; the coordinator reads the rest with a tool.</summary>
	internal const int TextLimit = 4000;

	/// <summary>Marks the start of the reports in a sent prompt.</summary>
	private const string Start = "<lokn-threads>";

	/// <summary>Writes the reports as one prompt, in the order they came.</summary>
	/// <remarks>What a thread wrote cannot close its own report, nor attach a file to the prompt as Omp's <c>@"path"</c> mentions do.</remarks>
	internal static string Compose( IReadOnlyList<ThreadReport> reports )
	{
		var text = new StringBuilder( Start ).Append( '\n' );
		foreach ( var report in reports )
		{
			var body = report.Text.Length <= TextLimit ? report.Text : report.Text[..TextLimit] + "\n… cut here; read the rest with conversations_read_thread.";
			body = body.Replace( "</lokn-thread", "&lt;/lokn-thread", StringComparison.OrdinalIgnoreCase ).Replace( "@\"", "@ \"", StringComparison.Ordinal );
			text.Append( $"<lokn-thread id=\"{report.Thread:N}\" title=\"{WebUtility.HtmlEncode( report.Title )}\" state=\"{report.State}\">\n{body.Trim()}\n</lokn-thread>\n" );
		}
		return text.Append( "</lokn-threads>" ).ToString();
	}

	/// <summary>Reads the reports a sent prompt holds, or none when it is not a report message.</summary>
	internal static IReadOnlyList<ThreadReport> Parse( string text ) => !text.StartsWith( Start, StringComparison.Ordinal ) ? []
		: [.. ReportPattern().Matches( text ).Select( match => new ThreadReport( Guid.ParseExact( match.Groups["id"].Value, "N" ),
			WebUtility.HtmlDecode( match.Groups["title"].Value ), match.Groups["state"].Value, match.Groups["text"].Value ) )];

	/// <summary>Matches one thread's report.</summary>
	[GeneratedRegex( "<lokn-thread id=\"(?<id>[0-9a-f]{32})\" title=\"(?<title>[^\"]*)\" state=\"(?<state>[^\"]*)\">\n(?<text>.*?)\n</lokn-thread>", RegexOptions.Singleline )]
	private static partial Regex ReportPattern();
}
