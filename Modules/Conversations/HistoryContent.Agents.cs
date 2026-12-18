using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;
using Lokn.Modules.Chat;
using Lokn.Modules.Workspaces;

namespace Lokn.Modules.Conversations;

/// <summary>Lists, under a task's row, the subagents its chat's agent runs, and those that ended during its current turn; choosing one shows its
/// conversation in the chat's panel.</summary>
internal sealed partial class HistoryContent
{
	/// <summary>Defines the width of the column a subagent's state mark sits in, in logical pixels, so the names line up.</summary>
	private const int AgentMarkWidth = 12;

	/// <summary>Adds a task's row and, under it, a row per subagent its chat's agent lists.</summary>
	/// <param name="conversation">The task.</param>
	/// <param name="index">The task's place in the list it shows in, top first.</param>
	/// <param name="list">The list it shows in among its project's, such as a worktree's; empty for the only one.</param>
	/// <param name="indent">How far the task's row is inset.</param>
	/// <param name="rows">The rows to add to.</param>
	private void AddConversation( ConversationInfo conversation, int index, string list, int indent, List<SidebarRow> rows )
	{
		rows.Add( new( "chat:" + conversation.Id, SidebarRows.RowGap, () => BuildConversation( conversation, index, list, indent ) ) );
		foreach ( var agent in Host.Store.GetAgents( conversation.Id ) )
			rows.Add( new( $"agent:{conversation.Id:N}:{agent.Id}", SidebarRows.RowGap, () => BuildAgent( conversation, agent, indent ) ) );
	}

	/// <summary>Builds one subagent's row, one step further in than its task: its state mark, its name, and how long it has run or ran.</summary>
	private Button BuildAgent( ConversationInfo conversation, ChatSubagent agent, int indent )
	{
		var theme = Theme.Current;
		var chat = Host.Ref( conversation.Id );
		var isShown = module.FindShownSubagent( chat ) == agent.Id;
		var state = agent.IsActive ? "working" : agent.Status;
		var button = _sidebar.BuildAction( agent.Id, () => module.SelectSubagent( context.App, chat, agent.Id ),
			$"{agent.Id}, subagent of {conversation.Title}, {state}" );
		button.Key = "agent:" + agent.Id;
		button.FlexDirection = FlexDirection.Row;
		button.JustifyContent = JustifyContent.Start;
		button.AlignItems = AlignItems.Center;
		button.Gap = theme.Spacing;
		button.MinWidth = 0;
		button.Margin = new Edges( 0, 0, 0, indent + SidebarRows.ChevronColumn );
		button.BackgroundColor = isShown ? theme.Raised : Color.Transparent;
		button.Children =
		[
			new Container
			{
				Key = "mark",
				Width = AgentMarkWidth,
				FlexShrink = 0,
				AlignItems = AlignItems.Center,
				Children = [BuildAgentMark( agent )],
			},
			new Text
			{
				Key = "name",
				Content = agent.Id,
				Color = agent.IsActive || isShown ? theme.Text : theme.Muted,
				FontSize = theme.FontSize - 1,
				TextWrap = TextWrap.NoWrap,
				TextTrimming = TextTrimming.Ellipsis,
				FlexGrow = 1,
				MinWidth = 0,
			},
			Cell.Mount<AgentClockInput, AgentClock>( new( agent.Started, agent.Ended ), "clock" ),
		];
		return button;
	}

	/// <summary>Builds a subagent's state mark: a pulsing dot while it runs, a hollow ring while it waits to start or once it completed, and a square
	/// when it failed or was stopped.</summary>
	private static Blob BuildAgentMark( ChatSubagent agent )
	{
		var theme = Theme.Current;
		const int size = ActivityOrb.Size;
		return agent.Status switch
		{
			"running" => Cell.Mount<Color, ActivityOrb>( theme.Accent, "running" ),
			"failed" or "aborted" => new Container { Key = "failed", Width = size, Height = size, BorderRadius = 1.5, BackgroundColor = theme.Error },
			_ => new Container
			{
				Key = agent.Status,
				Width = size,
				Height = size,
				BorderRadius = size / 2.0,
				BorderWidth = 1.5,
				BorderColor = agent.Status == "completed" ? theme.Success : theme.Inactive,
			},
		};
	}

	/// <summary>Describes how long a subagent has run.</summary>
	/// <param name="Started">When it started.</param>
	/// <param name="Ended">When it ended, or null while it works.</param>
	internal sealed record AgentClockInput( DateTimeOffset Started, DateTimeOffset? Ended );

	/// <summary>Shows how long a subagent has run, counting each second while it works and its row is seen, and how long it ran once it ended.</summary>
	internal sealed class AgentClock : GuardedCell<AgentClockInput>
	{
		/// <summary>Defines how often the elapsed time is read again, in milliseconds.</summary>
		private const double ClockMs = 500;

		/// <summary>Counts changes of the elapsed time shown; reading it rebuilds the clock on each.</summary>
		private readonly State<int> _tick = new( 0 );

		/// <summary>Starts and stops the clock as the row comes into and out of view.</summary>
		private readonly MotionSwitch _motion;

		/// <summary>Holds the clock while it counts, or null; Goo stops it when the row unmounts.</summary>
		private WindowTimer? _clock;

		/// <summary>Stores the elapsed time the last build showed.</summary>
		private string _elapsed = "";

		/// <summary>Creates the clock; its first build starts counting once the row is seen.</summary>
		public AgentClock() => _motion = new( UpdateClock );

		/// <summary>Builds the elapsed time.</summary>
		protected override Blob BuildView( AgentClockInput input )
		{
			_ = _tick.Value;
			_motion.Update( Host, input.Ended is null && LiveMotion.IsSeen( Host ) );
			_elapsed = WorkingIndicator.FormatElapsed( (input.Ended ?? DateTimeOffset.UtcNow) - input.Started );
			return new Text
			{
				Content = _elapsed,
				Color = input.Ended is null ? Theme.Current.Accent : Theme.Current.Inactive,
				FontSize = Theme.Current.FontSize - 2,
				TextWrap = TextWrap.NoWrap,
				FlexShrink = 0,
			};
		}

		/// <summary>Counts while the subagent works and its row is seen, and stops otherwise.</summary>
		private void UpdateClock( bool isCounting )
		{
			_clock?.Dispose();
			_clock = isCounting ? Every( TimeSpan.FromMilliseconds( ClockMs ), UpdateElapsed ) : null;
		}

		/// <summary>Rebuilds the clock once the elapsed time it shows is out of date.</summary>
		private void UpdateElapsed()
		{
			if ( WorkingIndicator.FormatElapsed( DateTimeOffset.UtcNow - Input.Started ) != _elapsed )
				_tick.Value++;
		}
	}
}
