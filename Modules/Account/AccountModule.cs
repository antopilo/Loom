using System.Reflection;
using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Account;

/// <summary>Signs the user in to Loom's account service with GitHub and shares pages, such as reports, as links scoped to that account
/// (<see cref="IArtifactSharing"/>).</summary>
/// <remarks>Loom's source holds no address of the service: release builds get it from the <c>LOOM_SERVICE_URL</c> environment variable when they are
/// built, and a build without it has no account, so its Settings tab says so and pages offer no link.</remarks>
public sealed class AccountModule : ILoknModule
{
	/// <summary>Defines the assembly metadata key the build writes the service's address to.</summary>
	private const string ServiceUrlKey = "LoomServiceUrl";

	/// <summary>Stores the account service, or null in a build without the service's address.</summary>
	private readonly AccountService? _service = ReadServiceUrl() is { } url ? new AccountService( url ) : null;

	/// <summary>Defines the Settings entry that shows the account; its value is never set, only its editor is used.</summary>
	internal static readonly Setting<string> Entry = new(
		"account.github", "Loom account", "Sign in with GitHub to share reports and other pages as links.", "", "Account" )
	{
		Editor = ( app, scope ) => Cell.Mount<AccountModule, AccountView>( app.GetModule<AccountModule>(), "account" ),
	};

	/// <summary>Gets the module identifier.</summary>
	public string Id => "account";

	/// <summary>Gets the display name.</summary>
	public string Title => "Account";

	/// <summary>Gets the account service, or null in a build without its address.</summary>
	internal AccountService? Service => _service;

	/// <summary>Registers the Settings entry and, when the build knows the service, the sharing service and the account beside Loom's mark.</summary>
	public void Register( ModuleBuilder builder )
	{
		builder.Setting( Entry );
		if ( _service is not null )
			builder
				.Service<IArtifactSharing>( _service )
				.Slot( ShellSlots.TitleLeft, 0, context => new AccountChip( context, _service ) );
	}

	/// <summary>Restores the signed-in account and checks it with the service in the background.</summary>
	public void Start( ModuleContext context ) => _service?.Start( context );

	/// <summary>Stops a sign-in that is waiting for the browser.</summary>
	public void Stop() => _service?.Stop();

	/// <summary>Reads the service's address: the <c>LOOM_SERVICE_URL</c> environment variable, for development against another server, else the
	/// address the build wrote; null when neither is an https address, or an http one on this PC.</summary>
	private static Uri? ReadServiceUrl()
	{
		var value = Environment.GetEnvironmentVariable( "LOOM_SERVICE_URL" );
		if ( string.IsNullOrWhiteSpace( value ) )
			value = typeof( AccountModule ).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault( attribute => attribute.Key == ServiceUrlKey )?.Value;
		if ( !Uri.TryCreate( value?.Trim(), UriKind.Absolute, out var url ) || !(url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp && url.IsLoopback) )
			return null;

		// Relative API paths resolve under the address only when it ends with a slash.
		return url.AbsoluteUri.EndsWith( '/' ) ? url : new Uri( url.AbsoluteUri + "/" );
	}
}
