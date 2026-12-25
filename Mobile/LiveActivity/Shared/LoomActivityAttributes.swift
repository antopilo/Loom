import ActivityKit
import Foundation

/// What Loom for iPhone's Live Activity shows of the chats that run on a paired computer. The app starts, updates and ends it through
/// LoomLiveActivity.framework (Bridge/), and the widget extension (Activity/) draws it; both compile this file, since ActivityKit matches the two by
/// this type. Nothing is fixed for the activity's life: every value is in its state, which the app replaces as the chats change.
public struct LoomActivityAttributes: ActivityAttributes
{
	/// The state the app sends as JSON (Lokn.Core.RunningChats): dates in seconds since 1970.
	public struct ContentState: Codable, Hashable
	{
		/// The chat's title while one runs, else how many run, such as "3 chats running".
		public var title: String

		/// The chat to open while several run; nil for one.
		public var detail: String?

		/// "working", "needsYou" or "done".
		public var state: String

		/// When the first of the chats started, which the timer counts from.
		public var started: Date

		/// When the last one finished, once done.
		public var ended: Date?

		/// The name of the computer they run on.
		public var host: String

		/// The lokn:// link that opens the chat in the app.
		public var link: String
	}

	public init()
	{
	}
}
