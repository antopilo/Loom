using CoreGraphics;
using Foundation;
using Goo;
using ObjCRuntime;
using UIKit;

namespace Lokn.iOS;

/// <summary>Connects the view to iOS keyboards through UIKit's text input protocol, as Goo.Android's input connection does for Android keyboards: the
/// keyboard reads the focused Goo editor's text and selection from its <see cref="FocusedEditorSnapshot"/>, and its typing, marked text (Korean,
/// Chinese, Japanese composition), autocorrect and dictation become Goo's commit and composition calls.</summary>
/// <remarks>The view is the first responder, which shows the keyboard, only while Goo asks for text input on an editable field, so a tap that focuses
/// nothing never opens it. Edits the keyboard makes are not reported back to it; changes Goo makes on its own (a tap moving the caret, a sent message
/// clearing the box) are, through the input delegate, so the keyboard's composition state stays in step with the text. UIKit's bindings declare
/// positions and ranges non-null, but the protocol answers nil for one past the text's ends or without marked text, so those return <c>null!</c>.</remarks>
internal sealed partial class GooView : IUITextInput
{
	/// <summary>Tracks whether Goo asked for text input and has not stopped it.</summary>
	private bool _isTextInputActive;

	/// <summary>Is true while a first responder update waits for the main thread.</summary>
	private bool _isResponderUpdatePosted;

	/// <summary>Is true while the view gives up the keyboard because Goo stopped text input, not because the system took it.</summary>
	private bool _isResigningForGoo;

	/// <summary>Counts the keyboard's calls in progress, whose edits UIKit already knows of.</summary>
	private int _keyboardEdits;

	/// <summary>Holds the editor state the keyboard last saw.</summary>
	private FocusedEditorSnapshot? _known;

	/// <summary>Holds the caret's area Goo last reported, in points.</summary>
	private CGRect _caretArea;

	/// <summary>Holds the marked text of a focused text client that is not an editor, which keeps no text of its own.</summary>
	private string _clientMarkedText = "";

	/// <summary>Holds the keyboard's input delegate.</summary>
	private NSObject? _inputDelegate;

	/// <summary>Holds the tokenizer UIKit asks for, made once.</summary>
	private UITextInputStringTokenizer? _tokenizer;

	/// <summary>Holds the marked text style UIKit sets; Goo draws marked text its own way.</summary>
	private NSDictionary? _markedTextStyle;

	/// <summary>Lets the view take the keyboard only while Goo edits an editable field.</summary>
	public override bool CanBecomeFirstResponder => WantsKeyboard;

	/// <summary>Reports whether the focused field has text.</summary>
	public bool HasText => Editor is { Text.Length: > 0 };

	/// <summary>Gets or sets the selection, as the keyboard and the system's text interactions move it.</summary>
	public UITextRange? SelectedTextRange
	{
		get => Editor is { } editor ? new GooTextRange( editor.SelectionStart, editor.SelectionEnd ) : new GooTextRange( 0, 0 );
		set
		{
			if ( value is not GooTextRange range || Editor is not { } editor )
				return;
			var low = Math.Min( editor.SelectionStart, editor.SelectionEnd );
			var high = Math.Max( editor.SelectionStart, editor.SelectionEnd );
			if ( range.StartOffset == low && range.EndOffset == high )
				return;
			KeyboardEdit( () => GooWindow.Focus.SetSelection( range.StartOffset, range.EndOffset ) );
		}
	}

	/// <summary>Gets the marked text: the editor's composition, or null without one.</summary>
	public UITextRange MarkedTextRange => Editor is { CompositionStart: >= 0 } editor && editor.CompositionEnd > editor.CompositionStart
		? new GooTextRange( editor.CompositionStart, editor.CompositionEnd )
		: null!;

	/// <summary>Gets or sets how UIKit would style marked text; Goo underlines its composition itself.</summary>
	public NSDictionary? MarkedTextStyle
	{
		get => _markedTextStyle;
		set => _markedTextStyle = value;
	}

	/// <summary>Gets the start of the text.</summary>
	public UITextPosition BeginningOfDocument => new GooTextPosition( 0 );

	/// <summary>Gets the end of the text.</summary>
	public UITextPosition EndOfDocument => new GooTextPosition( Text.Length );

	/// <summary>Gets or sets the keyboard's input delegate, told when Goo changes the text or selection itself.</summary>
	public NSObject? WeakInputDelegate
	{
		get => _inputDelegate;
		set => _inputDelegate = value;
	}

