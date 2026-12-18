using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Account;

/// <summary>Talks to Loom's account service: signs in with GitHub through the user's browser, keeps the account, and uploads, changes and deletes the
/// user's shared artifacts.</summary>
/// <remarks>Uploads go straight to storage through a short-lived address the service signs, so a page never passes through the service itself.</remarks>
internal sealed class AccountService : IArtifactSharing
{
	/// <summary>Defines how long a sign-in waits for the browser to come back.</summary>
	private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes( 5 );

	/// <summary>Defines the camel-case names the service's JSON uses.</summary>
	private static readonly JsonSerializerOptions Json = new( JsonSerializerDefaults.Web );

	/// <summary>Stores the service's address, ending with a slash.</summary>
	private readonly Uri _service;

	/// <summary>Sends the requests.</summary>
	private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes( 5 ) };

	/// <summary>Tracks the signed-in account.</summary>
	private readonly State<SharingAccount?> _account = new( null );

	/// <summary>Tracks the space the account uses, once the service told it.</summary>
	private readonly State<AccountUsage?> _usage = new( null );

	/// <summary>Tracks what a sign-in or a check is doing or why it failed, or empty.</summary>
	private readonly State<string> _status = new( "" );

	/// <summary>Tracks whether a sign-in waits for the browser.</summary>
	private readonly State<bool> _isSigningIn = new( false );

	/// <summary>Tracks the account's GitHub picture once loaded.</summary>
	private readonly State<ImageSource?> _avatar = new( null );

	/// <summary>Stores the address of the picture shown or loading, so a new address loads again.</summary>
	private Uri? _avatarUrl;

	/// <summary>Stores the module's context while it runs.</summary>
	private ModuleContext? _context;

	/// <summary>Stores the token, read and written on the UI thread and read by requests.</summary>
	private volatile string? _token;

	/// <summary>Stops the sign-in that waits for the browser, or null.</summary>
	private CancellationTokenSource? _signIn;

	/// <summary>Creates the service for an address.</summary>
	/// <param name="service">The service's address, ending with a slash.</param>
	internal AccountService( Uri service )
	{
		_service = service;
		_http.DefaultRequestHeaders.UserAgent.Add( new ProductInfoHeaderValue( "Loom", typeof( AccountService ).Assembly.GetName().Version?.ToString() ?? "0" ) );
	}

	/// <summary>Gets the signed-in account, or null.</summary>
	public SharingAccount? Account => _account.Value;

	/// <summary>Gets the space the account uses, or null until the service told it.</summary>
	internal AccountUsage? Usage => _usage.Value;

	/// <summary>Gets what a sign-in or a check is doing or why it failed, or empty.</summary>
	internal string Status => _status.Value;

	/// <summary>Gets whether a sign-in waits for the browser.</summary>
	internal bool IsSigningIn => _isSigningIn.Value;

	/// <summary>Gets the account's GitHub picture, or null until it loaded or when the account has none.</summary>
	internal ImageSource? Avatar => _avatar.Value;

	/// <summary>Restores the kept account at once and checks it with the service in the background.</summary>
	internal void Start( ModuleContext context )
	{
		_context = context;
		try
		{
			_token = AccountTokens.Read();
		}
		catch ( IOException error )
		{
			_status.Value = error.Message;
		}
		if ( _token is null )
			return;

		ShowAccount( AccountCache.Read() );
		_ = RefreshAsync( context.Lifetime );
	}

	/// <summary>Stops a sign-in that waits for the browser.</summary>
	internal void Stop()
	{
		_signIn?.Cancel();
		_signIn?.Dispose();
		_signIn = null;
		_context = null;
	}

	/// <summary>Gets the application while the module runs, or null.</summary>
	internal LoknApplication? App => _context?.App;

	/// <summary>Posts work to the UI thread while the module runs.</summary>
	internal void Post( Action action ) => _context?.Post( action );

	/// <summary>Starts signing in in the user's browser; a sign-in already waiting is dropped.</summary>
	public void SignIn()
	{
		if ( _context is not { } context )
			return;

		_signIn?.Cancel();
		_signIn?.Dispose();
		var signIn = CancellationTokenSource.CreateLinkedTokenSource( context.Lifetime );
		signIn.CancelAfter( SignInTimeout );
		_signIn = signIn;
		_isSigningIn.Value = true;
		_status.Value = "Finish signing in with GitHub in your browser.";
		_ = SignInAsync( context, signIn );
	}

	/// <summary>Stops the sign-in that waits for the browser.</summary>
	internal void CancelSignIn()
	{
		_signIn?.Cancel();
		_isSigningIn.Value = false;
		_status.Value = "";
	}

	/// <summary>Signs out: the service forgets this PC's token, and Loom forgets the account.</summary>
	internal async Task SignOutAsync()
	{
		if ( _token is null )
			return;

		try
		{
			using var response = await SendAsync( HttpMethod.Post, "api/desktop/sign-out", null, CancellationToken.None ).ConfigureAwait( false );
		}
		catch ( Exception error ) when ( error is HttpRequestException or SharingException or TaskCanceledException )
		{
			// Offline or already revoked: the token is forgotten here either way, and the account's web page lists the device until removed there.
		}
		_context?.Post( Forget );
	}

	/// <summary>Uploads a page as a new shared artifact.</summary>
	public async Task<SharedArtifact> ShareAsync( string title, ReadOnlyMemory<byte> html, ArtifactVisibility visibility, CancellationToken cancellationToken = default )
	{
		using var created = await ReadAsync( HttpMethod.Post, "api/artifacts",
			new { title, bytes = html.Length, visibility = ComputeName( visibility ) }, cancellationToken ).ConfigureAwait( false );
		var id = created.RootElement.GetProperty( "artifact" ).GetProperty( "id" ).GetString() ?? throw new SharingException( "Loom's service gave no id." );
		return await UploadAsync( id, created.RootElement.GetProperty( "upload" ), html, cancellationToken ).ConfigureAwait( false );
	}

	/// <summary>Replaces a shared artifact's page, keeping its link.</summary>
	public async Task<SharedArtifact> ReplaceAsync( string id, ReadOnlyMemory<byte> html, CancellationToken cancellationToken = default )
	{
		using var replaced = await ReadAsync( HttpMethod.Post, $"api/artifacts/{Uri.EscapeDataString( id )}/replace", new { bytes = html.Length }, cancellationToken )
			.ConfigureAwait( false );
		return await UploadAsync( id, replaced.RootElement.GetProperty( "upload" ), html, cancellationToken ).ConfigureAwait( false );
	}

	/// <summary>Changes who can open a shared artifact's link.</summary>
	public async Task<SharedArtifact> SetVisibilityAsync( string id, ArtifactVisibility visibility, CancellationToken cancellationToken = default )
	{
		using var changed = await ReadAsync( HttpMethod.Patch, $"api/artifacts/{Uri.EscapeDataString( id )}", new { visibility = ComputeName( visibility ) },
			cancellationToken ).ConfigureAwait( false );
		return ReadArtifact( changed.RootElement.GetProperty( "artifact" ) );
	}

	/// <summary>Deletes a shared artifact.</summary>
	public async Task DeleteAsync( string id, CancellationToken cancellationToken = default )
	{
		using var response = await SendAsync( HttpMethod.Delete, $"api/artifacts/{Uri.EscapeDataString( id )}", null, cancellationToken ).ConfigureAwait( false );
		_ = RefreshAsync( CancellationToken.None );
	}

	/// <summary>Lists the account's shared artifacts, newest first.</summary>
	internal async Task<IReadOnlyList<SharedArtifact>> ListAsync( CancellationToken cancellationToken )
	{
		using var listed = await ReadAsync( HttpMethod.Get, "api/artifacts", null, cancellationToken ).ConfigureAwait( false );
		return [.. listed.RootElement.GetProperty( "artifacts" ).EnumerateArray().Select( ReadArtifact )];
	}

	/// <summary>Reads the account and its space from the service, forgetting the account when the service no longer knows the token.</summary>
	internal async Task RefreshAsync( CancellationToken cancellationToken )
	{
		try
		{
			using var me = await ReadAsync( HttpMethod.Get, "api/me", null, cancellationToken ).ConfigureAwait( false );
			var account = ReadAccount( me.RootElement.GetProperty( "user" ) );
			var usage = me.RootElement.GetProperty( "usage" );
			var used = new AccountUsage( usage.GetProperty( "bytes" ).GetInt64(), usage.GetProperty( "quota" ).GetInt64(), usage.GetProperty( "maxArtifact" ).GetInt64() );
			AccountCache.Write( account );
			_context?.Post( () =>
			{
				ShowAccount( account );
				_usage.Value = used;
				_status.Value = "";
			} );
		}
		catch ( Exception error ) when ( error is HttpRequestException or SharingException or TaskCanceledException or JsonException or KeyNotFoundException
			or InvalidOperationException or IOException )
		{
			// The kept account still shows offline; the next share tells what went wrong.
			if ( error is SharingException )
				_context?.Post( () => _status.Value = error.Message );
		}
	}

	/// <summary>Opens the sign-in page, waits for the browser to come back with a code, and trades it for a token.</summary>
	private async Task SignInAsync( ModuleContext context, CancellationTokenSource signIn )
	{
		var cancellationToken = signIn.Token;
		try
		{
			var verifier = ComputeBase64Url( RandomNumberGenerator.GetBytes( 32 ) );
			var state = ComputeBase64Url( RandomNumberGenerator.GetBytes( 16 ) );
			using var callback = new SignInCallback();
			var query = string.Create( CultureInfo.InvariantCulture,
				$"desktop/sign-in?state={state}&challenge={ComputeChallenge( verifier )}&device={Uri.EscapeDataString( Environment.MachineName )}&port={callback.Port}" );
			Process.Start( new ProcessStartInfo( new Uri( _service, query ).AbsoluteUri ) { UseShellExecute = true } )?.Dispose();

			var code = await callback.WaitAsync( state, cancellationToken ).ConfigureAwait( false );
			using var request = new HttpRequestMessage( HttpMethod.Post, new Uri( _service, "api/desktop/token" ) )
			{
				Content = JsonContent.Create( new { code, verifier }, options: Json ),
			};
			using var response = await _http.SendAsync( request, cancellationToken ).ConfigureAwait( false );
			using var answer = await ReadAnswerAsync( response, cancellationToken ).ConfigureAwait( false );
			var token = answer.RootElement.GetProperty( "token" ).GetString() ?? throw new SharingException( "Loom's service gave no token." );
			var account = ReadAccount( answer.RootElement.GetProperty( "user" ) );
			AccountTokens.Write( token );
			AccountCache.Write( account );
			context.Post( () =>
			{
				if ( _signIn != signIn )
					return;

				_token = token;
				ShowAccount( account );
				_isSigningIn.Value = false;
				_status.Value = "";
			} );
			await RefreshAsync( context.Lifetime ).ConfigureAwait( false );
		}
		catch ( OperationCanceledException ) when ( !context.Lifetime.IsCancellationRequested )
		{
			context.Post( () => EndSignIn( signIn, signIn.IsCancellationRequested && _signIn == signIn && _isSigningIn.Value ? "Signing in took too long. Try again." : "" ) );
		}
		catch ( Exception error ) when ( error is HttpRequestException or SharingException or IOException or JsonException or KeyNotFoundException
			or InvalidOperationException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException )
		{
			context.Post( () => EndSignIn( signIn, $"Could not sign in: {error.Message}" ) );
		}
	}

	/// <summary>Ends a sign-in that did not finish, showing why, unless another sign-in started since.</summary>
	private void EndSignIn( CancellationTokenSource signIn, string status )
	{
		if ( _signIn != signIn )
			return;

		_isSigningIn.Value = false;
		_status.Value = status;
	}

	/// <summary>Uploads a page to the address the service signed, then tells the service it is there.</summary>
	private async Task<SharedArtifact> UploadAsync( string id, JsonElement upload, ReadOnlyMemory<byte> html, CancellationToken cancellationToken )
	{
		using var request = new HttpRequestMessage( HttpMethod.Put, new Uri( upload.GetProperty( "url" ).GetString() ?? "" ) )
		{
			Content = new ReadOnlyMemoryContent( html ),
		};
		if ( upload.TryGetProperty( "headers", out var headers ) )
			foreach ( var header in headers.EnumerateObject() )
			{
				var value = header.Value.GetString() ?? "";
				if ( header.Name.Equals( "content-type", StringComparison.OrdinalIgnoreCase ) )
					request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse( value );
				else if ( header.Name.Equals( "content-length", StringComparison.OrdinalIgnoreCase ) )
					request.Content.Headers.ContentLength = long.Parse( value, CultureInfo.InvariantCulture );
				else
					request.Headers.TryAddWithoutValidation( header.Name, value );
			}

		using ( var response = await _http.SendAsync( request, cancellationToken ).ConfigureAwait( false ) )
			if ( !response.IsSuccessStatusCode )
				throw new SharingException( $"Could not upload the page ({(int)response.StatusCode})." );

		using var completed = await ReadAsync( HttpMethod.Post, $"api/artifacts/{Uri.EscapeDataString( id )}/complete", null, cancellationToken ).ConfigureAwait( false );
		_ = RefreshAsync( CancellationToken.None );
		return ReadArtifact( completed.RootElement.GetProperty( "artifact" ) );
	}

	/// <summary>Sends one request to the service and parses its JSON answer.</summary>
	private async Task<JsonDocument> ReadAsync( HttpMethod method, string path, object? body, CancellationToken cancellationToken )
	{
		using var response = await SendAsync( method, path, body, cancellationToken ).ConfigureAwait( false );
		return await ReadAnswerAsync( response, cancellationToken ).ConfigureAwait( false );
	}

	/// <summary>Sends one signed-in request to the service; an answer that the token is no longer valid signs the user out.</summary>
	/// <exception cref="SharingException">The user is signed out, or the service refused the request.</exception>
	private async Task<HttpResponseMessage> SendAsync( HttpMethod method, string path, object? body, CancellationToken cancellationToken )
	{
		var token = _token ?? throw new SharingException( "Sign in to your Loom account first: Settings › Account." );
		using var request = new HttpRequestMessage( method, new Uri( _service, path ) );
		request.Headers.Authorization = new AuthenticationHeaderValue( "Bearer", token );
		if ( body is not null )
			request.Content = JsonContent.Create( body, options: Json );
		var response = await _http.SendAsync( request, cancellationToken ).ConfigureAwait( false );
		if ( response.StatusCode == HttpStatusCode.Unauthorized )
		{
			response.Dispose();
			_context?.Post( () =>
			{
				if ( _token == token )
					Forget();
			} );
			throw new SharingException( "Your Loom sign-in ended. Sign in again in Settings › Account." );
		}
		if ( response.IsSuccessStatusCode )
			return response;

		using ( response )
			throw new SharingException( await ReadErrorAsync( response, cancellationToken ).ConfigureAwait( false ), response.StatusCode == HttpStatusCode.NotFound );
	}

	/// <summary>Parses a successful answer, or throws the service's message for a failed one.</summary>
	private static async Task<JsonDocument> ReadAnswerAsync( HttpResponseMessage response, CancellationToken cancellationToken )
	{
		if ( !response.IsSuccessStatusCode )
			throw new SharingException( await ReadErrorAsync( response, cancellationToken ).ConfigureAwait( false ) );

		await using var stream = await response.Content.ReadAsStreamAsync( cancellationToken ).ConfigureAwait( false );
		return await JsonDocument.ParseAsync( stream, cancellationToken: cancellationToken ).ConfigureAwait( false );
	}

	/// <summary>Reads the message of a failed answer, else describes its status.</summary>
	private static async Task<string> ReadErrorAsync( HttpResponseMessage response, CancellationToken cancellationToken )
	{
		try
		{
			using var error = JsonDocument.Parse( await response.Content.ReadAsStringAsync( cancellationToken ).ConfigureAwait( false ) );
			if ( error.RootElement.TryGetProperty( "message", out var message ) && message.GetString() is { Length: > 0 } text )
				return text;
		}
		catch ( JsonException )
		{
		}
		return response.StatusCode == HttpStatusCode.Forbidden
			? "Your Loom account is not approved yet."
			: $"Loom's service answered {(int)response.StatusCode} {response.ReasonPhrase}.";
	}

	/// <summary>Forgets the token and the account.</summary>
	private void Forget()
	{
		_token = null;
		ShowAccount( null );
		_usage.Value = null;
		try
		{
			AccountTokens.Delete();
			AccountCache.Delete();
			AccountAvatar.Delete();
		}
		catch ( IOException error )
		{
			_status.Value = error.Message;
		}
	}

	/// <summary>Shows an account, or none, and loads its picture when its address changed; call on the UI thread.</summary>
	private void ShowAccount( SharingAccount? account )
	{
		_account.Value = account;
		if ( account is null )
		{
			_avatarUrl = null;
			_avatar.Value = null;
			return;
		}
		if ( _avatarUrl == account.Avatar )
			return;

		_avatarUrl = account.Avatar;
		_ = LoadAvatarAsync( account.Avatar );
	}

	/// <summary>Reads the account's picture from the disk or GitHub in the background, then shows it unless another account shows by then.</summary>
	private async Task LoadAvatarAsync( Uri url )
	{
		var bytes = await AccountAvatar.ReadAsync( _http, url, _context?.Lifetime ?? CancellationToken.None ).ConfigureAwait( false );
		if ( bytes is null )
			return;

		_context?.Post( () =>
		{
			if ( _avatarUrl != url )
				return;

			try
			{
				_avatar.Value = ImageSource.FromBytes( bytes );
			}
			catch ( Exception error ) when ( error is FormatException or InvalidOperationException or ArgumentException or NotSupportedException )
			{
				// A picture Goo cannot decode leaves the initial in its place.
			}
		} );
	}

	/// <summary>Reads an account the service described.</summary>
	private static SharingAccount ReadAccount( JsonElement user ) => new(
		user.GetProperty( "login" ).GetString() ?? "",
		user.TryGetProperty( "name", out var name ) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
		new Uri( user.GetProperty( "avatar" ).GetString() ?? "" ) );

	/// <summary>Reads an artifact the service described.</summary>
	private static SharedArtifact ReadArtifact( JsonElement artifact ) => new(
		artifact.GetProperty( "id" ).GetString() ?? "",
		artifact.GetProperty( "title" ).GetString() ?? "",
		artifact.GetProperty( "bytes" ).GetInt64(),
		artifact.GetProperty( "visibility" ).GetString() == "private" ? ArtifactVisibility.Private : ArtifactVisibility.Public,
		new Uri( artifact.GetProperty( "url" ).GetString() ?? "" ),
		artifact.GetProperty( "createdAt" ).GetDateTimeOffset(),
		artifact.GetProperty( "updatedAt" ).GetDateTimeOffset() );

	/// <summary>Computes the name the service uses for a visibility.</summary>
	private static string ComputeName( ArtifactVisibility visibility ) => visibility == ArtifactVisibility.Private ? "private" : "public";

	/// <summary>Computes the PKCE challenge of a verifier: its SHA-256, in base64url.</summary>
	internal static string ComputeChallenge( string verifier ) => ComputeBase64Url( SHA256.HashData( System.Text.Encoding.ASCII.GetBytes( verifier ) ) );

	/// <summary>Encodes bytes as base64url without padding.</summary>
	private static string ComputeBase64Url( byte[] bytes ) => Convert.ToBase64String( bytes ).TrimEnd( '=' ).Replace( '+', '-' ).Replace( '/', '_' );
}

/// <summary>Describes the space an account uses for its shared artifacts.</summary>
/// <param name="Bytes">The bytes its artifacts take.</param>
/// <param name="Quota">The bytes it may take.</param>
/// <param name="MaxArtifact">The largest page it may share.</param>
internal sealed record AccountUsage( long Bytes, long Quota, long MaxArtifact );
