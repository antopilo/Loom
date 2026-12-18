using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Account;

/// <summary>Shows the signed-in Loom account beside Loom's mark at the top of the sidebar: its GitHub picture in a ring and <c>@login</c>, which open
/// Settings › Account. Signed out, it shows nothing.</summary>
internal sealed class AccountChip( PanelContext context, AccountService service ) : PanelContent
{
	/// <summary>Defines the picture's size in logical pixels.</summary>
	private const int PictureSize = 20;

	/// <summary>Defines the width of the ring around the picture in logical pixels.</summary>
	private const double RingWidth = 1.5;

	/// <summary>Defines the widest the name grows before it ends in an ellipsis, in logical pixels.</summary>
	private const int NameMaxWidth = 140;

	/// <summary>Defines the chip's height, matching the titlebar's other actions.</summary>
	private const int ChipHeight = 28;

	/// <summary>Builds the chip, or an empty box while signed out.</summary>
	public override Blob Build()
	{
		if ( service.Account is not { } account )
			return new Container { Key = "signed-out" };

		var theme = Theme.Current;
		var name = "@" + account.Login;
		return new Button
		{
			Key = "account",
			Height = ChipHeight,
			FlexShrink = 1,
			MinWidth = 0,
			Padding = new Edges( 0, 6, 0, 4 ),
			Gap = 7,
			FlexDirection = FlexDirection.Row,
			AlignItems = AlignItems.Center,
			BorderRadius = theme.Radius,
			Focusable = true,
			Cursor = Cursor.Pointer,
			AccessibilityName = $"Loom account {name}",
			OnClick = () => context.Run( () => context.App.OpenLink( LoknLinks.Create( "shell", "settings", AccountModule.Entry.Id ) ) ),
			HoverStyle = new Style { BackgroundColor = theme.CaptionHover },
			FocusStyle = new Style { BackgroundColor = theme.CaptionHover },
			Children =
			[
				BuildPicture( theme, account ),
				new Text
				{
					Content = name,
					Color = theme.Muted,
					MinWidth = 0,
					MaxWidth = NameMaxWidth,
					FlexShrink = 1,
					TextWrap = TextWrap.NoWrap,
					TextTrimming = TextTrimming.Ellipsis,
				},
			],
		};
	}

	/// <summary>Builds the round picture inside an accent ring, or the login's first letter until the picture loaded.</summary>
	private Container BuildPicture( Theme theme, SharingAccount account ) => new()
	{
		Width = PictureSize,
		Height = PictureSize,
		FlexShrink = 0,
		AlignItems = AlignItems.Center,
		JustifyContent = JustifyContent.Center,
		BorderRadius = PictureSize / 2.0,
		BorderWidth = RingWidth,
		BorderColor = theme.Accent,
		BackgroundColor = theme.CaptionHover,
		Overflow = Overflow.Hidden,
		Children = service.Avatar is { } picture
			? [new Image { Source = picture, Fit = ContentFit.Cover, Width = Length.Percent( 100 ), Height = Length.Percent( 100 ) }]
			: [new Text { Content = account.Login[..1].ToUpperInvariant(), FontSize = 10, FontWeight = 600, Color = theme.Muted }],
	};
}
