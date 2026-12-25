using Goo;

namespace Lokn.Core;

/// <summary>Builds module content outside a panel, such as slot contributions and notification views, containing its build failures like a panel's.</summary>
/// <param name="content">The content.</param>
/// <param name="subject">Names the content in a failure, such as "The git status item".</param>
internal sealed class ContentSurface( PanelContent content, string subject ) : Cell
{
	/// <summary>Creates the surface of a slot contribution.</summary>
	internal ContentSurface( SlotItem item ) : this( item.Content, $"{item.ModuleId} in {item.Slot}" )
	{
	}

	/// <summary>Builds the content, or a contained failure in its place.</summary>
	public override Blob Build()
	{
		try
		{
			return content.Build() ?? throw new InvalidOperationException( "The content returned nothing." );
		}
		catch ( Exception error )
		{
			return new Container
			{
				Padding = Theme.Current.Spacing,
				Gap = Theme.Current.Spacing,
				Children =
				[
					new Text { Content = $"{subject} could not render", Color = Theme.Current.Accent },
					new Text { Content = error.Message, Color = Theme.Current.Muted },
				],
			};
		}
	}
}