	/// <summary>Gets the tokenizer UIKit finds words, sentences and lines with.</summary>
	public NSObject WeakTokenizer => _tokenizer ??= new UITextInputStringTokenizer( this );

	/// <summary>Gets the view the text is in.</summary>
	[Export( "textInputView" )]
	public UIView TextInputView => this;

	/// <summary>Picks the keyboard for the field's purpose.</summary>
	[Export( "keyboardType" )]
	public UIKeyboardType KeyboardType => Purpose switch
	{
		InputPurpose.Email => UIKeyboardType.EmailAddress,
		InputPurpose.Url => UIKeyboardType.Url,
		InputPurpose.Number => UIKeyboardType.NumberPad,
		InputPurpose.Decimal => UIKeyboardType.DecimalPad,
		InputPurpose.Phone => UIKeyboardType.PhonePad,
		InputPurpose.Search => UIKeyboardType.WebSearch,
		_ => UIKeyboardType.Default,
	};

	/// <summary>Names the Return key after the field's enter action; it breaks lines in a multi-line field that has none.</summary>
	[Export( "returnKeyType" )]
	public UIReturnKeyType ReturnKeyType => EnterAction switch
	{
		Goo.EnterAction.Go => UIReturnKeyType.Go,
		Goo.EnterAction.Next => UIReturnKeyType.Next,
		Goo.EnterAction.Search => UIReturnKeyType.Search,
		Goo.EnterAction.Send => UIReturnKeyType.Send,
		Goo.EnterAction.Done => UIReturnKeyType.Done,
		_ => UIReturnKeyType.Default,
	};

	/// <summary>Capitalizes sentences in prose, and nothing in addresses, passwords, numbers or a field that is not an editor.</summary>
	[Export( "autocapitalizationType" )]
	public UITextAutocapitalizationType AutocapitalizationType => IsProse ? UITextAutocapitalizationType.Sentences : UITextAutocapitalizationType.None;

	/// <summary>Corrects prose only.</summary>
	[Export( "autocorrectionType" )]
	public UITextAutocorrectionType AutocorrectionType => IsProse ? UITextAutocorrectionType.Default : UITextAutocorrectionType.No;

	/// <summary>Checks the spelling of prose only.</summary>
	[Export( "spellCheckingType" )]
	public UITextSpellCheckingType SpellCheckingType => IsProse ? UITextSpellCheckingType.Default : UITextSpellCheckingType.No;

	/// <summary>Curls quotes in prose only, so code and commands keep straight ones.</summary>
	[Export( "smartQuotesType" )]
	public UITextSmartQuotesType SmartQuotesType => IsProse ? UITextSmartQuotesType.Default : UITextSmartQuotesType.No;

	/// <summary>Turns double hyphens into dashes in prose only.</summary>
	[Export( "smartDashesType" )]
	public UITextSmartDashesType SmartDashesType => IsProse ? UITextSmartDashesType.Default : UITextSmartDashesType.No;

	/// <summary>Adjusts spaces around pasted words in prose only.</summary>
	[Export( "smartInsertDeleteType" )]
	public UITextSmartInsertDeleteType SmartInsertDeleteType => IsProse ? UITextSmartInsertDeleteType.Default : UITextSmartInsertDeleteType.No;

	/// <summary>Hides typed text and keeps it out of the keyboard's learning in password fields.</summary>
	[Export( "isSecureTextEntry" )]
	public bool SecureTextEntry => Editor is { IsPassword: true };

	/// <summary>Disables Send, Go and Search while the field is empty.</summary>
	[Export( "enablesReturnKeyAutomatically" )]
	public bool EnablesReturnKeyAutomatically => EnterAction is Goo.EnterAction.Send or Goo.EnterAction.Go or Goo.EnterAction.Search;

	/// <summary>Names what the field holds for AutoFill, from its first autofill hint.</summary>
	[Export( "textContentType" )]
	public NSString TextContentType => Editor?.InputOptions?.AutofillHints.FirstOrDefault() switch
	{
		"username" => UITextContentType.Username,
		"password" => UITextContentType.Password,
		"newPassword" => UITextContentType.NewPassword,
		"emailAddress" or "email" => UITextContentType.EmailAddress,
		"oneTimeCode" => UITextContentType.OneTimeCode,
		"telephoneNumber" or "phone" => UITextContentType.TelephoneNumber,
		"url" => UITextContentType.Url,
		"name" => UITextContentType.Name,
		_ => null!,
	};

