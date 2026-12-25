using Goo;
using Lokn.Core;

namespace Lokn;

/// <summary>Shows Settings on the desktop: the shared <see cref="SettingsContent"/>, with the shell's own modules sharing one Shell tab first, then
/// the Modules tab, which turns modules on and off and installs community modules, then one tab per feature module.</summary>
/// <param name="context">The panel's context.</param>
internal sealed class DesktopSettingsContent( PanelContext context ) : SettingsContent( context )
{
	/// <summary>Defines the modules built into the shell, whose settings share the Shell tab.</summary>
	private static readonly HashSet<string> ShellModules = ["shell", "theme", "hotload"];

	/// <summary>Defines the Shell tab, first, whose search results name only their category.</summary>
	private static readonly SettingsTab ShellTab = new( "", "Shell" ) { Order = -2, NamesResults = false };

	/// <summary>Defines the Modules tab, after the Shell tab, whose key no module identifier can take.</summary>
	private static readonly SettingsTab ModulesTab = new( " modules", "Modules" ) { Order = -1 };

	/// <summary>Tracks the text typed into the community module search.</summary>
	private readonly State<string> _communityQuery = new( "" );

	/// <summary>Tracks whether the community list was asked for once, so a failed read is not repeated on every build.</summary>
	private bool _isCommunityRequested;

	/// <summary>Gets the tab a module's settings show on: the Shell tab for the shell's own modules, the Modules tab for the community
	/// module's, else the module's own.</summary>
	protected override SettingsTab ComputeTab( string moduleId, string title ) =>
		moduleId == "community" ? ModulesTab : ShellModules.Contains( moduleId ) ? ShellTab : base.ComputeTab( moduleId, title );

	/// <summary>Lists the Modules tab, shown whether or not a module has settings there.</summary>
	protected override IEnumerable<SettingsTab> ListPages() => [ModulesTab];

	/// <summary>Builds the Modules tab's module list and community modules, above the community module's settings.</summary>
	protected override IEnumerable<Blob> BuildPage( string tabId ) => tabId == ModulesTab.Id ? [.. BuildModules(), .. BuildCommunity()] : [];

	/// <summary>Shows a saved Acrylic backdrop as Glass where the system has one translucent material, such as Linux; it stays saved for Windows and macOS.</summary>
	protected override object ComputeShownChoice( SettingDefinition definition, object value ) =>
		!ShellSettings.HasTwoBackdrops && definition == ShellSettings.Backdrop && value is ShellSettings.AcrylicBackdrop ? ShellSettings.MicaBackdrop : value;

	/// <summary>Gets how long the sidebar's selection slides, the shell's move duration.</summary>
	protected override int SelectionMoveMs => Context.App.Settings.Get( ShellSettings.MoveDuration );

