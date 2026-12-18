using System.Globalization;
using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Account;

/// <summary>The Account tab of Settings: sign in or out with GitHub, the space shared pages use, and the shared pages, each with its link, who can
/// open it, and Delete.</summary>
internal sealed class AccountView : GuardedCell<AccountModule>
{
	/// <summary>Holds the shared pages, or null until they are read.</summary>
	private readonly State<IReadOnlyList<SharedArtifact>?> _artifacts = new( null );

	/// <summary>Holds why the last change to a shared page failed, or empty.</summary>
	private readonly State<string> _error = new( "" );

	/// <summary>Holds the shared page being changed or deleted, or empty.</summary>
	private readonly State<string> _busy = new( "" );

	/// <summary>Stores the account the list was read for, so another account reads it again.</summary>
	private string? _listed;

	/// <summary>Builds the tab for the module's account.</summary>
	protected override Blob BuildView( AccountModule module )
	{
		var theme = Theme.Current;
		if ( module.Service is not { } service )
			return new Text
			{
				Content = "This build of Loom has no account service, so it cannot share pages as links. Loom's releases have one.",
				Color = theme.Muted,
				TextWrap = TextWrap.Wrap,
			};

		var children = new List<Blob>();
		if ( service.Account is { } account )
			BuildSignedIn( theme, service, account, children );
		else
		{
			children.Add( new Text
			{
				Key = "about",
				Content = "Sign in with GitHub to share reports and other pages Loom made as links. Accounts are open to people approved on Loom's waitlist.",
				Color = theme.Muted,
				TextWrap = TextWrap.Wrap,
			} );
			children.Add( new Row
			{
				Key = "sign-in",
				Gap = theme.Spacing,
				Children = service.IsSigningIn
					? [theme.BuildButton( "Cancel", service.CancelSignIn )]
					: [theme.BuildButton( "Sign in with GitHub", service.SignIn )],
			} );
		}
		if ( service.Status.Length > 0 )
			children.Add( new Text { Key = "status", Content = service.Status, Color = theme.Muted, Selectable = true, TextWrap = TextWrap.Wrap } );

		return new Container { Gap = theme.Spacing, Children = children };
	}

	/// <summary>Adds the account's name, Sign out, its space and its shared pages.</summary>
	private void BuildSignedIn( Theme theme, AccountService service, SharingAccount account, List<Blob> children )
	{
		if ( _listed != account.Login )
		{
			_listed = account.Login;
			_artifacts.Value = null;
			_ = ReadArtifactsAsync( service );
		}

		children.Add( new Row
		{
			Key = "account",
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing,
			Children =
			[
				new Text
				{
					Content = account.Name is { Length: > 0 } name ? $"Signed in as {name} (@{account.Login})" : $"Signed in as @{account.Login}",
					FlexGrow = 1,
					FlexShrink = 1,
					MinWidth = 0,
					TextWrap = TextWrap.Wrap,
				},
				theme.BuildButton( "Sign out", () => _ = service.SignOutAsync() ),
			],
		} );
		if ( service.Usage is { } usage )
			children.Add( new Text
			{
				Key = "usage",
				Content = $"Shared pages use {FormatSize( usage.Bytes )} of {FormatSize( usage.Quota )}. One page can be up to {FormatSize( usage.MaxArtifact )}.",
				Color = theme.Muted,
				TextWrap = TextWrap.Wrap,
			} );

		var artifacts = _artifacts.Value;
		if ( artifacts is null )
			children.Add( new Text { Key = "loading", Content = "Reading your shared pages\u2026", Color = theme.Muted } );
		else if ( artifacts.Count == 0 )
			children.Add( new Text { Key = "none", Content = "No shared pages yet. Share a report with the Share button above it.", Color = theme.Muted, TextWrap = TextWrap.Wrap } );
		else
			foreach ( var artifact in artifacts )
				children.Add( BuildArtifact( theme, service, artifact ) );

		if ( _error.Value.Length > 0 )
			children.Add( new Text { Key = "error", Content = _error.Value, Color = theme.Error, Selectable = true, TextWrap = TextWrap.Wrap } );
	}