	/// <summary>Gets the focused editor, or null when none is focused or the focused text client keeps no text.</summary>
	private FocusedEditorSnapshot? Editor => _isClosed ? null : GooWindow.Focus.Editor;

	/// <summary>Gets the focused editor's effective text, its composition included.</summary>
	private string Text => Editor?.Text ?? "";

	/// <summary>Gets the field's purpose; a password field is one whatever its options say.</summary>
	private InputPurpose Purpose => Editor is { IsPassword: true } ? InputPurpose.Password : Editor?.InputOptions?.Purpose ?? InputPurpose.Text;

	/// <summary>Gets the field's enter action, as Goo.Android picks it: the options' action, else none in a multi-line field, else Search or Done.</summary>
	private EnterAction EnterAction => Editor is { } editor
		? editor.InputOptions?.EnterAction ?? (editor.IsMultiline ? Goo.EnterAction.None : Purpose == InputPurpose.Search ? Goo.EnterAction.Search : Goo.EnterAction.Done)
		: Goo.EnterAction.None;

	/// <summary>Reports whether the field takes prose, which the keyboard capitalizes and corrects; a text client that is not an editor, such as a
	/// terminal, takes keys as typed.</summary>
	private bool IsProse => Editor is not null && Purpose is InputPurpose.Text or InputPurpose.Search;

	/// <summary>Reports whether the view should hold the keyboard: Goo asked for text input on a field that is not read only.</summary>
	private bool WantsKeyboard => _isTextInputActive && !_isClosed && Window is not null && Editor is not { IsReadOnly: true };

	/// <summary>Gets the keyboard's input delegate as its protocol.</summary>
	private IUITextInputDelegate? InputDelegate => _inputDelegate is { } value ? Runtime.GetINativeObject<IUITextInputDelegate>( value.Handle, false ) : null;

	/// <summary>Gives up the keyboard. When the system takes it, rather than Goo stopping text input, Goo lets go of the field too, so a tap on it asks
	/// for the keyboard again.</summary>
	public override bool ResignFirstResponder()
	{
		var resigned = base.ResignFirstResponder();
		if ( !resigned )
			return false;

		ReleaseKeys();
		if ( !_isResigningForGoo && _isTextInputActive && !_isClosed )
		{
			GooWindow.PlatformInput.FinishComposition();
			GooWindow.Focus.Clear();
		}
		return true;
	}

	/// <summary>Types text: a Return breaks the line in a multi-line field without an enter action, and acts as the Return key elsewhere.</summary>
	/// <param name="text">The text, which replaces the marked text or the selection.</param>
	public void InsertText( string text )
	{
		if ( text == "\n" && Editor is not { IsMultiline: true, InputOptions: null or { EnterAction: Goo.EnterAction.None } } )
		{
			KeyboardEdit( Return );
			return;
		}
		KeyboardEdit( () =>
		{
			_clientMarkedText = "";
			GooWindow.PlatformInput.CommitText( text );
		} );
	}

	/// <summary>Deletes the selection, or the grapheme before the caret; a text client that keeps no text gets Backspace.</summary>
	public void DeleteBackward()
	{
		if ( Editor is null )
			KeyboardEdit( () => Press( Key.Backspace ) );
		else
			KeyboardEdit( () => GooWindow.Focus.Execute( new TextCommand( TextCommandKind.DeleteBackward, "", false ) ) );
	}

	/// <summary>Reads a range of the text.</summary>
	/// <param name="range">The range.</param>
	public string TextInRange( UITextRange range )
	{
		var text = Text;
		if ( range is not GooTextRange target )
			return "";
		var start = Math.Clamp( target.StartOffset, 0, text.Length );
		var end = Math.Clamp( target.EndOffset, start, text.Length );
		return text[start..end];
	}

	/// <summary>Replaces a range of committed text, as autocorrect, a chosen suggestion and dictation do. The selection keeps its place in the text
	/// around the range, and lands after the new text when it was inside it.</summary>
	/// <param name="range">The range.</param>
	/// <param name="text">The new text.</param>
	public void ReplaceText( UITextRange range, string text )
	{
		if ( range is not GooTextRange target || Editor is not { IsReadOnly: false } )
			return;

		KeyboardEdit( () =>
		{
			var input = GooWindow.PlatformInput;
			var focus = GooWindow.Focus;
			if ( Editor is { CompositionStart: >= 0 } )
				input.FinishComposition();
			if ( Editor is not { } before )
				return;

			var start = Math.Clamp( target.StartOffset, 0, before.Text.Length );
			var end = Math.Clamp( target.EndOffset, start, before.Text.Length );
			focus.SetSelection( start, end );
			input.CommitText( text );
			if ( Editor is not { } after || after.FocusId != before.FocusId )
				return;

			var low = Math.Min( before.SelectionStart, before.SelectionEnd );
			var high = Math.Max( before.SelectionStart, before.SelectionEnd );
			var moved = after.Text.Length - before.Text.Length;
			if ( low >= end )
				focus.SetSelection( before.SelectionStart + moved, before.SelectionEnd + moved );
			else if ( high <= start )
				focus.SetSelection( before.SelectionStart, before.SelectionEnd );
		} );
	}

