using Goo;

namespace Lokn.Core;

/// <summary>Writes keyboard shortcuts the way the platform shows them: <c>Ctrl+Shift+P</c> on Windows and Linux, <c>⇧⌘P</c> on macOS, where Goo's
/// primary modifier is Command.</summary>
public static class ShortcutLabels
{
	/// <summary>Gets the name of the primary modifier, the one <see cref="KeyModifiers.Primary"/> holds: Ctrl, or ⌘ on macOS and iOS.</summary>
	public static string Primary => IsApple ? "⌘" : "Ctrl";

	/// <summary>Gets the primary modifier as it starts a shortcut, before its key: <c>Ctrl+</c>, or <c>⌘</c> on macOS and iOS.</summary>
	public static string PrimaryPrefix => IsApple ? "⌘" : "Ctrl+";

	/// <summary>Gets the name of the Alt key: Alt, or ⌥ (Option) on macOS and iOS.</summary>
	public static string Alt => IsApple ? "⌥" : "Alt";

	/// <summary>Gets whether shortcuts read as on Apple's keyboards: on macOS, and on iOS with a hardware keyboard.</summary>
	private static bool IsApple => OperatingSystem.IsMacOS() || OperatingSystem.IsIOS();

	/// <summary>Converts a shortcut written as on Windows, such as <c>Ctrl+Shift+P</c>, to this platform's form. Ctrl names the primary modifier,
	/// so it becomes ⌘ on macOS and iOS.</summary>
	/// <param name="shortcut">The shortcut: modifiers and a key joined by <c>+</c>.</param>
	public static string Format( string shortcut )
	{
		if ( !IsApple )
			return shortcut;

		var parts = shortcut.Split( '+' );
		var modifiers = parts[..^1];
		return FormatMac( isControl: false, modifiers.Contains( "Alt" ), modifiers.Contains( "Shift" ), modifiers.Contains( "Ctrl" ), parts[^1] );
	}

	/// <summary>Formats a key and its modifiers, such as a command's shortcut.</summary>
	/// <param name="key">The key.</param>
	/// <param name="modifiers">The modifiers held with it.</param>
	public static string Format( Key key, KeyModifiers modifiers )
	{
		var name = key == Key.BackSlash ? "\\" : key.ToString();
		if ( IsApple )
			return FormatMac( modifiers.Ctrl, modifiers.Alt, modifiers.Shift, modifiers.Super, name );

		return (modifiers.Ctrl ? "Ctrl+" : "") + (modifiers.Shift ? "Shift+" : "") + (modifiers.Alt ? "Alt+" : "") + name;
	}

	/// <summary>Writes a macOS shortcut: the modifier symbols in the order macOS menus use, then the key.</summary>
	private static string FormatMac( bool isControl, bool isOption, bool isShift, bool isCommand, string key ) =>
		(isControl ? "⌃" : "") + (isOption ? "⌥" : "") + (isShift ? "⇧" : "") + (isCommand ? "⌘" : "") + key switch
		{
			"Enter" => "↩",
			"Left" => "←",
			"Right" => "→",
			"Up" => "↑",
			"Down" => "↓",
			_ when key.StartsWith( "Number", StringComparison.Ordinal ) && key.Length == 7 => key[6..],
			_ => key,
		};
}
