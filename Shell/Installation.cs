using Microsoft.Win32;
using Velopack.Locators;

namespace Lokn;

/// <summary>Knows where an installed Loom lives, and cleans up after Loom when the installer removes it.</summary>
/// <remarks>
/// Velopack starts Loom.exe with a hook argument when it installs, updates or uninstalls Loom, and <c>Main</c> answers it
/// first. Velopack itself removes the install folder and every shortcut that points into it, which includes the Start menu
/// shortcut the Notifications module writes. User data in <c>%LOCALAPPDATA%\Lokn</c> is kept.
/// On macOS the install is <c>Loom.app</c>, which Velopack replaces whole on an update, and it keeps its downloads in
/// <c>~/Library/Caches/velopack/Loom</c>; the app is removed by moving it to the Trash, so there is nothing to clean up.
/// </remarks>
internal static class Installation
{
	/// <summary>Defines the notification protocol key, written by the Notifications module's <c>NotificationIdentity</c>.</summary>
	/// <remarks>The shell cannot reference a feature module, so the name is repeated here; keep the two equal.</remarks>
	private const string NotificationProtocolKey = @"Software\Classes\lokn-notification";

	/// <summary>Gets whether this Loom runs from an install rather than from a build, so it can take updates.</summary>
	internal static bool IsInstalled => VelopackLocator.IsCurrentSet && VelopackLocator.Current.CurrentlyInstalledVersion is not null;

	/// <summary>Gets the folder downloaded module updates go to, beside the install's app folder, or null when Loom runs from a build.</summary>
	/// <remarks>It sits in the install's root, not in <c>current</c>, which an application update replaces; uninstalling removes it. On macOS it sits
	/// beside Velopack's packages folder instead, since writing into the signed app bundle would break its signature, and a Loom installed for every
	/// user cannot write there.</remarks>
	internal static string? ModuleUpdatesDirectory =>
		!IsInstalled ? null
		: OperatingSystem.IsMacOS() ? VelopackLocator.Current.PackagesDir is { } packages ? Path.Combine( Path.GetDirectoryName( packages )!, "module-updates" ) : null
		: VelopackLocator.Current.RootAppDir is { } root ? Path.Combine( root, "module-updates" ) : null;

	/// <summary>Removes what this install registered outside its folder, which Velopack does not know about.</summary>
	/// <remarks>The protocol is left alone when it opens another Loom, such as a development build the user ran last.</remarks>
	internal static void RemoveRegistration()
	{
		if ( !OperatingSystem.IsWindows() || Environment.ProcessPath is not { } executable )
			return;

		using ( var command = Registry.CurrentUser.OpenSubKey( NotificationProtocolKey + @"\shell\open\command" ) )
		{
			if ( command?.GetValue( "" ) is not string line || !line.Contains( executable, StringComparison.OrdinalIgnoreCase ) )
				return;
		}

		Registry.CurrentUser.DeleteSubKeyTree( NotificationProtocolKey, throwOnMissingSubKey: false );
	}
}
