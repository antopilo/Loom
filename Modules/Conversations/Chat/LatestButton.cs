using Goo;
using Lokn.Core;

namespace Lokn.Modules.Chat;

/// <summary>Describes the button that returns to the newest message.</summary>
/// <param name="Follow">The transcript's follow state, which decides whether the button shows.</param>
/// <param name="Bottom">The distance from the transcript area's bottom, clearing the floating prompt.</param>
internal sealed record LatestInput( TranscriptFollow Follow, int Bottom );

/// <summary>Shows the round button that returns to the newest message while the reader is scrolled up.</summary>
/// <remarks>Its own cell reads whether the transcript follows its end, so leaving and reaching the end rebuild only this button, not the whole
/// chat: on a phone the chat's build took several milliseconds and dropped a frame each time a scroll left the end.</remarks>
internal sealed class LatestButton : GuardedCell<LatestInput>
{
	/// <summary>Builds the button while the reader is scrolled up, and nothing while the transcript follows its end.</summary>
	protected override Blob BuildView( LatestInput input )
	{
		if ( input.Follow.IsFollowing )
			return new Container { Display = Display.None };

		var latest = ChatContent.BuildLatest( input.Follow.ScrollToEnd );
		latest.Bottom = input.Bottom;
		return latest;
	}
}
