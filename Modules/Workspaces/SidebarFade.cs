using System.Numerics;
using Goo;
using Lokn.Core;

namespace Lokn.Modules.Workspaces;

/// <summary>Ends a sidebar title too long for its row with a soft fade to transparent instead of an ellipsis, as Arc does; where Loom draws like a
/// native app (<see cref="VisualEffects.IsNative"/>) it ends in an ellipsis, as Finder's and Mail's sidebars do.</summary>
/// <remarks>The fade is a Goo shader effect compiled from <c>Shaders/fade.slang</c> by <c>scripts/shaders.ps1</c>; it scales the text's own pixels, so it
/// shows the same over any row color and over a translucent window. Each faded title is a layer of its own, which the ellipsis avoids.</remarks>
public static class SidebarFade
{
	/// <summary>Defines the fade's length as a multiple of the text's height.</summary>
	private const float LengthInHeights = 2.2f;

	/// <summary>Holds the effect, shared by every faded title, created on first use.</summary>
	private static readonly Lazy<ShaderEffect> _effect = new( () =>
	{
		using var stream = typeof( SidebarFade ).Assembly.GetManifestResourceStream( "Lokn.Workspaces.fade.goo-effect" )
			?? throw new InvalidOperationException( "The sidebar fade effect is not embedded." );
		using var bytes = new MemoryStream();
		stream.CopyTo( bytes );
		var effect = new ShaderEffect( new ShaderEffectProgram( bytes.ToArray(), false ), false, 0, 0 );
		effect.SetParameter( 0, new Vector4( LengthInHeights, 0, 0, 0 ) );
		return effect;
	} );

	/// <summary>Makes a one-line title fill its row's room and fade out at the end of it, or end in an ellipsis where Loom draws like a native app.</summary>
	/// <param name="text">The title, which must not wrap.</param>
	/// <returns>The same title.</returns>
	public static Text Apply( Text text )
	{
		text.Overflow = Overflow.Hidden;
		// The end sits at the end of the room, so a title that fits keeps all its letters.
		text.FlexGrow = 1;
		if ( VisualEffects.IsNative )
		{
			text.TextTrimming = TextTrimming.Ellipsis;
			return text;
		}

		text.TextTrimming = TextTrimming.None;
		text.ShaderEffect = _effect.Value;
		return text;
	}
}
