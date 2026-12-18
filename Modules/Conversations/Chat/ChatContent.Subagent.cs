using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Chat;

/// <summary>Draws a subagent's conversation (<see cref="SubagentSession"/>): a header that names its chat and goes back to it, and a prompt that only
/// steers or stops it, without the chat's model, effort, usage, folder and command controls.</summary>
public sealed partial class ChatContent
{
	/// <summary>Builds the header: the chat's title, which shows the chat again, then the subagent's state mark, name, kind and model, and how it ended.</summary>
	private Row BuildSubagentHeader( SubagentSession subagent )
	{
		var theme = Theme.Current;
		var agent = subagent.Agent;
		var back = theme.BuildButton( subagent.ParentTitle, () => context.Run( subagent.Back ) );
		back.Key = "subagent-back";
		back.AccessibilityName = $"Back to {subagent.ParentTitle}";
		back.Color = theme.Muted;
		back.FontSize = ViewStyle.SmallSize;
		back.MinWidth = 0;
		back.FlexShrink = 1;
		var details = agent is null ? "" : string.Join( " · ", new[] { agent.Agent, agent.Model }.Where( part => part.Length > 0 ) );
		var children = new List<Blob>
		{
			back,
			new Text { Key = "subagent-separator", Content = "›", Color = theme.Inactive, FontSize = ViewStyle.SmallSize, FlexShrink = 0 },
			new Text
			{
				Key = "subagent-name",
				Content = subagent.AgentId,
				FontWeight = 600,
				FontSize = ViewStyle.SmallSize,
				TextWrap = TextWrap.NoWrap,
				FlexShrink = 0,
			},
		};
		if ( details.Length > 0 )
		{
			children.Add( new Text
			{
				Key = "subagent-details",
				Content = details,
				Color = theme.Muted,
				FontSize = ViewStyle.SmallSize,
				TextWrap = TextWrap.NoWrap,
				TextTrimming = TextTrimming.Ellipsis,
				MinWidth = 0,
				FlexShrink = 1,
			} );
		}
		if ( agent is { IsActive: false, Ended: { } ended } )
		{
			children.Add( new Text
			{
				Key = "subagent-ended",
				Content = $"{agent.Status} after {WorkingIndicator.FormatElapsed( ended - agent.Started )}",
				Color = agent.Status is "failed" or "aborted" ? theme.Error : theme.Muted,
				FontSize = ViewStyle.SmallSize,
				TextWrap = TextWrap.NoWrap,
				FlexShrink = 0,
			} );
		}

		return new Row
		{
			Key = "subagent-header",
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = $"{subagent.AgentId}, subagent of {subagent.ParentTitle}",
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			Gap = theme.Spacing / 2,
			Padding = new Edges( theme.Spacing / 2, ContentPadding, 0, ContentPadding ),
			Children = children,
		};
	}

	/// <summary>Builds a subagent's prompt while it works, whose messages steer it and whose button stops it when empty, and its status line; once it
	/// ended, only the status line.</summary>
	private Container BuildSubagentComposer( Blob? todo )
	{
		var column = new List<Blob>();
		if ( todo is not null )
			column.Add( todo );
		if ( BuildWorking() is { } working )
			column.Add( working );
		if ( session.IsBusy )
		{
			column.Add( new Container
			{
				Key = "conversation-prompt-box",
				Children =
				[
					new Container
					{
						Key = "conversation-prompt-frame",
						Padding = Theme.Current.Spacing * 3 / 4,
						BorderColor = Theme.Current.Border,
						BorderWidth = Theme.Current.BorderWidth,
						BorderRadius = ChatStyle.BubbleRadius,
						BackgroundColor = Theme.Current.Raised,
						BoxShadow = new BoxShadow { OffsetY = 4, Blur = 16, Color = Color.Black.WithOpacity( 0.25 ) },
						Children =
						[
							new Row
							{
								Key = "conversation-prompt-row",
								AlignItems = AlignItems.End,
								Gap = Theme.Current.Spacing,
								Children = [BuildPrompt(), BuildSubmit()],
							},
						],
					},
					Cell.Mount<PromptGlowInput, PromptGlow>( new( true, ChatStyle.BubbleRadius ), "conversation-prompt-glow" ),
				],
			} );
		}

		var status = session.Status;
		column.Add( new Row
		{
			Key = "conversation-model-rail",
			AlignItems = AlignItems.Center,
			Padding = new Edges( 0, Theme.Current.Spacing ),
			Children =
			[
				Cell.Mount<RollingTextInput, RollingText>( new( status == "Ready" ? "" : status, ViewStyle.SmallSize, Theme.Current.Muted )
				{
					FontFamily = ViewStyle.FontFamily,
					MaxLines = 3,
					Grow = true,
				}, "conversation-status" ),
			],
		} );
		return new Container
		{
			Key = "conversation-composer",
			FlexShrink = 0,
			Padding = new Edges( 0, ContentPadding, PromptInset, ContentPadding ),
			Children = [BuildColumn( "conversation-composer-column", column, Theme.Current.Spacing / 2 )],
		};
	}
}
