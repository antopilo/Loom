namespace Lokn.Core;

/// <summary>Lets a panel that shows screens of its own on a compact touch screen, such as Settings' sections, drive the phone's navigation bar: the
/// bar shows the screen's title, its back button names the screen it returns to, and back goes there before it leaves the panel.</summary>
/// <remarks>The shell reads these while it builds, so a <see cref="Goo.State{T}"/> they read rebuilds the bar when it changes.</remarks>
public interface ICompactNavigation
{
	/// <summary>Gets the title of the panel's current screen, or null for the panel's own title.</summary>
	string? CompactTitle { get; }

	/// <summary>Gets the title of the screen back returns to inside the panel, or null at the panel's first screen, where back leaves the panel.</summary>
	string? CompactBackTitle { get; }

	/// <summary>Goes back one screen inside the panel.</summary>
	/// <returns>Whether the panel went back; false at its first screen, where back leaves the panel.</returns>
	bool GoBackCompact();
}
