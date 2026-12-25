import ActivityKit
import SwiftUI
import WidgetKit

// Loom for iPhone's Live Activity: the chats that run on a paired computer, on the Lock Screen and in the Dynamic Island. It only draws the state the
// app sends (Shared/LoomActivityAttributes.swift); the timer counts by itself, so it stays right while the app is suspended and sends nothing.

@main
struct LoomActivityBundle: WidgetBundle
{
	var body: some Widget
	{
		LoomActivityWidget()
	}
}

/// Loom's colors, from the default theme (Core/Theme.cs) and its brand accent.
enum Palette
{
	static let canvas = Color( red: 0x26 / 255, green: 0x26 / 255, blue: 0x24 / 255 )
	static let text = Color( red: 0xe8 / 255, green: 0xe6 / 255, blue: 0xdf / 255 )
	static let muted = Color( red: 0xa0 / 255, green: 0x9f / 255, blue: 0x96 / 255 )
	static let accent = Color( red: 0xe0 / 255, green: 0x85 / 255, blue: 0x3c / 255 )
	static let attention = Color( red: 0x8f / 255, green: 0xb4 / 255, blue: 0xd9 / 255 )
	static let success = Color( red: 0x9b / 255, green: 0xcb / 255, blue: 0x9a / 255 )
}

extension LoomActivityAttributes.ContentState
{
	/// What the chats do, in words.
	var label: String
	{
		switch state
		{
		case "needsYou": return "Needs you"
		case "done": return "Done"
		default: return "Working"
		}
	}

	/// The color of the state: the accent while working, Loom's attention color while waiting for the user, its success color once done.
	var tint: Color
	{
		switch state
		{
		case "needsYou": return Palette.attention
		case "done": return Palette.success
		default: return Palette.accent
		}
	}

	/// The second line after the state: the chat to open while several run, and the computer.
	var subtitle: String
	{
		[detail, host].compactMap { $0 }.filter { !$0.isEmpty }.joined( separator: " · " )
	}

	var url: URL?
	{
		URL( string: link )
	}
}

/// Loom's mark (assets/brand/loom-mark.svg): a ring the wave cuts through, in its 64-unit view box, filled as one shape.
struct LoomMark: Shape
{
	func path( in rect: CGRect ) -> Path
	{
		let wave = CGMutablePath()
		wave.move( to: CGPoint( x: 8, y: 36 ) )
		wave.addCurve( to: CGPoint( x: 32, y: 32 ), control1: CGPoint( x: 16, y: 22 ), control2: CGPoint( x: 24, y: 46 ) )
		wave.addCurve( to: CGPoint( x: 56, y: 28 ), control1: CGPoint( x: 40, y: 18 ), control2: CGPoint( x: 48, y: 18 ) )
		let ring = CGPath( ellipseIn: CGRect( x: 12, y: 12, width: 40, height: 40 ), transform: nil )
			.copy( strokingWithWidth: 6, lineCap: .round, lineJoin: .round, miterLimit: 10 )
		let gap = wave.copy( strokingWithWidth: 14, lineCap: .round, lineJoin: .round, miterLimit: 10 )
		let line = wave.copy( strokingWithWidth: 6, lineCap: .round, lineJoin: .round, miterLimit: 10 )
		let mark = ring.subtracting( gap ).union( line )
		let scale = min( rect.width, rect.height ) / 64
		let transform = CGAffineTransform( translationX: rect.midX - 32 * scale, y: rect.midY - 32 * scale ).scaledBy( x: scale, y: scale )
		return Path( mark ).applying( transform )
	}
}

/// The time since the first chat started: counting by itself while they run, fixed once done.
struct Elapsed: View
{
	let state: LoomActivityAttributes.ContentState

	var body: some View
	{
		if let ended = state.ended
		{
			Text( Duration.seconds( max( 0, ended.timeIntervalSince( state.started ) ) ).formatted( .time( pattern: .minuteSecond ) ) )
		}
		else
		{
			Text( timerInterval: state.started ... Date.distantFuture, countsDown: false )
		}
	}
}

