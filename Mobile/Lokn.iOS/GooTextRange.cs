using UIKit;

namespace Lokn.iOS;

/// <summary>A place in the focused Goo editor's text, as UIKit's text input sees it: a UTF-16 offset into the editor's effective text, marked text
/// included.</summary>
/// <param name="offset">The UTF-16 offset.</param>
internal sealed class GooTextPosition( int offset ) : UITextPosition
{
	/// <summary>Gets the UTF-16 offset.</summary>
	public int Offset { get; } = offset;
}

/// <summary>A range of the focused Goo editor's text, as UIKit's text input sees it, between two <see cref="GooTextPosition"/>s.</summary>
internal sealed class GooTextRange : UITextRange
{
	/// <summary>Holds where the range starts.</summary>
	private readonly GooTextPosition _start;

	/// <summary>Holds where the range ends.</summary>
	private readonly GooTextPosition _end;

	/// <summary>Creates the range between two UTF-16 offsets, in either order.</summary>
	/// <param name="from">One end.</param>
	/// <param name="to">The other end.</param>
	public GooTextRange( int from, int to )
	{
		_start = new GooTextPosition( Math.Min( from, to ) );
		_end = new GooTextPosition( Math.Max( from, to ) );
	}

	/// <summary>Gets the lower UTF-16 offset.</summary>
	public int StartOffset => _start.Offset;

	/// <summary>Gets the higher UTF-16 offset.</summary>
	public int EndOffset => _end.Offset;

	/// <summary>Gets where the range starts.</summary>
	public override UITextPosition Start => _start;

	/// <summary>Gets where the range ends.</summary>
	public override UITextPosition End => _end;

	/// <summary>Reports whether the range holds no text.</summary>
	public override bool IsEmpty => _start.Offset == _end.Offset;
}