	/// <summary>Builds the Modules tab: every installed module in a card, with what it needs, what needs it, and a switch that turns it on or off.</summary>
	/// <remarks>
	/// Turning a module on also turns on the modules it needs; a module that others need stays on until they are off; the shell's own modules
	/// always stay on. The choice is kept across restarts.
	/// </remarks>
	private IEnumerable<Blob> BuildModules()
	{
		var theme = Theme.Current;
		var app = Context.App;
		var loaded = app.Modules.ToDictionary( module => module.Id );
		var known = app.AvailableModules.ToDictionary( module => module.Id );
		string Title( string id ) => known.GetValueOrDefault( id )?.Title ?? id;
		var groups = app.AvailableModules
			.GroupBy( module => !module.CanUnload || ShellModules.Contains( module.Id ) ? "Built into the shell" : "Features" )
			.OrderBy( group => group.Key == "Built into the shell" ? 0 : 1 );
		foreach ( var group in groups )
		{
			yield return BuildHeading( group.Key );
			var rows = new List<Blob>();
			foreach ( var module in group.OrderBy( module => module.Title, StringComparer.CurrentCulture ) )
			{
				var isOn = loaded.ContainsKey( module.Id );
				var needs = module.Dependencies;
				var neededBy = loaded.Values.Where( other => other.Dependencies.Contains( module.Id ) ).Select( other => other.Title ).ToArray();
				var missing = ComputeOffNeeds( module, known, loaded );
				var isInstalled = missing.All( known.ContainsKey );
				var note = !module.CanUnload ? "Always on."
					: isOn && neededBy.Length > 0 ? $"Needed by {string.Join( ", ", neededBy )}."
					: !isOn && !isInstalled ? $"Needs {string.Join( ", ", missing.Where( id => !known.ContainsKey( id ) ) )}, which is not installed."
					: !isOn && missing.Count > 0 ? $"Also turns on {string.Join( ", ", missing.Select( Title ) )}."
					: null;
				var isEnabled = module.CanUnload && (isOn ? neededBy.Length == 0 : isInstalled);
				List<Blob> lines =
				[
					new Row
					{
						Gap = theme.Spacing,
						AlignItems = AlignItems.Center,
						Children =
						[
							new Text { Content = module.Title, FontWeight = TitleWeight },
							new Text { Content = module.Id, Color = theme.Muted, FontSize = theme.FontSize - 1 },
						],
					},
					.. needs.Count > 0 ? [new Text { Content = $"Uses {string.Join( ", ", needs.Select( Title ) )}.", Color = theme.Muted }] : Array.Empty<Blob>(),
					.. note is not null ? [new Text { Content = note, Color = isEnabled ? theme.Muted : theme.Accent, FontSize = theme.FontSize - 1 }] : Array.Empty<Blob>(),
				];
				var toggle = BuildToggle( module.Title, isOn, isEnabled, () =>
				{
					if ( isOn )
						app.Unload( module.Id );
					else
					{
						// Needed modules first, in the order they need each other.
						foreach ( var id in missing )
							app.Enable( id );
						app.Enable( module.Id );
					}
				} );
				rows.Add( BuildRow( "module:" + module.Id, module.Title, lines, toggle, isFirst: rows.Count == 0 ) );
			}

			yield return BuildCard( "modules:" + group.Key, group.Key, rows );
		}
	}

	/// <summary>Builds the Community section of the Modules tab: a search field, then every hub module and every installed one, each with
	/// Install, Update or Remove.</summary>
	/// <remarks>The hub is read the first time the tab shows; Refresh reads it again.</remarks>
	private IEnumerable<Blob> BuildCommunity()
	{
		var theme = Theme.Current;
		var app = Context.App;
		if ( app.AvailableModules.OfType<CommunityModule>().FirstOrDefault() is not { } community )
			yield break;

		if ( community.Index is null && !community.IsLoading && !_isCommunityRequested )
		{
			_isCommunityRequested = true;
			Context.Post( () => community.Refresh() );
		}

		yield return BuildHeading( "Community",
			new TextEntry
			{
				Value = _communityQuery.Value,
				Controlled = true,
				Placeholder = "Search community modules",
				Width = FieldWidth,
				Height = ControlHeight,
				Padding = new Edges( 0, theme.Spacing ),
				BackgroundColor = theme.Canvas,
				BorderColor = theme.Border,
				BorderWidth = theme.BorderWidth,
				BorderRadius = theme.Radius + 2,
				AccessibilityName = "Search community modules",
				OnChange = text => _communityQuery.Value = text,
			},
			BuildQuiet( community.IsLoading ? "Loading…" : "Refresh", () => community.Refresh(), isEnabled: !community.IsLoading, name: "Refresh community modules" ) );
		yield return new Text
		{
			Content = $"From {community.SourceLabel}. Each module is reviewed before it joins the hub, but it runs with your rights: install only what you trust.",
			Color = theme.Muted,
			FontSize = theme.FontSize - 1,
			Margin = new Edges( 0, 0, theme.Spacing, 0 ),
		};

		var installed = community.Installed.ToDictionary( module => module.Id );
		var offered = community.Index?.Modules ?? [];
		var query = _communityQuery.Value.Trim();
		bool Matches( string text ) => text.Contains( query, StringComparison.CurrentCultureIgnoreCase );
		var entries = offered
			.Select( module => (module.Id, Hub: (HubModule?)module, Name: module.Name) )
			.Concat( installed.Values.Where( module => offered.All( item => item.Id != module.Id ) ).Select( module => (module.Id, Hub: (HubModule?)null, module.Name) ) )
			.Where( entry => query.Length == 0 || Matches( entry.Name ) || Matches( entry.Id ) || entry.Hub is { } hub && (Matches( hub.Author ) || Matches( hub.Description )) )
			.OrderBy( entry => installed.ContainsKey( entry.Id ) ? 0 : 1 )
			.ThenBy( entry => entry.Name, StringComparer.CurrentCulture )
			.ToArray();

		var rows = new List<Blob>();
		Blob BuildMessage( string text, Color color ) => BuildRow( "message", text, [new Text { Content = text, Color = color }], null, isFirst: rows.Count == 0 );
		if ( community.Error is { } error )
			rows.Add( BuildMessage( $"Could not read the module list: {error}", theme.Accent ) );
		else if ( community.Index is null )
			rows.Add( BuildMessage( "Loading the module list…", theme.Muted ) );

		foreach ( var (id, hub, name) in entries )
			rows.Add( BuildCommunityRow( community, id, hub, name, installed.GetValueOrDefault( id ), isFirst: rows.Count == 0 ) );

		if ( rows.Count == 0 )
			rows.Add( BuildMessage( query.Length > 0 ? "No community module matches." : "The hub has no modules yet.", theme.Muted ) );

		yield return BuildCard( "community", "Community modules", rows );
	}

