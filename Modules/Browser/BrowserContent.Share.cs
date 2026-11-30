using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Goo;
using Lokn.Core;
using Microsoft.Web.WebView2.Core;

namespace Lokn.Modules.Browser;

/// <summary>Holds the Share button a page made by Loom shows in the address bar, such as a report: it saves the page as a PDF in Downloads and shows it
/// in Explorer, copies the whole page as an image, and, with a Loom account (<see cref="IArtifactSharing"/>), shares it as a link.</summary>
internal sealed partial class BrowserContent
{
	/// <summary>Defines the largest image, in pixels, a page is copied as at twice its size; a longer page is copied at its own size.</summary>
	private const long SharpImageLimit = 24_000_000;

	/// <summary>Defines how long the Share button shows how an export went, in milliseconds.</summary>
	private const int ShareStatusTime = 2500;

	/// <summary>Defines the Share menu's width, in logical pixels.</summary>
	private const int ShareMenuWidth = 200;

	/// <summary>Defines the Share menu's width when it shows a shared page's link, in logical pixels, so the whole link fits.</summary>
	private const int LinkMenuWidth = 340;

	/// <summary>Retains the Share button the menu opens under.</summary>
	private readonly ElementHandle _shareButton = new();

	/// <summary>Tracks whether the Share menu is open.</summary>
	private readonly State<bool> _isShareOpen = new( false );

	/// <summary>Tracks how the latest export went, shown on the Share button for a moment, or an empty string.</summary>
	private readonly State<string> _shareStatus = new( "" );

	/// <summary>Counts exports, so only the latest clears the status it showed.</summary>
	private int _shareCount;

	/// <summary>Builds the Share button and, while it is open, its menu: Export as PDF, Copy as image, and the link items of a page file.</summary>
	private Button BuildShare( Theme theme, BrowserTab tab )
	{
		var status = _shareStatus.Value;
		var button = BuildButton( theme, status.Length > 0 ? "\uE73E" : "\uE72D", status.Length > 0 ? status : "Share", tab.Controller is not null,
			() => UpdateShareMenu( !_isShareOpen.Value ) );
		button.Handle = _shareButton;
		if ( !_isShareOpen.Value )
			return button;

		List<MenuEntry> entries =
		[
			new MenuAction( "Export as PDF", () => _context.Run( () => Share( tab, ExportPdfAsync ) ) ),
			new MenuAction( "Copy as image", () => _context.Run( () => Share( tab, CopyImageAsync ) ) ),
			.. BuildLinkEntries( tab ),
		];
		button.Children =
		[
			.. button.Children,
			Cell.Mount<ContextMenuInput, ContextMenu>( "share", new( _shareButton, "Share", entries, () => _context.Run( () => UpdateShareMenu( false ) ) )
			{
				Width = entries.Any( entry => entry is MenuNote ) ? LinkMenuWidth : ShareMenuWidth,
			} ),
		];
		return button;
	}

	/// <summary>Builds the link items of a page file when Loom has an account service: Sign in to share; or share it for anyone with the link or only
	/// the user; or, once shared, copy the link, upload the page again, change who can open it, and stop sharing.</summary>
	private List<MenuEntry> BuildLinkEntries( BrowserTab tab )
	{
		if ( _context.App.Services.Get<IArtifactSharing>() is not { } sharing || !Uri.TryCreate( tab.Source, UriKind.Absolute, out var source ) || !source.IsFile )
			return [];

		var path = source.LocalPath;
		var title = tab.LoomName ?? tab.Title;
		if ( sharing.Account is not { } account )
			return [new MenuSeparator(), new MenuAction( "Sign in to share a link\u2026", () => _context.Run( () =>
			{
				UpdateShareMenu( false );
				sharing.SignIn();
			} ) )];

		var login = account.Login;
		if ( _module.FindShared( path, login ) is not { } shared )
		{
			// Only a chat's artifacts are shared, so a link is not free hosting for any page.
			if ( !_module.IsArtifact( path ) )
				return [];

			return
			[
				new MenuSeparator(),
				new MenuAction( "Share link: anyone with it", () => ShareLink( tab, async () =>
					CopyLink( path, login, await sharing.ShareAsync( title, await _module.PackForShareAsync( path ), ArtifactVisibility.Public ) ) ) ),
				new MenuAction( "Share link: only me", () => ShareLink( tab, async () =>
					CopyLink( path, login, await sharing.ShareAsync( title, await _module.PackForShareAsync( path ), ArtifactVisibility.Private ) ) ) ),
			];
		}

		var isPrivate = shared.Visibility == ArtifactVisibility.Private;
		return
		[
			new MenuSeparator(),
			new MenuNote( isPrivate ? $"Only you: {shared.Url.AbsoluteUri}" : shared.Url.AbsoluteUri ),
			new MenuAction( isPrivate ? "Copy link (only you)" : "Copy link", () => ShareLink( tab, () =>
				Task.FromResult( CopyText( shared.Url.AbsoluteUri, "Link copied" ) ) ) ),
			new MenuAction( "Update shared page", () => ShareLink( tab, async () =>
				CopyLink( path, login, await ChangeShared( path, login, async () => await sharing.ReplaceAsync( shared.Id, await _module.PackForShareAsync( path ) ) ) ) ) ),
			new MenuAction( isPrivate ? "Make link public" : "Make link private", () => ShareLink( tab, async () =>
				CopyLink( path, login, await ChangeShared( path, login, () => sharing.SetVisibilityAsync( shared.Id,
					isPrivate ? ArtifactVisibility.Public : ArtifactVisibility.Private ) ) ) ) ),
			new MenuAction( "Stop sharing", () => ShareLink( tab, async () =>
			{
				try
				{
					await sharing.DeleteAsync( shared.Id );
				}
				catch ( SharingException error ) when ( error.IsMissing )
				{
					// Deleted already, such as on another PC: forgetting it here is all that is left.
				}
				_context.Run( () => _module.RecordShared( path, login, null ) );
				return "Stopped sharing";
			} ) ),
		];
	}

