using Goo;

namespace Lokn.Core;

/// <summary>Decides how Loom draws its visual effects on this platform; the shell and every module read it rather than the operating system.</summary>
/// <remarks>
/// On macOS and iOS Loom draws like a native app, so scrolling stays smooth at 120 Hz and an idle window costs the GPU nothing: no shader effects, no
/// in-app blurs, no blurred shadows, no opacity fades that draw a subtree into its own layer, and no animation that runs on its own. Each effect has a
/// plain replacement there, such as an ellipsis for a faded title, a solid accent for a running light, or a hairline border for a soft shadow. The
/// window's own backdrop stays, since macOS composites it itself. Windows and Linux keep the effects.
/// </remarks>
public static class VisualEffects
{
	/// <summary>Gets whether Loom draws like a native app here, without effects that cost the GPU a layer or a frame of their own: true on macOS and iOS.</summary>
	public static bool IsNative { get; } = OperatingSystem.IsMacOS() || OperatingSystem.IsIOS();

	/// <summary>Gets a surface's shadow stack: the given soft shadow, or none where Loom draws like a native app and the surface's hairline border lifts it instead.</summary>
	/// <param name="shadow">The shadow drawn where effects are on.</param>
	/// <returns>A stack to assign to <c>BoxShadows</c>.</returns>
	public static BoxShadow[] Lift( BoxShadow shadow ) => IsNative ? [] : [shadow];
}
