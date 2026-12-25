import ActivityKit
import Foundation

// The C functions Loom for iPhone calls (Mobile/Lokn.iOS/IosLiveActivity.cs), since ActivityKit is Swift only. Each takes the activity's state as
// UTF-8 JSON (LoomActivityAttributes.ContentState) and returns at once; the work runs on the main actor in the order of the calls.

/// Runs ActivityKit's asynchronous calls one after the other, in the order the app made them.
@MainActor
private enum LiveActivity
{
	/// The last call, which the next one waits for.
	static var last: Task<Void, Never>?

	static func enqueue( _ work: @escaping @MainActor () async -> Void )
	{
		let previous = last
		last = Task
		{
			await previous?.value
			await work()
		}
	}

	/// Shows the state: updates the activity that shows, keeping the start of the same chat a previous run of the app showed, and ends any other;
	/// starts one when none shows and the user allows Live Activities.
	static func show( _ state: LoomActivityAttributes.ContentState ) async
	{
		var state = state
		let activities = Activity<LoomActivityAttributes>.activities
		let shown = activities.first { $0.activityState == .active || $0.activityState == .stale }
		for activity in activities where activity.id != shown?.id
		{
			await activity.end( nil, dismissalPolicy: .immediate )
		}
		let content = { ( state: LoomActivityAttributes.ContentState ) in
			ActivityContent( state: state, staleDate: nil, relevanceScore: state.state == "needsYou" ? 100 : 50 )
		}
		if let shown
		{
			let previous = shown.content.state
			if previous.link == state.link && previous.state != "done" && previous.started < state.started
			{
				state.started = previous.started
			}
			await shown.update( content( state ) )
			return
		}
		guard ActivityAuthorizationInfo().areActivitiesEnabled else
		{
			return
		}
		do
		{
			_ = try Activity.request( attributes: LoomActivityAttributes(), content: content( state ), pushType: nil )
		}
		catch
		{
			print( "LIVE ACTIVITY \(error)" )
		}
	}

	/// Ends every activity: with the final state, which stays a few minutes, or at once.
	static func end( _ state: LoomActivityAttributes.ContentState? ) async
	{
		for activity in Activity<LoomActivityAttributes>.activities
		{
			if let state
			{
				await activity.end( ActivityContent( state: state, staleDate: nil ), dismissalPolicy: .after( Date.now.addingTimeInterval( 4 * 60 ) ) )
			}
			else
			{
				await activity.end( nil, dismissalPolicy: .immediate )
			}
		}
	}
}

/// Reads the state the app sends.
private func readState( _ json: UnsafePointer<CChar>? ) -> LoomActivityAttributes.ContentState?
{
	guard let json else
	{
		return nil
	}
	let decoder = JSONDecoder()
	decoder.dateDecodingStrategy = .secondsSince1970
	return try? decoder.decode( LoomActivityAttributes.ContentState.self, from: Data( String( cString: json ).utf8 ) )
}

/// Starts or updates the activity with a state.
@_cdecl( "loom_live_activity_show" )
public func loomLiveActivityShow( _ json: UnsafePointer<CChar>? )
{
	guard let state = readState( json ) else
	{
		return
	}
	DispatchQueue.main.async { MainActor.assumeIsolated { LiveActivity.enqueue { await LiveActivity.show( state ) } } }
}

/// Ends the activity with a final state, or at once with null.
@_cdecl( "loom_live_activity_end" )
public func loomLiveActivityEnd( _ json: UnsafePointer<CChar>? )
{
	let state = readState( json )
	DispatchQueue.main.async { MainActor.assumeIsolated { LiveActivity.enqueue { await LiveActivity.end( state ) } } }
}
