namespace Lokn.Modules.Remote;

/// <summary>Follows whether a host refuses the clicks, wheel turns and keys a stream source sends, from how each fared, and reports only changes, so a
/// burst of refused input raises <see cref="Changed"/> once.</summary>
/// <remarks>Moves change nothing: a host never refuses one (<see cref="InputInjector.DescribeRefusal"/>), so a move that goes through says nothing about
/// clicks. Safe on any thread; <see cref="Changed"/> is raised under a lock, so its handlers only queue work.</remarks>
internal sealed class StreamInputRefusal
{
	/// <summary>Orders reports from the threads answers arrive on.</summary>
	private readonly Lock _lock = new();

	/// <summary>Stores the host's last message, or null while input goes through.</summary>
	private string? _message;

	/// <summary>Raised with the host's message when it starts refusing input or says something else, and with null once input goes through again.</summary>
	public event Action<string?>? Changed;

	/// <summary>Notes how an event fared.</summary>
	/// <param name="input">The event.</param>
	/// <param name="refusal">The host's message when it refused the event, or null when the event went through.</param>
	public void Report( StreamInput input, string? refusal )
	{
		if ( input.Kind != StreamInput.Move )
			Update( refusal );
	}

	/// <summary>Forgets the refusal of the stream that ran, so the next stream reports its own.</summary>
	public void Reset() => Update( null );

	/// <summary>Stores a message and raises <see cref="Changed"/> when it differs from the last.</summary>
	private void Update( string? message )
	{
		lock ( _lock )
		{
			if ( _message == message )
				return;

			_message = message;
			Changed?.Invoke( message );
		}
	}
}