	/// <summary>Builds one shared page's row: its title, who can open it and when it was shared, then Copy link, the other visibility, and Delete.</summary>
	private Row BuildArtifact( Theme theme, AccountService service, SharedArtifact artifact )
	{
		var isBusy = _busy.Value == artifact.Id;
		var isPrivate = artifact.Visibility == ArtifactVisibility.Private;
		return new Row
		{
			Key = "artifact:" + artifact.Id,
			AlignItems = AlignItems.Center,
			Gap = theme.Spacing,
			Children =
			[
				new Container
				{
					FlexGrow = 1,
					FlexShrink = 1,
					MinWidth = 0,
					Children =
					[
						new Text { Content = artifact.Title, TextWrap = TextWrap.Wrap },
						new Text
						{
							Content = $"{(isPrivate ? "Only you" : "Anyone with the link")} · {FormatSize( artifact.Bytes )} · {artifact.Created.ToLocalTime().ToString( "g", CultureInfo.CurrentCulture )}",
							Color = theme.Muted,
							TextWrap = TextWrap.Wrap,
						},
						new Text { Content = artifact.Url.AbsoluteUri, Color = theme.Muted, Selectable = true, TextWrap = TextWrap.Wrap },
					],
				},
				theme.BuildButton( "Copy link", () => _ = service.App?.Window?.Clipboard.WriteTextAsync( artifact.Url.AbsoluteUri ) ),
				theme.BuildButton( isPrivate ? "Make public" : "Make private", () => Change( service, artifact.Id, async () =>
				{
					var changed = await service.SetVisibilityAsync( artifact.Id, isPrivate ? ArtifactVisibility.Public : ArtifactVisibility.Private ).ConfigureAwait( false );
					return list => [.. list.Select( item => item.Id == changed.Id ? changed : item )];
				} ), !isBusy ),
				theme.BuildButton( "Delete", () => Change( service, artifact.Id, async () =>
				{
					await service.DeleteAsync( artifact.Id ).ConfigureAwait( false );
					return list => [.. list.Where( item => item.Id != artifact.Id )];
				} ), !isBusy ),
			],
		};
	}

	/// <summary>Runs one change to a shared page in the background, then applies it to the list, or shows why it failed.</summary>
	private void Change( AccountService service, string id, Func<Task<Func<IReadOnlyList<SharedArtifact>, IReadOnlyList<SharedArtifact>>>> change )
	{
		if ( _busy.Value.Length > 0 )
			return;

		_busy.Value = id;
		_error.Value = "";
		_ = Task.Run( async () =>
		{
			try
			{
				var apply = await change().ConfigureAwait( false );
				service.Post( () =>
				{
					_busy.Value = "";
					if ( _artifacts.Value is { } list )
						_artifacts.Value = apply( list );
				} );
			}
			catch ( Exception error ) when ( error is SharingException or HttpRequestException or TaskCanceledException )
			{
				service.Post( () =>
				{
					_busy.Value = "";
					_error.Value = error.Message;
				} );
			}
		} );
	}

	/// <summary>Reads the shared pages in the background.</summary>
	private async Task ReadArtifactsAsync( AccountService service )
	{
		try
		{
			var artifacts = await service.ListAsync( CancellationToken.None ).ConfigureAwait( false );
			service.Post( () => _artifacts.Value = artifacts );
		}
		catch ( Exception error ) when ( error is SharingException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
			or KeyNotFoundException or InvalidOperationException )
		{
			service.Post( () =>
			{
				_artifacts.Value = [];
				_error.Value = $"Could not read your shared pages: {error.Message}";
			} );
		}
	}

	/// <summary>Formats a size in kilobytes or megabytes.</summary>
	private static string FormatSize( long bytes ) => bytes < 1024 * 1024
		? $"{Math.Max( 1, bytes / 1024 )} KB"
		: string.Create( CultureInfo.CurrentCulture, $"{bytes / (1024.0 * 1024):0.#} MB" );
}