	/// <summary>Sets the marked text an input method composes, which replaces the marked text or the selection; empty marked text removes it.</summary>
	/// <param name="markedText">The marked text.</param>
	/// <param name="selectedRange">The selection within it.</param>
	public void SetMarkedText( string? markedText, NSRange selectedRange )
	{
		var text = markedText ?? "";
		KeyboardEdit( () =>
		{
			var input = GooWindow.PlatformInput;
			var editor = Editor;
			_clientMarkedText = editor is null ? text : "";
			if ( text.Length == 0 )
			{
				if ( editor is null )
				{
					input.CancelComposition();
				}
				else if ( editor.Value.CompositionStart >= 0 )
				{
					// Committing empty marked text deletes it, with the selection it replaced, as in UIKit's own fields.
					input.SetComposition( "", 0, 0 );
					input.FinishComposition();
				}
				return;
			}
			var start = (int)Math.Clamp( selectedRange.Location, 0, text.Length );
			var length = (int)Math.Clamp( selectedRange.Length, 0, text.Length - start );
			input.SetComposition( text, start, length );
		} );
	}

	/// <summary>Commits the marked text as it is.</summary>
	public void UnmarkText() => KeyboardEdit( () =>
	{
		if ( Editor is null )
		{
			if ( _clientMarkedText.Length > 0 )
				GooWindow.PlatformInput.CommitText( _clientMarkedText );
			_clientMarkedText = "";
			return;
		}
		GooWindow.PlatformInput.FinishComposition();
	} );

	/// <summary>Makes the range between two positions.</summary>
	/// <param name="fromPosition">One end.</param>
	/// <param name="toPosition">The other end.</param>
	public UITextRange GetTextRange( UITextPosition fromPosition, UITextPosition toPosition ) =>
		fromPosition is GooTextPosition from && toPosition is GooTextPosition to ? new GooTextRange( from.Offset, to.Offset ) : null!;

	/// <summary>Moves a position by UTF-16 units, or gives null past either end.</summary>
	/// <param name="fromPosition">The position.</param>
	/// <param name="offset">The units to move.</param>
	public UITextPosition GetPosition( UITextPosition fromPosition, nint offset )
	{
		if ( fromPosition is not GooTextPosition from )
			return null!;
		var target = from.Offset + (long)offset;
		return target < 0 || target > Text.Length ? null! : new GooTextPosition( (int)target );
	}

	/// <summary>Moves a position by characters left or right, or by lines up or down at the same column.</summary>
	/// <param name="fromPosition">The position.</param>
	/// <param name="inDirection">The direction.</param>
	/// <param name="offset">The characters or lines to move.</param>
	public UITextPosition GetPosition( UITextPosition fromPosition, UITextLayoutDirection inDirection, nint offset )
	{
		if ( fromPosition is not GooTextPosition from )
			return null!;

		switch ( inDirection )
		{
			case UITextLayoutDirection.Right:
				return GetPosition( fromPosition, offset );
			case UITextLayoutDirection.Left:
				return GetPosition( fromPosition, -offset );
		}

		var text = Text;
		var at = Math.Clamp( from.Offset, 0, text.Length );
		for ( nint line = 0; line < offset; line++ )
			at = MoveLine( text, at, inDirection == UITextLayoutDirection.Up );
		return new GooTextPosition( at );
	}

	/// <summary>Orders two positions.</summary>
	/// <param name="first">The first position.</param>
	/// <param name="second">The second position.</param>
	public NSComparisonResult ComparePosition( UITextPosition first, UITextPosition second )
	{
		var a = (first as GooTextPosition)?.Offset ?? 0;
		var b = (second as GooTextPosition)?.Offset ?? 0;
		return a < b ? NSComparisonResult.Ascending : a > b ? NSComparisonResult.Descending : NSComparisonResult.Same;
	}