	/// <summary>Builds one community module's row: its name, version and author, what it does, its state, and its buttons.</summary>
	private Container BuildCommunityRow( CommunityModule community, string id, HubModule? hub, string name, InstalledModule? installed, bool isFirst )
	{
		var theme = Theme.Current;
		var app = Context.App;
		var isBusy = community.IsBusy( id );
		var isUpdate = hub is not null && installed is not null && CommunityHub.ParseVersion( hub.Version ) > CommunityHub.ParseVersion( installed.Version );
		var isLoaded = app.Modules.Any( module => module.Id == id );
		var isKnown = app.AvailableModules.Any( module => module.Id == id );
		var (note, isWarning) = (isBusy, installed, hub) switch
		{
			(true, _, _) => ("Working…", false),
			(_, null, _) => ((string?)null, false),
			(_, _, null) => ("Installed. This module is no longer in the hub.", true),
			_ when isUpdate => ($"Version {installed.Version} installed.", false),
			_ when isLoaded => ("Installed.", false),
			_ when isKnown => ("Installed, and turned off above.", false),
			_ => ("Installed, but it did not load with this version of Loom. The error notice says why.", true),
		};

		var buttons = new List<Blob>();
		if ( hub is not null && installed is null )
			buttons.Add( theme.BuildButton( "Install", () => community.Install( hub ), !isBusy ) );
		if ( hub is not null && isUpdate )
			buttons.Add( theme.BuildButton( $"Update to {hub.Version}", () => community.Install( hub ), !isBusy ) );
		if ( installed is not null )
			buttons.Add( BuildQuiet( "Remove", () => community.Remove( id ), !isBusy, $"Remove {name}" ) );

		var heading = new List<Blob> { new Text { Content = name, FontWeight = TitleWeight } };
		if ( (hub?.Version ?? installed?.Version) is { Length: > 0 } version )
			heading.Add( new Text { Content = version, Color = theme.Muted, FontSize = theme.FontSize - 1 } );
		if ( hub is not null )
			heading.Add( new Text { Content = $"by {hub.Author}", Color = theme.Muted, FontSize = theme.FontSize - 1 } );

		List<Blob> lines =
		[
			new Row { Gap = theme.Spacing, AlignItems = AlignItems.Center, Children = heading },
			.. hub is not null ? [new Text { Content = hub.Description, Color = theme.Muted }] : Array.Empty<Blob>(),
			.. note is not null ? [new Text { Content = note, Color = isWarning ? theme.Accent : theme.Muted, FontSize = theme.FontSize - 1 }] : Array.Empty<Blob>(),
		];
		return BuildRow( "community:" + id, name, lines, buttons.Count > 0 ? new Row { Gap = theme.Spacing, Children = buttons } : null, isFirst );
	}

	/// <summary>Lists the modules that are off and that a module needs, directly or through another, those needed first.</summary>
	private static List<string> ComputeOffNeeds( ILoknModule module, IReadOnlyDictionary<string, ILoknModule> known, IReadOnlyDictionary<string, ModuleInfo> loaded )
	{
		var order = new List<string>();
		void Visit( string id )
		{
			if ( loaded.ContainsKey( id ) || order.Contains( id ) )
				return;
			if ( known.TryGetValue( id, out var need ) )
			{
				foreach ( var next in need.Dependencies )
					Visit( next );
			}
			order.Add( id );
		}

		foreach ( var id in module.Dependencies )
			Visit( id );
		return order;
	}
}
