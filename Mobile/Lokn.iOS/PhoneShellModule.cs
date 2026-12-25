using Lokn.Core;

namespace Lokn.iOS;

/// <summary>Registers the phone shell's Settings, under the desktop's shell module identifier so modules reach it the same way: the Settings panel,
/// its Open Settings command, the <c>lokn://shell/settings/&lt;setting id&gt;</c> link that opens Settings at a setting, and the Search palette's
/// Panels, Actions and Settings.</summary>
/// <remarks>Settings opens as a panel, pushed over the sidebar as any panel is on the phone, rather than in the desktop's popup window.</remarks>
internal sealed class PhoneShellModule : ILoknModule
{
	/// <summary>Defines the panel type the Settings panel registers under, the desktop's <c>shell.settings</c>.</summary>
	private const string SettingsType = "shell.settings";

	/// <summary>Gets the desktop shell module's identifier, which links such as <c>lokn://shell/settings/…</c> name.</summary>
	public string Id => "shell";

	/// <summary>Gets the shell module's display name.</summary>
	public string Title => "Shell";

	/// <summary>Keeps Settings available for the app's lifetime.</summary>
	public bool CanUnload => false;

	/// <summary>Defines the route of <c>lokn://shell/settings/&lt;setting id&gt;</c>, which opens Settings at that setting.</summary>
	internal const string SettingsRoute = "settings";

	/// <summary>Registers the Settings panel, its command and link, and the shell's search providers.</summary>
	public void Register( ModuleBuilder builder ) => builder
		.PanelOnly( "settings", "Settings", context => new SettingsContent( context ) )
		.Command( "open.settings", "Open Settings", context => OpenSettings( context.App ) )
		.Route( SettingsRoute, request =>
		{
			if ( request.App.Settings.Definitions.FirstOrDefault( item => item.Id == Uri.UnescapeDataString( request.Path ) ) is { } setting )
				ShowSetting( request.App, setting );
			else
				OpenSettings( request.App );
		} )
		.AddShellSearch( ShowSetting );

	/// <summary>Shows the Settings panel, opening it the first time.</summary>
	/// <returns>The Settings panel's content, or null when it failed to open, which the app reports.</returns>
	internal static SettingsContent? OpenSettings( LoknApplication app )
	{
		var open = app.Panels.FindContent<SettingsContent>();
		app.Panels.Activate( open?.Id ?? app.Panels.Open( SettingsType ) );
		return (open ?? app.Panels.FindContent<SettingsContent>())?.Content;
	}

	/// <summary>Shows Settings at the section holding a setting, highlighted and scrolled into view.</summary>
	internal static void ShowSetting( LoknApplication app, SettingDefinition setting ) => OpenSettings( app )?.ShowSetting( setting );
}