	/// <summary>Runs one link action of the Share menu, showing how it went on the Share button.</summary>
	private void ShareLink( BrowserTab tab, Func<Task<string>> action ) => _context.Run( () => Share( tab, ( _, _ ) => action(), "Could not share" ) );

	/// <summary>Records a page's shared artifact, copies its link, and opens the Share menu again, so the user sees the link.</summary>
	private string CopyLink( string path, string login, SharedArtifact artifact )
	{
		_context.Run( () =>
		{
			_module.RecordShared( path, login, artifact );
			UpdateShareMenu( true );
		} );
		return CopyText( artifact.Url.AbsoluteUri, artifact.Visibility == ArtifactVisibility.Private ? "Link copied (only you)" : "Link copied" );
	}

	/// <summary>Copies text and returns the status to show, or why it could not.</summary>
	private string CopyText( string text, string status )
	{
		if ( _context.App.Window?.Clipboard is not { } clipboard )
			return "Could not copy: no clipboard";

		_context.Run( () => clipboard.WriteText( text ) );
		return status;
	}

	/// <summary>Runs a change to a shared page; when the account no longer has it, such as after it was deleted on another PC, forgets it here too.</summary>
	private async Task<SharedArtifact> ChangeShared( string path, string login, Func<Task<SharedArtifact>> change )
	{
		try
		{
			return await change();
		}
		catch ( SharingException error ) when ( error.IsMissing )
		{
			_context.Run( () => _module.RecordShared( path, login, null ) );
			throw new SharingException( "This page is no longer shared. Share it again." );
		}
	}

	/// <summary>Opens or closes the Share menu, hiding the pages meanwhile, since a native page would cover it.</summary>
	private void UpdateShareMenu( bool isOpen )
	{
		if ( _isShareOpen.Value == isOpen )
			return;

		_isShareOpen.Value = isOpen;
		CoverPages( isOpen );
		ApplyPlacements();
	}

	/// <summary>Closes the menu and runs one export of the tab's page, then shows how it went on the Share button for a moment.</summary>
	/// <param name="tab">The tab whose page is exported.</param>
	/// <param name="export">Exports the page and returns the status to show.</param>
	/// <param name="failure">Starts the status shown when the export fails.</param>
	private async void Share( BrowserTab tab, Func<CoreWebView2, string, Task<string>> export, string failure = "Could not export" )
	{
		UpdateShareMenu( false );
		if ( tab.Controller?.CoreWebView2 is not { } web )
			return;

		var count = ++_shareCount;
		string status;
		try
		{
			status = await export( web, tab.LoomName ?? tab.Title );
		}
		catch ( Exception error ) when ( error is COMException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or FormatException
			or SharingException or HttpRequestException or TaskCanceledException )
		{
			status = $"{failure}: {error.Message}";
		}

		_context.Run( () => _shareStatus.Value = status );
		await Task.Delay( ShareStatusTime );
		_context.Run( () =>
		{
			if ( count == _shareCount )
				_shareStatus.Value = "";
		} );
	}

