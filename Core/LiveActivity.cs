namespace Lokn.Core;

/// <summary>Names what the chats a <see cref="RunningChats"/> describes are doing.</summary>
public enum RunningChatsState
{
	/// <summary>Their agents work.</summary>
	Working,

	/// <summary>One of them asked a question or waits for an approval, and waits for the user.</summary>
	NeedsYou,

	/// <summary>None works or waits any more: the last state before the system takes it away.</summary>
	Done,
}

/// <summary>What the system shows of the chats whose agents work or wait for the user, such as Loom for iPhone's Live Activity.</summary>
/// <param name="Title">The chat's title while one runs, else how many run, such as <c>3 chats running</c>.</param>
/// <param name="Detail">The chat the user would open while several run (the one that waits for the user, else the one that started last); null for one chat.</param>
/// <param name="State">What they are doing.</param>
/// <param name="Started">When the first of them started, which the timer counts from.</param>
/// <param name="Ended">When the last of them finished, with <see cref="RunningChatsState.Done"/>; null while they run.</param>
/// <param name="HostName">The name of the computer they run on.</param>
/// <param name="Link">The <c>lokn://</c> link that opens the chat <see cref="Detail"/> or <see cref="Title"/> names.</param>
public sealed record RunningChats( string Title, string? Detail, RunningChatsState State, DateTimeOffset Started, DateTimeOffset? Ended, string HostName, Uri Link );

/// <summary>Shows the chats whose agents work or wait for the user outside the app, where the system offers a place for it: a Live Activity on the
/// iPhone's Lock Screen and in its Dynamic Island.</summary>
/// <remarks>
/// It is <see cref="LoknApplication.LiveActivity"/>, which the app that starts Loom sets; <see cref="NoLiveActivity"/> elsewhere, so nothing watches the
/// chats for it on Windows and macOS. Its members are called on the UI thread.
/// </remarks>
public interface ILiveActivity
{
	/// <summary>Gets whether this system shows anything, so the chats are watched for it at all.</summary>
	bool IsSupported
	{
		get;
	}

	/// <summary>Shows the chats that run now, starting the activity or updating the one that shows.</summary>
	/// <param name="chats">What runs now.</param>
	void Show( RunningChats chats );

	/// <summary>Ends the activity: with its final state, which stays a few minutes, or at once with none, such as one a previous run left behind.</summary>
	/// <param name="final">The final state, <see cref="RunningChatsState.Done"/>; null takes the activity away at once.</param>
	void End( RunningChats? final );
}

/// <summary>The <see cref="ILiveActivity"/> of systems that show none: it shows nothing.</summary>
public sealed class NoLiveActivity : ILiveActivity
{
	/// <summary>Creates the one instance.</summary>
	private NoLiveActivity()
	{
	}

	/// <summary>Gets the one instance.</summary>
	public static NoLiveActivity Instance { get; } = new();

	/// <summary>Gets false: nothing shows.</summary>
	public bool IsSupported => false;

	/// <summary>Does nothing.</summary>
	/// <param name="chats">Ignored.</param>
	public void Show( RunningChats chats )
	{
	}

	/// <summary>Does nothing.</summary>
	/// <param name="final">Ignored.</param>
	public void End( RunningChats? final )
	{
	}
}
