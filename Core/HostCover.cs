using Goo;

namespace Lokn.Core;

/// <summary>Builds the cover a shell draws over a panel whose paired host is not online: offline with the link's status, or removed with a way to close
/// the panel. The panel stays mounted under it, so it keeps its state and comes back as it was once the host reconnects.</summary>
internal static class HostCover
{
	/// <summary>Defines the opacity of the cover.</summary>
	private const double Alpha = 0.92;

	/// <summary>Builds the cover.</summary>
	/// <param name="app">The application, whose workspace closes the panel of a removed host.</param>
	/// <param name="panelId">The panel.</param>
	/// <param name="host">The panel's host.</param>
	/// <param name="top">The room left uncovered at the top, such as for the pane's header, so its buttons still work.</param>
	internal static Blob Build( LoknApplication app, Guid panelId, LoknHost host, double top )
	{
		var theme = Theme.Current;
		var isRemoved = host.State is LoknHostState.Removed;
		var title = isRemoved ? $"{host.Name} was removed" : $"{host.Name} is offline";
		var children = new List<Blob>
		{
			new Text { Content = title, Color = theme.Text },
		};
		if ( host.StatusText.Length > 0 )
			children.Add( new Text { Content = host.StatusText, Color = theme.Muted, FontSize = ViewStyle.SmallSize, TextWrap = TextWrap.Wrap } );
		if ( isRemoved )
			children.Add( theme.BuildButton( "Close panel", () => app.Panels.Close( panelId ) ) );

		return new Container
		{
			Key = "host-overlay",
			Position = PositionType.Absolute,
			Left = 0,
			Top = top,
			Right = 0,
			Bottom = 0,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			Gap = theme.Spacing,
			Padding = theme.Spacing * 3,
			BackgroundColor = theme.Panel.WithAlpha( Alpha ),
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = title,
			Children = children,
		};
	}
}
