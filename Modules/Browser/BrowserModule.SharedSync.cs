using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lokn.Core;

namespace Lokn.Modules.Browser;

/// <summary>Keeps shared pages up to date: when a shared page's file, a file beside it such as its stylesheet, or the style chosen in its ⚙ panel changes,
/// the page is packed again and its link serves the new version, for everyone who opens it.</summary>
/// <remarks>The chosen styles are kept in <c>reports\styles.json</c> by file. Changes wait <see cref="SyncDelay"/> after the last one, so an agent
/// writing a report in several steps uploads it once; a page whose packed bytes did not change is not uploaded again.</remarks>
public sealed partial class BrowserModule
{
	/// <summary>Defines how long a shared page waits after its last change before it uploads.</summary>
	private static readonly TimeSpan SyncDelay = TimeSpan.FromSeconds( 1.5 );

	/// <summary>Holds the module's context while it runs, which posts back to the UI thread, or null once stopped.</summary>
	private ModuleContext? _moduleContext;

	/// <summary>Stores the styles chosen per report file, once read.</summary>
	private Dictionary<string, ReportStyle>? _styles;

	/// <summary>Watches the folders of the shared pages, by folder.</summary>
	private readonly Dictionary<string, FileSystemWatcher> _sharedWatchers = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Holds the shared pages waiting to upload, by file.</summary>
	private readonly HashSet<string> _pendingSync = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Holds the hash of each shared page's last upload, by file, so an unchanged page is not uploaded again.</summary>
	private readonly Dictionary<string, string> _syncedHashes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Holds the timer that uploads the waiting pages, or null while none waits.</summary>
	private Timer? _syncTimer;

	/// <summary>Gets the file the chosen styles are kept in.</summary>
	private string StylesPath => Path.Combine( ReportsPath, "styles.json" );

	/// <summary>Records the style the user chose in a report's ⚙ panel, and updates the page's link when it is shared; call on the UI thread.</summary>
	/// <param name="path">The report's file.</param>
	/// <param name="style">The chosen style.</param>
	internal void RecordStyle( string path, ReportStyle style )
	{
		var styles = ReadStyles();
		var full = Path.GetFullPath( path );
		if ( styles.TryGetValue( full, out var known ) && known == style )
			return;

		styles[full] = style;
		Directory.CreateDirectory( ReportsPath );
		var temporary = StylesPath + ".tmp";
		File.WriteAllText( temporary, JsonSerializer.Serialize( styles, ReportsJson ) );
		File.Move( temporary, StylesPath, overwrite: true );
		ScheduleSync( full );
	}

	/// <summary>Finds the style chosen for a report, or null when none was.</summary>
	private ReportStyle? FindStyle( string path ) => ReadStyles().GetValueOrDefault( Path.GetFullPath( path ) );

