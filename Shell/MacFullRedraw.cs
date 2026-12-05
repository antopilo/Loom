using System.Reflection;
using System.Runtime.Versioning;
using Goo;
using Lokn.Core;

namespace Lokn;

/// <summary>Makes Goo redraw the whole window for each frame on macOS, instead of only the part that changed.</summary>
/// <remarks>
/// Goo redraws only what changed since the swapchain image it renders into last showed, and trusts that image to still hold that frame. MoltenVK backs
/// each acquired image with whichever Core Animation drawable is free, so the image can hold an older frame: a caret blink or a hover then drew onto
/// that older frame and the rest of the window flickered back to it, such as a hovered button's outline appearing and vanishing with the caret.
/// Goo has no setting for this, so after each presented frame its record of what every image holds is cleared, which makes the next frame whole.
/// This reaches into Goo's internals; once Goo redraws whole frames on macOS itself, delete this class. When Goo's internals change, it does nothing
/// and logs why.
/// </remarks>
[SupportedOSPlatform( "macos" )]
internal static class MacFullRedraw
{
	/// <summary>Starts clearing the window's swapchain image records after each presented frame.</summary>
	internal static void Attach( Window window )
	{
		const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
		var targetField = typeof( Window ).GetField( "windowTarget", Instance );
		FieldInfo? generationField = null;
		MethodInfo? reset = null;
		window.PresentationAccepted += _ =>
		{
			if ( targetField?.GetValue( window ) is not { } target )
				return;

			generationField ??= target.GetType().GetField( "generation", Instance );
			if ( generationField?.GetValue( target ) is not { } generation )
				return;

			reset ??= generation.GetType().GetMethod( "ResetSceneVersions", Instance, Type.EmptyTypes );
			if ( reset is null )
			{
				LogFile.Append( Path.Combine( LoknPaths.TempRoot, "graphics.log" ), "MacFullRedraw: Goo has no ResetSceneVersions; partial redraws stay on." );
				targetField = null;
				return;
			}

			reset.Invoke( generation, null );
		};
	}
}