/// The Lock Screen's banner: the mark, the title, the state and the computer, and the timer.
struct LockScreenView: View
{
	let state: LoomActivityAttributes.ContentState

	var body: some View
	{
		HStack( spacing: 12 )
		{
			LoomMark()
				.fill( Palette.text )
				.frame( width: 34, height: 34 )
			VStack( alignment: .leading, spacing: 3 )
			{
				Text( state.title )
					.font( .headline )
					.foregroundStyle( Palette.text )
					.lineLimit( 1 )
				HStack( spacing: 6 )
				{
					Circle()
						.fill( state.tint )
						.frame( width: 7, height: 7 )
					Text( state.label )
						.foregroundStyle( state.tint )
					if !state.subtitle.isEmpty
					{
						Text( state.subtitle )
							.foregroundStyle( Palette.muted )
							.lineLimit( 1 )
					}
				}
				.font( .subheadline )
			}
			Spacer( minLength: 8 )
			Elapsed( state: state )
				.font( .title3.weight( .medium ).monospacedDigit() )
				.foregroundStyle( Palette.text )
				.lineLimit( 1 )
				.multilineTextAlignment( .trailing )
				.frame( width: 80, alignment: .trailing )
		}
		.padding( .horizontal, 18 )
		.padding( .vertical, 14 )
	}
}

struct LoomActivityWidget: Widget
{
	var body: some WidgetConfiguration
	{
		ActivityConfiguration( for: LoomActivityAttributes.self )
		{ context in
			LockScreenView( state: context.state )
				.activityBackgroundTint( Palette.canvas )
				.activitySystemActionForegroundColor( Palette.text )
				.widgetURL( context.state.url )
		}
		dynamicIsland:
		{ context in
			let state = context.state
			return DynamicIsland
			{
				DynamicIslandExpandedRegion( .leading )
				{
					LoomMark()
						.fill( Palette.text )
						.frame( width: 30, height: 30 )
						.padding( .leading, 6 )
						.frame( maxHeight: .infinity )
				}
				DynamicIslandExpandedRegion( .trailing )
				{
					// A timer's text asks for little width, so the region gets a fixed one that fits hours.
					Elapsed( state: state )
						.font( .title3.weight( .medium ).monospacedDigit() )
						.foregroundStyle( Palette.text )
						.lineLimit( 1 )
						.multilineTextAlignment( .trailing )
						.frame( width: 72, alignment: .trailing )
						.frame( maxHeight: .infinity )
						.padding( .trailing, 6 )
				}
				DynamicIslandExpandedRegion( .center )
				{
					VStack( alignment: .leading, spacing: 2 )
					{
						Text( state.title )
							.font( .headline )
							.foregroundStyle( Palette.text )
							.lineLimit( 1 )
						HStack( spacing: 5 )
						{
							Circle()
								.fill( state.tint )
								.frame( width: 6, height: 6 )
							Text( state.label )
								.foregroundStyle( state.tint )
							if !state.subtitle.isEmpty
							{
								Text( state.subtitle )
									.foregroundStyle( Palette.muted )
									.lineLimit( 1 )
							}
						}
						.font( .caption )
					}
					.frame( maxWidth: .infinity, alignment: .leading )
				}
			}
			compactLeading:
			{
				LoomMark()
					.fill( state.tint )
					.frame( width: 20, height: 20 )
			}
			compactTrailing:
			{
				Elapsed( state: state )
					.font( .caption.weight( .medium ).monospacedDigit() )
					.foregroundStyle( state.tint )
					.lineLimit( 1 )
					.multilineTextAlignment( .trailing )
					.frame( width: 42 )
			}
			minimal:
			{
				LoomMark()
					.fill( state.tint )
					.frame( width: 18, height: 18 )
			}
			.widgetURL( state.url )
			.keylineTint( state.tint )
		}
	}
}