	/// <summary>Reads the chosen styles once; empty when the file is missing or does not parse.</summary>
	private Dictionary<string, ReportStyle> ReadStyles()
	{
		if ( _styles is not null )
			return _styles;

		try
		{
			var saved = File.Exists( StylesPath ) ? JsonSerializer.Deserialize<Dictionary<string, ReportStyle>>( File.ReadAllText( StylesPath ), ReportsJson ) : null;
			_styles = new( saved ?? [], StringComparer.OrdinalIgnoreCase );
		}
		catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException )
		{
			_styles = new( StringComparer.OrdinalIgnoreCase );
		}
		return _styles;
	}

	/// <summary>Watches the folder of every shared page while the module runs, and stops watching folders without one.</summary>
	private void UpdateSharedWatch()
	{
		var folders = _moduleContext is null ? [] : ReadShared().Select( page => Path.GetDirectoryName( page.Path )! ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var folder in _sharedWatchers.Keys.Where( folder => !folders.Contains( folder ) ).ToArray() )
		{
			_sharedWatchers[folder].Dispose();
			_sharedWatchers.Remove( folder );
		}
		if ( folders.Count == 0 )
		{
			_syncTimer?.Dispose();
			_syncTimer = null;
			_pendingSync.Clear();
			return;
		}

		foreach ( var folder in folders.Where( folder => !_sharedWatchers.ContainsKey( folder ) && Directory.Exists( folder ) ) )
		{
			var watcher = new FileSystemWatcher( folder )
			{
				IncludeSubdirectories = true,
				NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
			};
			watcher.Changed += ( _, e ) => UpdateFolderChange( folder, e.FullPath );
			watcher.Created += ( _, e ) => UpdateFolderChange( folder, e.FullPath );
			watcher.Renamed += ( _, e ) => UpdateFolderChange( folder, e.FullPath );
			watcher.EnableRaisingEvents = true;
			_sharedWatchers[folder] = watcher;
		}
	}

	/// <summary>Schedules the shared pages of a folder whose file changed; Loom's own lists beside the reports change nothing a page shows.</summary>
	private void UpdateFolderChange( string folder, string changed )
	{
		var name = Path.GetFileName( changed );
		if ( name.StartsWith( "shared.json", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "styles.json", StringComparison.OrdinalIgnoreCase )
			|| name.StartsWith( "reports.json", StringComparison.OrdinalIgnoreCase ) )
			return;

		_moduleContext?.Post( () =>
		{
			foreach ( var page in ReadShared().Where( page => string.Equals( Path.GetDirectoryName( page.Path ), folder, StringComparison.OrdinalIgnoreCase ) ) )
				ScheduleSync( page.Path );
		} );
	}

	/// <summary>Marks a shared page to upload once its changes settle; a page that is not shared is left alone.</summary>
	private void ScheduleSync( string path )
	{
		if ( _moduleContext is not { } context || !ReadShared().Any( page => string.Equals( page.Path, path, StringComparison.OrdinalIgnoreCase ) ) )
			return;

		_pendingSync.Add( path );
		_syncTimer?.Dispose();
		_syncTimer = new Timer( _ => context.Post( () => _ = SyncAsync() ), null, SyncDelay, Timeout.InfiniteTimeSpan );
	}

	/// <summary>Uploads the waiting shared pages of the signed-in account whose packed bytes changed; a page the account no longer has is forgotten.</summary>
	private async Task SyncAsync()
	{
		_syncTimer?.Dispose();
		_syncTimer = null;
		if ( _app?.Services.Get<IArtifactSharing>() is not { Account: { } account } sharing || _moduleContext is not { } context )
			return;

		var paths = _pendingSync.ToArray();
		_pendingSync.Clear();
		foreach ( var page in ReadShared().Where( page => page.Login == account.Login && paths.Contains( page.Path, StringComparer.OrdinalIgnoreCase ) ).ToArray() )
		{
			if ( !File.Exists( page.Path ) || !IsArtifact( page.Path ) )
				continue;

			byte[] html;
			try
			{
				html = PackPage( page.Path );
			}
			catch ( Exception error ) when ( error is IOException or UnauthorizedAccessException )
			{
				// Still being written: the write that finishes it schedules the page again.
				continue;
			}
			var hash = Convert.ToHexString( SHA256.HashData( html ) );
			if ( _syncedHashes.GetValueOrDefault( page.Path ) == hash )
				continue;

			try
			{
				var artifact = await sharing.ReplaceAsync( page.Id, html, context.Lifetime );
				_syncedHashes[page.Path] = hash;
				if ( artifact.Url != page.Url || artifact.Visibility != page.Visibility )
					RecordShared( page.Path, page.Login, artifact );
			}
			catch ( SharingException error ) when ( error.IsMissing )
			{
				RecordShared( page.Path, page.Login, null );
			}
			catch ( Exception error ) when ( error is SharingException or HttpRequestException or TaskCanceledException )
			{
				// Offline or refused: the next change tries again, and Update shared page still works by hand.
			}
		}
	}
}

/// <summary>Describes the style chosen in a report's ⚙ panel: its paper, chart style and type, each null when not chosen.</summary>
/// <param name="Paper">The paper, such as <c>cream</c>.</param>
/// <param name="Chart">The chart style, such as <c>sketch</c>.</param>
/// <param name="Type">The type, such as <c>sans</c>.</param>
internal sealed partial record ReportStyle( string? Paper, string? Chart, string? Type )
{
	/// <summary>Reads a style a report page sent, keeping only plain names.</summary>
	internal static ReportStyle Read( JsonElement style ) => new( ReadName( style, "paper" ), ReadName( style, "chart" ), ReadName( style, "type" ) );

	/// <summary>Sets the style on a page's body, replacing the choices the page was written with.</summary>
	internal string Apply( string html ) => BodyStart().Replace( html, match =>
	{
		var tag = ChoiceAttribute().Replace( match.Value, "" );
		var attributes = string.Concat( new[] { ("paper", Paper), ("chart", Chart), ("type", Type) }
			.Where( choice => choice.Item2 is not null ).Select( choice => $" data-{choice.Item1}=\"{choice.Item2}\"" ) );
		return tag.Insert( "<body".Length, attributes );
	}, 1 );

	/// <summary>Reads one choice when it is a plain name, which is all the panel sets.</summary>
	private static string? ReadName( JsonElement style, string name ) =>
		style.TryGetProperty( name, out var value ) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text && PlainName().IsMatch( text ) ? text : null;

	/// <summary>Finds the body's start tag.</summary>
	[GeneratedRegex( @"<body\b[^>]*>", RegexOptions.IgnoreCase )]
	private static partial Regex BodyStart();

	/// <summary>Finds a choice attribute on the body tag.</summary>
	[GeneratedRegex( @"\s+data-(?:paper|chart|type)\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase )]
	private static partial Regex ChoiceAttribute();

	/// <summary>Matches a plain choice name.</summary>
	[GeneratedRegex( @"^[a-z][a-z0-9-]{0,31}$" )]
	private static partial Regex PlainName();
}
