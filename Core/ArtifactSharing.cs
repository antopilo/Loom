namespace Lokn.Core;

/// <summary>Shares a page Loom made, such as an html report, as a link through the user's Loom account, scoped to that account.</summary>
/// <remarks>The Account module publishes it with <see cref="ModuleBuilder.Service{T}"/>, only in builds that know Loom's account service: open-source
/// builds made without it have none. Resolve it with <c>app.Services.Get&lt;IArtifactSharing&gt;()</c> on each use, and leave the feature out when it is
/// null. Its methods fail with <see cref="SharingException"/>, whose message is written for the user.</remarks>
public interface IArtifactSharing
{
	/// <summary>Gets the signed-in account, or null when the user is signed out; reading it during a build rebuilds the view when it changes.</summary>
	SharingAccount? Account { get; }

	/// <summary>Starts signing in with GitHub in the user's browser; <see cref="Account"/> changes once it succeeds.</summary>
	void SignIn();

	/// <summary>Uploads one self-contained html file as a new shared artifact.</summary>
	/// <param name="title">The artifact's title.</param>
	/// <param name="html">The page, with its styles, scripts, fonts and images inside it.</param>
	/// <param name="visibility">Who can open the link.</param>
	/// <param name="cancellationToken">Stops the upload.</param>
	Task<SharedArtifact> ShareAsync( string title, ReadOnlyMemory<byte> html, ArtifactVisibility visibility, CancellationToken cancellationToken = default );

	/// <summary>Replaces a shared artifact's page, keeping its link.</summary>
	/// <param name="id">The artifact.</param>
	/// <param name="html">The new page.</param>
	/// <param name="cancellationToken">Stops the upload.</param>
	Task<SharedArtifact> ReplaceAsync( string id, ReadOnlyMemory<byte> html, CancellationToken cancellationToken = default );

	/// <summary>Changes who can open a shared artifact's link; the link stays the same.</summary>
	/// <param name="id">The artifact.</param>
	/// <param name="visibility">Who can open the link.</param>
	/// <param name="cancellationToken">Stops the request.</param>
	Task<SharedArtifact> SetVisibilityAsync( string id, ArtifactVisibility visibility, CancellationToken cancellationToken = default );

	/// <summary>Deletes a shared artifact; its link stops working.</summary>
	/// <param name="id">The artifact.</param>
	/// <param name="cancellationToken">Stops the request.</param>
	Task DeleteAsync( string id, CancellationToken cancellationToken = default );
}

/// <summary>Describes the signed-in Loom account.</summary>
/// <param name="Login">The GitHub user name.</param>
/// <param name="Name">The GitHub display name, or null.</param>
/// <param name="Avatar">The GitHub avatar's address.</param>
public sealed record SharingAccount( string Login, string? Name, Uri Avatar );

/// <summary>Defines who can open a shared artifact's link.</summary>
public enum ArtifactVisibility
{
	/// <summary>Anyone who has the link.</summary>
	Public,

	/// <summary>Only its owner, signed in on the web.</summary>
	Private,
}

/// <summary>Describes a shared artifact.</summary>
/// <param name="Id">Identifies the artifact.</param>
/// <param name="Title">Its title.</param>
/// <param name="Bytes">The size of its page.</param>
/// <param name="Visibility">Who can open its link.</param>
/// <param name="Url">Its link, which never changes.</param>
/// <param name="Created">When it was first shared.</param>
/// <param name="Updated">When its page or visibility last changed.</param>
public sealed record SharedArtifact( string Id, string Title, long Bytes, ArtifactVisibility Visibility, Uri Url, DateTimeOffset Created, DateTimeOffset Updated );

/// <summary>Reports why sharing failed, in words for the user, such as a full quota or a lost sign-in.</summary>
/// <param name="message">What went wrong.</param>
/// <param name="isMissing">Whether the artifact no longer exists, such as after it was deleted on another PC.</param>
public sealed class SharingException( string message, bool isMissing = false ) : Exception( message )
{
	/// <summary>Gets whether the artifact no longer exists, such as after it was deleted on another PC.</summary>
	public bool IsMissing { get; } = isMissing;
}
