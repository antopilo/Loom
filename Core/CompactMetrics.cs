namespace Lokn.Core;

/// <summary>Defines the sizes views use on a compact touch screen (<see cref="LoknApplication.IsCompact"/>), after Apple's Human Interface Guidelines,
/// in Goo's units; docs/proposals/mobile.md, Phone design rules, lists them in points.</summary>
public static class CompactMetrics
{
	/// <summary>Defines how many points one Goo unit covers on a phone: the theme's 13-unit body text then reads at 17 points, iOS's body size.</summary>
	public const double Zoom = 17.0 / 13.0;

	/// <summary>Defines the smallest size of anything a finger taps, 44 points.</summary>
	public const int TouchTarget = 34;

	/// <summary>Defines the side margin of screens and lists, 16 points, inside the safe area.</summary>
	public const int Margin = 12;

	/// <summary>Defines the navigation bar's height under the status bar, 44 points.</summary>
	public const int BarHeight = 34;

	/// <summary>Defines the size of a first screen's large title, 34 points.</summary>
	public const int LargeTitleSize = 26;

	/// <summary>Defines the weight of a large title: bold.</summary>
	public const int LargeTitleWeight = 700;

	/// <summary>Defines the weight of the navigation bar's title and of section titles: semibold.</summary>
	public const int TitleWeight = 600;

	/// <summary>Defines the corner radius of inset groups and cards, 10 points.</summary>
	public const int GroupRadius = 8;

	/// <summary>Defines the size of a section header, small muted capitals as in grouped lists, 13 points.</summary>
	public const int SectionHeaderSize = 10;
}