	/// <summary>Counts the UTF-16 units between two positions.</summary>
	/// <param name="fromPosition">The start.</param>
	/// <param name="toPosition">The end.</param>
	public nint GetOffsetFromPosition( UITextPosition fromPosition, UITextPosition toPosition ) =>
		((toPosition as GooTextPosition)?.Offset ?? 0) - ((fromPosition as GooTextPosition)?.Offset ?? 0);

	/// <summary>Gets a range's end in a direction: its start leftward or upward, its end otherwise.</summary>
	/// <param name="range">The range.</param>
	/// <param name="direction">The direction.</param>
	public UITextPosition GetPositionWithinRange( UITextRange range, UITextLayoutDirection direction ) =>
		direction is UITextLayoutDirection.Left or UITextLayoutDirection.Up ? range.Start : range.End;

	/// <summary>Extends a position by one character in a direction.</summary>
	/// <param name="position">The position.</param>
	/// <param name="direction">The direction.</param>
	public UITextRange GetCharacterRange( UITextPosition position, UITextLayoutDirection direction )
	{
		if ( position is not GooTextPosition at )
			return null!;
		var length = Text.Length;
		var other = direction is UITextLayoutDirection.Left or UITextLayoutDirection.Up ? at.Offset - 1 : at.Offset + 1;
		return new GooTextRange( at.Offset, Math.Clamp( other, 0, length ) );
	}

	/// <summary>Gets the writing direction, the text's natural one.</summary>
	/// <param name="forPosition">The position.</param>
	/// <param name="direction">The storage direction.</param>
	public NSWritingDirection GetBaseWritingDirection( UITextPosition forPosition, UITextStorageDirection direction ) => NSWritingDirection.Natural;

	/// <summary>Keeps the text's natural writing direction; Goo lays bidirectional text out itself.</summary>
	/// <param name="writingDirection">The direction.</param>
	/// <param name="range">The range.</param>
	public void SetBaseWritingDirectionforRange( NSWritingDirection writingDirection, UITextRange range )
	{
	}

	/// <summary>Gets where a range shows, which the keyboard places its candidates and suggestions by: the caret's area, the only place Goo
	/// reports.</summary>
	/// <param name="range">The range.</param>
	public CGRect GetFirstRectForRange( UITextRange range ) => _caretArea;

	/// <summary>Gets the caret's area.</summary>
	/// <param name="position">The position.</param>
	public CGRect GetCaretRectForPosition( UITextPosition? position ) => _caretArea;

	/// <summary>Gets no selection rectangles: Goo draws the selection itself.</summary>
	/// <param name="range">The range.</param>
	public UITextSelectionRect[] GetSelectionRects( UITextRange range ) => [];

	/// <summary>Gets the caret's position for a point; Goo places the caret from touches itself.</summary>
	/// <param name="point">The point.</param>
	public UITextPosition GetClosestPositionToPoint( CGPoint point ) => Editor is { } editor ? new GooTextPosition( editor.SelectionEnd ) : null!;

	/// <summary>Gets the caret's position for a point, within a range.</summary>
	/// <param name="point">The point.</param>
	/// <param name="withinRange">The range.</param>
	public UITextPosition GetClosestPositionToPoint( CGPoint point, UITextRange withinRange )
	{
		if ( withinRange is not GooTextRange range || Editor is not { } editor )
			return null!;
		return new GooTextPosition( Math.Clamp( editor.SelectionEnd, range.StartOffset, range.EndOffset ) );
	}

	/// <summary>Gets the empty range at the caret for a point; Goo places the caret from touches itself.</summary>
	/// <param name="point">The point.</param>
	public UITextRange GetCharacterRangeAtPoint( CGPoint point ) => Editor is { } editor ? new GooTextRange( editor.SelectionEnd, editor.SelectionEnd ) : null!;

	/// <summary>Starts or stops holding the keyboard as Goo asks: Goo starts text input when an editor gains focus and stops it when focus leaves.</summary>
	/// <param name="isActive">Whether Goo wants text input.</param>
	internal void SetTextInput( bool isActive )
	{
		_isTextInputActive = isActive;
		PostResponderUpdate();
	}

	/// <summary>Remembers the caret's area Goo reports, in Goo's units.</summary>
	/// <param name="x">The left edge.</param>
	/// <param name="y">The top edge.</param>
	/// <param name="width">The width.</param>
	/// <param name="height">The height.</param>
	internal void SetCaretArea( int x, int y, int width, int height ) => _caretArea = ToPoints( x, y, width, height );

