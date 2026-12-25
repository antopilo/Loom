using Goo;
using Lokn.Core;

namespace Lokn.Modules.Terminal;

/// <summary>Draws the key row a phone shows along the bottom of the terminal, right above its keyboard, with the keys a touch keyboard lacks: Esc, Tab,
/// Ctrl and Alt, the arrows, Home, End, PgUp, PgDn and the characters a shell needs most; Ctrl and Alt hold for the next key or typed character.</summary>
internal sealed partial class TerminalContent
{
	/// <summary>Defines the height of a key in the row: a fingertip's, 44 points.</summary>
	private const int RowKeyHeight = CompactMetrics.TouchTarget;

	/// <summary>Defines the narrowest key in the row: a fingertip's.</summary>
	private const int RowKeyWidth = CompactMetrics.TouchTarget;

	/// <summary>Defines the space between the row's keys and around them, in logical pixels.</summary>
	private const int RowKeyGap = 4;

	/// <summary>Defines the keys of the row in order: a key the terminal encodes, a modifier that holds, or text typed as is.</summary>
	private static readonly RowKey[] RowKeys =
	[
		new( "Esc", "Escape", Key.Escape ),
		new( "Tab", "Tab", Key.Tab ),
		new( "Ctrl", "Control", Modifier: RowModifier.Ctrl ),
		new( "Alt", "Alt", Modifier: RowModifier.Alt ),
		new( "\u2190", "Left", Key.Left ),
		new( "\u2191", "Up", Key.Up ),
		new( "\u2193", "Down", Key.Down ),
		new( "\u2192", "Right", Key.Right ),
		new( "Home", "Home", Key.Home ),
		new( "End", "End", Key.End ),
		new( "PgUp", "Page up", Key.PageUp ),
		new( "PgDn", "Page down", Key.PageDown ),
		new( "|", "Vertical bar", Text: "|" ),
		new( "~", "Tilde", Text: "~" ),
		new( "/", "Slash", Text: "/" ),
	];

	/// <summary>Tracks whether Ctrl is held for the next key or typed character, after a tap on the row's Ctrl.</summary>
	private readonly State<bool> _isCtrlHeld = new( false );

	/// <summary>Tracks whether Alt is held for the next key or typed character, after a tap on the row's Alt.</summary>
	private readonly State<bool> _isAltHeld = new( false );

	/// <summary>Builds the key row, which scrolls sideways when the screen is narrower than its keys; its keys never take the focus from the grid, so the
	/// keyboard stays open.</summary>
	private Blob BuildKeyRow()
	{
		var theme = Theme.Current;
		return new Row
		{
			Key = "key-row",
			FlexShrink = 0,
			Gap = RowKeyGap,
			Padding = RowKeyGap,
			OverflowX = Overflow.Scroll,
			BackgroundColor = theme.Canvas,
			BorderColor = theme.Border,
			BorderWidth = new Edges( theme.BorderWidth, 0, 0, 0 ),
			AccessibilityRole = AccessibilityRole.Toolbar,
			AccessibilityName = "Terminal keys",
			Children = [.. RowKeys.Select( BuildRowKey )],
		};
	}

	/// <summary>Builds one key of the row; a held modifier shows in the accent color.</summary>
	private Button BuildRowKey( RowKey key )
	{
		var theme = Theme.Current;
		var isHeld = key.Modifier switch
		{
			RowModifier.Ctrl => _isCtrlHeld.Value,
			RowModifier.Alt => _isAltHeld.Value,
			_ => false,
		};
		return new Button
		{
			Key = "key:" + key.Name,
			Height = RowKeyHeight,
			MinWidth = RowKeyWidth,
			FlexShrink = 0,
			Padding = new Edges( 0, theme.Spacing ),
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BorderRadius = theme.Radius,
			BorderColor = theme.Border,
			BorderWidth = theme.BorderWidth,
			BackgroundColor = isHeld ? theme.Accent : theme.Raised,
			Color = isHeld ? theme.Panel : theme.Text,
			Focusable = false,
			AccessibilityName = isHeld ? $"{key.Name}, held" : key.Name,
			OnClick = () => _context.Run( () => PressRowKey( key ) ),
			Children = [new Text { Content = key.Label, FontFamily = theme.FontFamily, TextWrap = TextWrap.NoWrap }],
		};
	}

	/// <summary>Sends a row key to the shell with the held modifiers, or holds or releases a modifier.</summary>
	private void PressRowKey( RowKey key )
	{
		switch ( key.Modifier )
		{
			case RowModifier.Ctrl:
				_isCtrlHeld.Value = !_isCtrlHeld.Value;
				return;
			case RowModifier.Alt:
				_isAltHeld.Value = !_isAltHeld.Value;
				return;
		}

		if ( _hasExited )
			return;

		if ( key.Text is { } text )
		{
			Send( ApplyHeld( text ) );
			return;
		}

		var modifiers = TakeHeld();
		if ( key.Key is { } pressed && TerminalInput.EncodeKey( pressed, modifiers, _terminal.IsApplicationCursorKeys, _terminal.IsNewLineMode, TerminalInput.TranslateKey ) is { } sequence )
			Send( sequence );
	}

	/// <summary>Gets the modifiers the row holds and releases them, as the next key uses them up.</summary>
	private KeyModifiers TakeHeld()
	{
		var modifiers = new KeyModifiers { Ctrl = _isCtrlHeld.Value, Alt = _isAltHeld.Value };
		ReleaseHeld();
		return modifiers;
	}

	/// <summary>Releases the modifiers the row holds.</summary>
	private void ReleaseHeld()
	{
		if ( _isCtrlHeld.Value )
			_isCtrlHeld.Value = false;
		if ( _isAltHeld.Value )
			_isAltHeld.Value = false;
	}

	/// <summary>Applies the held modifiers to typed text and releases them: Ctrl turns a single character into its control code, as xterm does, and Alt
	/// sends Escape before the text.</summary>
	private string ApplyHeld( string text )
	{
		if ( !_isCtrlHeld.Value && !_isAltHeld.Value )
			return text;

		var modifiers = TakeHeld();
		if ( modifiers.Ctrl && text.Length == 1 && TerminalInput.ComputeControl( text[0] ) is { } control )
			text = control;
		return modifiers.Alt ? "\x1b" + text : text;
	}

	/// <summary>Names a modifier key of the row.</summary>
	private enum RowModifier
	{
		/// <summary>Not a modifier.</summary>
		None,

		/// <summary>Ctrl.</summary>
		Ctrl,

		/// <summary>Alt, which sends Escape before the key.</summary>
		Alt,
	}

	/// <summary>One key of the row.</summary>
	/// <param name="Label">What the key shows.</param>
	/// <param name="Name">What a screen reader says, which also keys the key.</param>
	/// <param name="Key">The key the terminal encodes, or null.</param>
	/// <param name="Text">The text the key types, or null.</param>
	/// <param name="Modifier">The modifier the key holds, or <see cref="RowModifier.None"/>.</param>
	private sealed record RowKey( string Label, string Name, Key? Key = null, string? Text = null, RowModifier Modifier = RowModifier.None );
}