	/// <summary>Saves the page as a PDF in Downloads, with its backgrounds and without the browser's header and footer, and shows it in Explorer.</summary>
	private static async Task<string> ExportPdfAsync( CoreWebView2 web, string name )
	{
		var path = ComputeExportPath( ReadDownloadsPath(), name, ".pdf" );
		var settings = web.Environment.CreatePrintSettings();
		settings.ShouldPrintBackgrounds = true;
		settings.ShouldPrintHeaderAndFooter = false;
		// Use standard print margins (0.5 inches) so content is not cut off and page breaks work properly.
		const double margin = 0.5;
		settings.MarginTop = margin;
		settings.MarginBottom = margin;
		settings.MarginLeft = margin;
		settings.MarginRight = margin;
		if ( !await web.PrintToPdfAsync( path, settings ) )
			return "Could not save the PDF";

		Process.Start( new ProcessStartInfo( "explorer.exe", $"/select,\"{path}\"" ) { UseShellExecute = true } );
		return "Saved to Downloads";
	}

	/// <summary>Copies the whole page as a PNG image, sharp at twice its size unless it is very long, without Loom's own controls on it; the image is
	/// also kept in Loom's temporary folder, so apps that paste files get it too.</summary>
	private async Task<string> CopyImageAsync( CoreWebView2 web, string name )
	{
		if ( _context.App.Window?.Clipboard is not { } clipboard )
			return "Could not copy: no clipboard";

		using var metrics = JsonDocument.Parse( await web.CallDevToolsProtocolMethodAsync( "Page.getLayoutMetrics", "{}" ) );
		var size = metrics.RootElement.GetProperty( "cssContentSize" );
		var width = Math.Ceiling( size.GetProperty( "width" ).GetDouble() );
		var height = Math.Ceiling( size.GetProperty( "height" ).GetDouble() );
		var scale = width * height * 4 <= SharpImageLimit ? 2 : 1;
		string shot;
		await web.ExecuteScriptAsync( "document.documentElement.classList.add( 'loom-capturing' )" );
		try
		{
			shot = await web.CallDevToolsProtocolMethodAsync( "Page.captureScreenshot", JsonSerializer.Serialize( new
			{
				format = "png",
				captureBeyondViewport = true,
				clip = new { x = 0, y = 0, width, height, scale },
			} ) );
		}
		finally
		{
			await web.ExecuteScriptAsync( "document.documentElement.classList.remove( 'loom-capturing' )" );
		}

		using var result = JsonDocument.Parse( shot );
		var bytes = Convert.FromBase64String( result.RootElement.GetProperty( "data" ).GetString() ?? "" );
		var folder = Path.Combine( LoknPaths.TempRoot, "exports" );
		Directory.CreateDirectory( folder );
		var path = ComputeExportPath( folder, name, ".png" );
		await File.WriteAllBytesAsync( path, bytes );
		var written = await clipboard.WriteAsync( new TransferData( [new TransferRepresentation( "image/png", bytes )], [new Uri( path )] ), ClipboardIntent.Copy,
			_context.Lifetime );
		return written.Status == DataTransferStatus.Success ? "Copied as image" : $"Could not copy: {written.Error}";
	}

	/// <summary>Computes a file path in a folder named after the page, adding a number when that name is taken.</summary>
	private static string ComputeExportPath( string folder, string name, string extension )
	{
		var invalid = Path.GetInvalidFileNameChars();
		var safe = new string( [.. name.Select( letter => invalid.Contains( letter ) ? '-' : letter )] ).Trim().TrimEnd( '.' );
		if ( safe.Length == 0 )
			safe = "Loom page";

		var path = Path.Combine( folder, safe + extension );
		for ( var copy = 2; File.Exists( path ); copy++ )
			path = Path.Combine( folder, $"{safe} ({copy}){extension}" );
		return path;
	}

	/// <summary>Reads the user's Downloads folder, wherever they moved it.</summary>
	private static string ReadDownloadsPath()
	{
		var downloads = new Guid( "374DE290-123F-4565-9164-39C4925E467B" );
		if ( SHGetKnownFolderPath( downloads, 0, 0, out var path ) == 0 )
			return path;

		var fallback = Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.UserProfile ), "Downloads" );
		Directory.CreateDirectory( fallback );
		return fallback;
	}

	/// <summary>Reads the path of a known folder, such as Downloads.</summary>
	[LibraryImport( "shell32.dll", StringMarshalling = StringMarshalling.Utf16 )]
	private static partial int SHGetKnownFolderPath( in Guid id, uint flags, nint token, out string path );
}