	/// <summary>Takes or gives up the keyboard on the next turn of the main loop, so it changes after Goo's input dispatch, once, to the latest
	/// request.</summary>
	private void PostResponderUpdate()
	{
		if ( _isResponderUpdatePosted )
			return;

		_isResponderUpdatePosted = true;
		BeginInvokeOnMainThread( UpdateResponder );
	}

	/// <summary>Takes the keyboard while Goo edits an editable field, and gives it up otherwise.</summary>
	private void UpdateResponder()
	{
		_isResponderUpdatePosted = false;
		if ( WantsKeyboard )
		{
			if ( IsFirstResponder )
				return;
			_known = Editor;
			BecomeFirstResponder();
			return;
		}
		if ( !IsFirstResponder )
			return;

		_isResigningForGoo = true;
		try
		{
			ResignFirstResponder();
		}
		finally
		{
			_isResigningForGoo = false;
		}
	}

	/// <summary>Runs a keyboard's edit, whose result UIKit expects, so Goo's report of it is not sent back to the keyboard.</summary>
	/// <param name="edit">The edit.</param>
	private void KeyboardEdit( Action edit )
	{
		if ( _isClosed )
			return;

		_keyboardEdits++;
		try
		{
			edit();
		}
		finally
		{
			_keyboardEdits--;
			_known = Editor;
		}
	}

	/// <summary>Tells the keyboard what Goo changed on its own: the field, its text or composition, or its selection. A change the keyboard made
	/// itself is not reported, since that resets its composition, which is how Korean syllables come apart into jamo.</summary>
	/// <param name="editor">The focused editor now, or null.</param>
	private void OnEditorChanged( FocusedEditorSnapshot? editor )
	{
		var known = _known;
		_known = editor;
		if ( _keyboardEdits > 0 || !IsFirstResponder || editor is not { } now )
			return;

		if ( known is not { } before || before.FocusId != now.FocusId )
		{
			// Another field took focus while the keyboard stayed: its keyboard type and Return key may differ, and a read only one gives the
			// keyboard up.
			PostResponderUpdate();
			ReloadInputViews();
			NotifyTextChanged();
			return;
		}
		if ( before.Text != now.Text || before.CompositionStart != now.CompositionStart || before.CompositionEnd != now.CompositionEnd )
		{
			NotifyTextChanged();
		}
		else if ( before.SelectionStart != now.SelectionStart || before.SelectionEnd != now.SelectionEnd )
		{
			var input = InputDelegate;
			input?.SelectionWillChange( this );
			input?.SelectionDidChange( this );
		}
	}

	/// <summary>Tells the keyboard the text changed, so it reads it again and drops any composition of its own.</summary>
	private void NotifyTextChanged()
	{
		var input = InputDelegate;
		input?.TextWillChange( this );
		input?.TextDidChange( this );
	}

	/// <summary>Acts on Return outside a multi-line field: Next moves to the next field; otherwise Goo gets the Return key, as on desktop.</summary>
	private void Return()
	{
		if ( EnterAction == Goo.EnterAction.Next && Editor is not null )
			GooWindow.Focus.Move( true );
		else
			Press( Key.Enter );
	}

	/// <summary>Presses and releases a key.</summary>
	/// <param name="key">The key.</param>
	private void Press( Key key )
	{
		var input = GooWindow.PlatformInput;
		input.KeyPress( key, default );
		input.KeyRelease( key );
	}

	/// <summary>Moves an offset one line up or down at the same column, or to the line's end when it is shorter; lines end at line feeds.</summary>
	/// <param name="text">The text.</param>
	/// <param name="at">The offset.</param>
	/// <param name="isUp">Whether to move up.</param>
	private static int MoveLine( string text, int at, bool isUp )
	{
		var lineStart = at == 0 ? 0 : text.LastIndexOf( '\n', at - 1 ) + 1;
		var column = at - lineStart;
		if ( isUp )
		{
			if ( lineStart == 0 )
				return 0;
			var previousStart = lineStart < 2 ? 0 : text.LastIndexOf( '\n', lineStart - 2 ) + 1;
			return Math.Min( previousStart + column, lineStart - 1 );
		}

		var lineEnd = text.IndexOf( '\n', at );
		if ( lineEnd < 0 )
			return text.Length;
		var nextStart = lineEnd + 1;
		var nextEnd = text.IndexOf( '\n', nextStart );
		return Math.Min( nextStart + column, nextEnd < 0 ? text.Length : nextEnd );
	}
}
