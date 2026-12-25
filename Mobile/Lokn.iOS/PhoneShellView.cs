using Goo;
using Lokn.Core;
using UIKit;

namespace Lokn.iOS;

/// <summary>Draws Loom on the phone in place of the desktop's docking workspace: the modules' sidebar across the screen, and over it the panel a
/// module shows, one at a time, which the back button or a swipe from the left edge returns from, as iOS navigation does.</summary>
/// <remarks>
/// The model is the desktop's: modules open and focus panels in <see cref="PanelWorkspace"/>, and the phone follows each focus by showing the active
/// panel. Every panel stays mounted under the same key as on the desktop, hidden ones not laid out, so a panel keeps its state while the sidebar shows.
/// </remarks>
internal sealed class PhoneShellView : Cell
{
	/// <summary>Stores the application whose panels and slots the shell draws.</summary>
	private readonly LoknApplication app;

	/// <summary>Creates the shell.</summary>
	/// <param name="app">The application whose panels and slots the shell draws.</param>
	internal PhoneShellView( LoknApplication app ) => this.app = app;

	/// <summary>Follows the panes modules focus from now on, so the panel a module shows slides in; called once the app started, so the panels it
	/// restores and Home stay behind the sidebar, and before any link the app was opened with is followed, so the panel a link shows comes forward even
	/// before the shell is on screen.</summary>
	internal void FollowPanels() => app.Panels.PaneFocused += NoteFocus;

	/// <summary>Tracks whether the shell is on screen, where its timers and rebuilds run.</summary>
	private bool _isMounted;

	/// <summary>Defines how wide the strip along the left edge is where a swipe back starts, in Goo's units.</summary>
	private const int EdgeWidth = 20;

	/// <summary>Defines how long a panel slides in or out, in milliseconds.</summary>
	private const int SlideMs = 320;

	/// <summary>Defines how far a swipe must carry the panel, as a share of the screen's width, to go back once the finger lifts.</summary>
	private const double BackShare = 0.35;

	/// <summary>Defines how far the sidebar moves left under a shown panel, as a share of the screen's width, as iOS navigation moves the screen under.</summary>
	private const double UnderShift = 0.3;

	/// <summary>Defines the back chevron's view box width, as iOS 26 draws <c>chevron.backward</c> in its round back button, in Goo's units.</summary>
	private const double ChevronWidth = 8;

	/// <summary>Defines the back chevron's view box height.</summary>
	private const double ChevronHeight = 14;

	/// <summary>Defines the back chevron's stroke width, the weight of iOS's medium symbol at this size.</summary>
	private const double ChevronStroke = 1.9;

	/// <summary>Holds the back chevron: two strokes meeting at a point on the leading side, filling its view box's height.</summary>
	private static readonly VectorPath ChevronPath = VectorPath.Parse(
		"M6.9 1.1 L1.1 7 L6.9 12.9", new ElementRect { Width = ChevronWidth, Height = ChevronHeight } );

	/// <summary>Defines how strongly the round back button's fill lifts it off the bar, as iOS 26's glass buttons stand on it.</summary>
	private const double BackFillAlpha = 0.07;

	/// <summary>Defines how strongly the round back button's hairline edge shows.</summary>
	private const double BackEdgeAlpha = 0.08;

	/// <summary>Defines how far the chevron sits left of the button's center, so it looks centered: its weight is at its point.</summary>
	private const double ChevronNudge = 1;

	/// <summary>Defines the opacity of the back button while pressed.</summary>
	private const double PressedOpacity = 0.5;

	/// <summary>Defines the room above and below the bar's round buttons, as iOS 26's taller bar keeps.</summary>
	private const int BarPadding = 4;

	/// <summary>Gets the bar's height under the status bar: a round button and the room around it.</summary>
	private static double BarHeight => CompactMetrics.TouchTarget + BarPadding * 2;

	/// <summary>Defines how fast a swipe back must be moving as the finger lifts, in Goo's units per second, to go back however short it was, as a
	/// flick does on iOS; as fast the other way, it stays.</summary>
	private const double FlickSpeed = 400;

	/// <summary>Defines how long a finger may rest before lifting and still flick, in seconds.</summary>
	private const double FlickRest = 0.08;

	/// <summary>Defines how dark the screen under a panel gets, at its darkest with the panel over it, as iOS dims the screen a pushed one covers.</summary>
	private const double UnderDim = 0.12;

	/// <summary>Defines the width the bar keeps on each side of its centered title, for the back button and for balance.</summary>
	private const int BarSideWidth = 52;

	/// <summary>Names the Remote module's Remote access setting, whose editor pairs with computers; named rather than referenced, as settings links are.</summary>
	private const string AccessSettingId = "remote.access";

	/// <summary>Stores the screen's width in Goo's units, which the slide and the swipe move by.</summary>
	private double _width;

	/// <summary>Stores the room the status bar, the rounded corners and the home indicator take at each edge, in Goo's units.</summary>
	private (double Top, double Right, double Bottom, double Left) _insets;

	/// <summary>Stores the panel on screen, or null while the sidebar shows.</summary>
	private Guid? _shownPanelId;

	/// <summary>Stores the panel sliding out after going back, drawn until the next panel shows so it leaves the screen rather than vanishing.</summary>
	private Guid? _leavingPanelId;

	/// <summary>Tracks whether a pane was focused since the last build, so the next build shows the active panel.</summary>
	private bool _isFocusNoted;

	/// <summary>Stores how far the current swipe back moved the panel, in Goo's units, or null while no swipe runs.</summary>
	private double? _swipe;

	/// <summary>Stores where the current swipe back started, in the window's units.</summary>
	private double _swipeStart;

	/// <summary>Stores where the finger was at the swipe's last move, in the window's units.</summary>
	private double _swipeLastX;

	/// <summary>Stores when the swipe's last move came, as a <see cref="System.Diagnostics.Stopwatch"/> timestamp.</summary>
	private long _swipeLastTime;

	/// <summary>Stores how fast the swipe moves, in Goo's units per second toward the right, smoothed over its last moves.</summary>
	private double _swipeVelocity;

	/// <summary>Takes the screen's width and the safe area's insets, as the view reports them on layout.</summary>
	/// <param name="width">The screen's width in Goo's units.</param>
	/// <param name="insets">The safe area's insets in Goo's units.</param>
	internal void UpdateMetrics( double width, UIEdgeInsets insets )
	{
		var room = ((double)insets.Top, (double)insets.Right, (double)insets.Bottom, (double)insets.Left);
		if ( width == _width && room == _insets )
			return;

		_width = width;
		_insets = room;
		// Popups open under the status bar rather than behind it.
		ModalWindow.TitleBarClearance = _insets.Top;
		Rebuild();
	}

	/// <summary>Takes how much of the screen's bottom the keyboard covers, 0 while it is hidden, so the sidebar and the panel end above it, as the
	/// message box does.</summary>
	/// <param name="overlap">The keyboard's overlap in Goo's units.</param>
	internal void UpdateKeyboard( double overlap )
	{
		if ( overlap == _keyboard )
			return;

		_keyboard = overlap;
		Rebuild();
	}

	/// <summary>Stores how much of the screen's bottom the keyboard covers.</summary>
	private double _keyboard;

	/// <summary>Gets the room kept free at the bottom: the keyboard's while it shows, else the home indicator's.</summary>
	private double BottomRoom => Math.Max( _insets.Bottom, _keyboard );

	/// <summary>Builds the sidebar, the panels over it, the error notice and the popups.</summary>
	public override Blob Build()
	{
		var theme = Theme.Current;
		var sessions = app.Panels.Sessions;
		if ( _isFocusNoted )
		{
			_isFocusNoted = false;
			_pushingPanelId = null;
			if ( app.Panels.ActivePanelId is { } active )
			{
				_shownPanelId = active;
				_leavingPanelId = null;
			}
		}
		// A panel closed while it showed or slid out leaves the sidebar on screen.
		if ( _shownPanelId is { } shown && sessions.All( session => session.Info.Id != shown ) )
			_shownPanelId = null;
		if ( _leavingPanelId is { } leaving && sessions.All( session => session.Info.Id != leaving ) )
			_leavingPanelId = null;

		// Until a computer is paired there are no chats to list: the first screen is how to connect one.
		var isConnecting = app.IsClientOnly && app.Hosts.All.Count == 0;
		var children = new List<Blob> { isConnecting ? BuildConnect() : BuildSidebar(), BuildUnderDim(), BuildPanels( sessions ) };
		if ( app.LastError is { } error )
			children.Add( BuildError( error ) );
		children.AddRange( app.Popups.Windows.Select( BuildPopup ) );
		if ( _isPaletteOpen )
			children.Add( Mount<SearchPaletteInput, SearchPalette>( "palette", new( app, ClosePalette, _insets.Top ) { BottomInset = BottomRoom, Opening = _paletteOpening } ) );
		return new Container
		{
			Width = Length.Percent( 100 ),
			Height = Length.Percent( 100 ),
			Overflow = Overflow.Hidden,
			BackgroundColor = theme.Canvas,
			Color = theme.Text,
			FontFamily = theme.FontFamily,
			FontSize = theme.FontSize,
			Children = children,
		};
	}

	/// <summary>Builds the first screen of a phone with no computer paired: what Loom for iPhone does and how to pair, then Remote access, whose Nearby
	/// list and pairing link field pair with a computer; a <c>loom://</c> link the Camera app scanned pairs there too.</summary>
	private Blob BuildConnect()
	{
		var theme = Theme.Current;
		var spacing = theme.Spacing;
		var children = new List<Blob>
		{
			new Text { Key = "connect-title", Content = "Connect to your computer", FontSize = CompactMetrics.LargeTitleSize, FontWeight = CompactMetrics.LargeTitleWeight },
			new Text
			{
				Key = "connect-how",
				Content = "Loom on your phone shows and drives the chats of Loom on your computers. On a computer, open Settings \u203a Remote and choose "
					+ "Pair a device, then scan its code with the Camera app, or paste its link below. Loom computers on this network show under Nearby.",
				Color = theme.Muted,
				TextWrap = TextWrap.Wrap,
			},
		};
		if ( app.Settings.Definitions.FirstOrDefault( setting => setting.Id == AccessSettingId )?.Editor is { } editor )
			children.Add( editor( app, SettingsScope.Global ) );

		var margin = CompactMetrics.Margin;
		return new Container
		{
			Key = "connect",
			Position = PositionType.Absolute,
			Left = 0,
			Top = 0,
			Right = 0,
			Bottom = 0,
			OverflowY = Overflow.Scroll,
			Padding = new Edges( _insets.Top + spacing * 2, _insets.Right + margin, BottomRoom + spacing * 2, _insets.Left + margin ),
			Gap = spacing,
			Children = children,
		};
	}

	/// <summary>Follows the application's changes and requests to open Search, and shows a panel a module focused before the shell was on screen.</summary>
	protected override void Mounted()
	{
		_isMounted = true;
		app.Changed += Rebuild;
		app.Search.OpenRequested += OpenPalette;
	}

	/// <summary>Stops following the application, then shuts it down with the window, as the desktop shell does.</summary>
	protected override void Unmounting()
	{
		_isMounted = false;
		app.Changed -= Rebuild;
		app.Panels.PaneFocused -= NoteFocus;
		app.Search.OpenRequested -= OpenPalette;
		app.Shutdown();
	}

	/// <summary>Tracks whether the Search palette is open.</summary>
	private bool _isPaletteOpen;

	/// <summary>Counts the palette's openings, so opening it again while it is open starts it over.</summary>
	private int _paletteOpening;

	/// <summary>Opens the Search palette across the screen when a module asks, such as the sidebar's Search button.</summary>
	private void OpenPalette()
	{
		_paletteOpening++;
		_isPaletteOpen = true;
		Rebuild();
	}

	/// <summary>Closes the Search palette.</summary>
	private void ClosePalette()
	{
		_isPaletteOpen = false;
		Rebuild();
	}

	/// <summary>Notes that a module focused a pane, as when the user picks a chat, so the next build shows its panel, pushed by the stage once the shell is
	/// on screen; before that, the first build shows it.</summary>
	private void NoteFocus()
	{
		_isFocusNoted = true;
		if ( !_isMounted )
			return;

		// A panel focused while it already shows or is being pushed, as a pane is focused again as it opens, moves nothing.
		var active = app.Panels.ActivePanelId;
		if ( active != _shownPanelId && active != _pushingPanelId )
		{
			_pushingPanelId = active;
			Stage?.Push();
		}
		Rebuild();
	}

	/// <summary>Gets or sets the stage that pushes and pops panels, set once the view is on screen.</summary>
	internal PhoneStage? Stage { get; set; }

	/// <summary>Stores the panel a push is under way for until the next build shows it, so a second focus of it does not push again.</summary>
	private Guid? _pushingPanelId;

	/// <summary>Tracks whether a released swipe back is settling, the panel sliding the rest of the way out or back, while the sidebar under it shows
	/// through. Pushes and pops the stage moves never slide here.</summary>
	private bool _isSliding;

	/// <summary>Holds the timer that ends the current settle.</summary>
	private WindowTimer? _slideEnd;

	/// <summary>Starts a swipe's settle: the sidebar draws under the moving panel until it ends, then the layer nothing shows stops drawing, so a settled
	/// screen costs the GPU one layer, not two.</summary>
	private void BeginSlide()
	{
		_isSliding = true;
		_slideEnd?.Dispose();
		_slideEnd = After( SlideMs + SlideSettleMs, () =>
		{
			_isSliding = false;
			_leavingPanelId = null;
			Rebuild();
		} );
	}

	/// <summary>Defines how long after a settle's transition the covered layer stops drawing, so its last frame has been shown.</summary>
	private const int SlideSettleMs = 60;

	/// <summary>Gets how long the layers glide to their places: a settle's length while a released swipe settles, else none, as the finger moves them
	/// and the stage moves pushes and pops.</summary>
	private int SlideTransitionMs => _isSliding && _swipe is null ? SlideMs : 0;

	/// <summary>Gets whether a panel fully covers the sidebar, still: no swipe or settle moves it, so the sidebar is not drawn.</summary>
	private bool IsSidebarCovered => _shownPanelId is not null && _swipe is null && !_isSliding;

	/// <summary>Gets the share of the screen the panel layer covers, from 0 with the sidebar on screen to 1 with a panel, following a swipe back.</summary>
	private double Coverage => _shownPanelId is null ? 0 : _swipe is { } swipe && _width > 0 ? 1 - Math.Clamp( swipe / _width, 0, 1 ) : 1;

	/// <summary>Builds the modules' sidebar sections across the screen inside the safe area, moved left under a shown panel and not drawn while a
	/// settled panel covers it; the sidebar applies its own side margin.</summary>
	private Blob BuildSidebar()
	{
		var sections = new List<Blob>();
		foreach ( var item in app.Slots.Get( ShellSlots.Sidebar ) )
		{
			sections.Add( new Container
			{
				Key = $"sidebar-section:{item.Id}",
				// The first section fills the screen; later ones take only the height they need.
				FlexGrow = sections.Count == 0 ? 1 : 0,
				FlexShrink = 1,
				MinHeight = 0,
				Overflow = Overflow.Hidden,
				Children = [Mount<ContentSurface>( $"sidebar-surface:{item.Id}", () => new( item ) )],
			} );
		}

		return new Container
		{
			Key = "sidebar",
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = "Sidebar",
			Position = PositionType.Absolute,
			Left = 0,
			Top = 0,
			Right = 0,
			Bottom = 0,
			Padding = new Edges( _insets.Top, _insets.Right, BottomRoom, _insets.Left ),
			Visibility = IsSidebarCovered ? Visibility.Hidden : Visibility.Visible,
			Transform = new PanelTransform { TranslateX = -Coverage * UnderShift * _width },
			TransitionMs = SlideTransitionMs,
			TransitionEasing = Easing.EaseOut,
			TransitionProperties = [TransitionProperty.Transform],
			Children = sections,
		};
	}

	/// <summary>Builds the shade over the sidebar that darkens it as a panel covers it and lightens as the panel leaves, letting touches through.</summary>
	private Blob BuildUnderDim() => new Container
	{
		Key = "under-dim",
		Position = PositionType.Absolute,
		Left = 0,
		Top = 0,
		Right = 0,
		Bottom = 0,
		HitTestSelf = false,
		BackgroundColor = Color.Black.WithAlpha( UnderDim ),
		Visibility = IsSidebarCovered || (Coverage == 0 && !_isSliding) ? Visibility.Hidden : Visibility.Visible,
		Opacity = Coverage,
		TransitionMs = SlideTransitionMs,
		TransitionEasing = Easing.EaseOut,
		TransitionProperties = [TransitionProperty.Opacity],
	};

	/// <summary>Builds the panel layer: the bar with the back button and the shown panel's title, every panel (only the shown one laid out), and the
	/// edge a swipe back starts from. It rests off screen to the right while the sidebar shows.</summary>
	private Blob BuildPanels( IReadOnlyCollection<PanelSession> sessions )
	{
		var theme = Theme.Current;
		var drawn = _shownPanelId ?? _leavingPanelId;
		var bodies = new List<Blob>();
		string? title = null;
		ICompactNavigation? navigation = null;
		foreach ( var session in sessions )
		{
			if ( session.Info.Id == drawn )
			{
				navigation = session.Content as ICompactNavigation;
				title = navigation?.CompactTitle ?? session.Info.Title;
				bodies.Add( BuildShownBody( session ) );
			}
			else
			{
				bodies.Add( BuildHiddenBody( session ) );
			}
		}

		var children = new List<Blob>();
		if ( title is not null )
			children.Add( BuildBar( title, navigation ) );
		children.Add( new Container
		{
			Key = "panel-bodies",
			FlexGrow = 1,
			MinHeight = 0,
			Padding = new Edges( 0, _insets.Right, BottomRoom, _insets.Left ),
			Children = bodies,
		} );
		if ( _shownPanelId is not null )
			children.Add( BuildEdge() );

		return new Container
		{
			Key = "panels",
			Position = PositionType.Absolute,
			Left = 0,
			Top = 0,
			Right = 0,
			Bottom = 0,
			BackgroundColor = theme.Panel,
			// Nothing to draw yet: the layer stays out of sight and out of the way of touches until a panel first shows.
			Visibility = drawn is null ? Visibility.Hidden : Visibility.Visible,
			Transform = new PanelTransform { TranslateX = (1 - Coverage) * _width },
			TransitionMs = SlideTransitionMs,
			TransitionEasing = Easing.EaseOut,
			TransitionProperties = [TransitionProperty.Transform],
			Children = children,
		};
	}

	/// <summary>Builds the bar over a panel as iOS 26's navigation bar: the back button, a chevron in a round button, on the leading side, the title
	/// centered in semibold, and a hairline under it; a panel with screens of its own names the screen and takes back first. The previous screen's name
	/// is the back button's spoken name, as iOS 26 shows no label beside the chevron.</summary>
	private Blob BuildBar( string title, ICompactNavigation? navigation )
	{
		var theme = Theme.Current;
		var back = navigation?.CompactBackTitle ?? app.Hosts.Current.Name;
		void Back()
		{
			if ( navigation?.GoBackCompact() != true )
				GoBack();
		}
		var diameter = CompactMetrics.TouchTarget;
		return new Row
		{
			Key = "bar",
			FlexShrink = 0,
			AlignItems = AlignItems.Center,
			MinHeight = _insets.Top + BarHeight,
			Padding = new Edges( _insets.Top + BarPadding, _insets.Right + CompactMetrics.Margin, BarPadding, _insets.Left + CompactMetrics.Margin ),
			BorderWidth = new Edges( 0, 0, theme.BorderWidth, 0 ),
			BorderColor = theme.Divider,
			Children =
			[
				new Row
				{
					Key = "leading",
					Width = BarSideWidth,
					FlexShrink = 0,
					Children =
					[
						new Button
						{
							Key = "back",
							Width = diameter,
							Height = diameter,
							// Padding on one side moves centered content half as far.
							Padding = new Edges( 0, ChevronNudge * 2, 0, 0 ),
							AlignItems = AlignItems.Center,
							JustifyContent = JustifyContent.Center,
							BorderRadius = diameter / 2,
							BackgroundColor = theme.Text.WithAlpha( BackFillAlpha ),
							BorderWidth = theme.BorderWidth,
							BorderColor = theme.Text.WithAlpha( BackEdgeAlpha ),
							HoverStyle = null,
							FocusStyle = null,
							ActiveStyle = new Style { Opacity = PressedOpacity },
							Focusable = false,
							AccessibilityName = back.Length > 0 ? $"Back to {back}" : "Back",
							OnClick = Back,
							Children =
							[
								new Shape
								{
									Path = ChevronPath,
									Fit = ShapeFit.Contain,
									Width = ChevronWidth,
									Height = ChevronHeight,
									FlexShrink = 0,
									Stroke = new VectorStroke( ChevronStroke, theme.Text ) { Cap = StrokeCap.Round, Join = StrokeJoin.Round },
									Accessibility = new Goo.Accessibility { Hidden = true },
								},
							],
						},
					],
				},
				new Text
				{
					Key = "title",
					Content = title,
					FlexGrow = 1,
					MinWidth = 0,
					FontWeight = CompactMetrics.TitleWeight,
					TextAlign = TextAlign.Center,
					TextWrap = TextWrap.NoWrap,
					TextTrimming = TextTrimming.Ellipsis,
				},
				new Container { Key = "trailing", Width = BarSideWidth, FlexShrink = 0 },
			],
		};
	}

	/// <summary>Builds the strip along the left edge that a finger drags the panel away from, going back once the panel moved far enough or was flicked.</summary>
	private Blob BuildEdge() => new Container
	{
		Key = "back-edge",
		Position = PositionType.Absolute,
		Left = 0,
		// Below the bar, so a tap on the back button reaches it rather than starting a swipe that goes nowhere.
		Top = _insets.Top + BarHeight,
		Bottom = 0,
		Width = EdgeWidth,
		AccessibilityName = "Swipe back",
		OnPointerDown = item =>
		{
			if ( item.Button != PointerButton.Primary )
				return;

			_swipeStart = item.WindowPosition.X;
			_swipeLastX = _swipeStart;
			_swipeLastTime = System.Diagnostics.Stopwatch.GetTimestamp();
			_swipeVelocity = 0;
			_swipe = 0;
			item.Capture();
			item.PreventDefault();
			Rebuild();
		},
		OnPointerMove = item =>
		{
			if ( _swipe is null )
				return;

			var x = item.WindowPosition.X;
			var now = System.Diagnostics.Stopwatch.GetTimestamp();
			var seconds = System.Diagnostics.Stopwatch.GetElapsedTime( _swipeLastTime, now ).TotalSeconds;
			if ( seconds > 0 )
			{
				// Each move weighs most, but one uneven move does not set the speed alone.
				_swipeVelocity = 0.7 * ((x - _swipeLastX) / seconds) + 0.3 * _swipeVelocity;
				_swipeLastX = x;
				_swipeLastTime = now;
			}
			_swipe = Math.Max( 0, x - _swipeStart );
			Rebuild();
		},
		OnPointerUp = item =>
		{
			item.ReleaseCapture();
			EndSwipe();
		},
		OnPointerCancel = _ =>
		{
			_swipe = null;
			Rebuild();
		},
	};

	/// <summary>Ends a swipe back: flicked toward the right, or far enough and not flicked back, the panel slides the rest of the way out; otherwise it
	/// slides back. A finger that rested before lifting did not flick.</summary>
	private void EndSwipe()
	{
		if ( _swipe is not { } swipe )
			return;

		_swipe = null;
		var velocity = System.Diagnostics.Stopwatch.GetElapsedTime( _swipeLastTime ).TotalSeconds <= FlickRest ? _swipeVelocity : 0;
		var goesBack = velocity >= FlickSpeed || (velocity > -FlickSpeed && swipe >= _width * BackShare);
		if ( swipe > 0 && goesBack )
		{
			_leavingPanelId = _shownPanelId;
			_shownPanelId = null;
		}
		BeginSlide();
		Rebuild();
	}

	/// <summary>Returns to the sidebar, the stage sliding the panel out; the panel stays open, hidden, as a panel the desktop's layout hides does.</summary>
	private void GoBack()
	{
		_shownPanelId = null;
		Stage?.Pop();
		Rebuild();
	}

	/// <summary>Builds the panel on screen, under whether it is seen (<see cref="LiveMotion.IsShown"/>), keyed as the desktop's so it keeps its state,
	/// with the cover over it while its paired host is not online.</summary>
	private Blob BuildShownBody( PanelSession session )
	{
		var panelId = session.Info.Id;
		var host = app.Panels.GetHost( panelId ) is { IsLocal: false } paired ? paired : null;
		var children = new List<Blob> { BuildPanelSurface( session, _shownPanelId == panelId && app.Popups.Top is null && host is not { IsOnline: false } ) };
		if ( host is { IsOnline: false } )
			children.Add( HostCover.Build( app, panelId, host, 0 ) );
		return new Container
		{
			Key = $"panel:{panelId}",
			FlexGrow = 1,
			MinWidth = 0,
			MinHeight = 0,
			Overflow = Overflow.Hidden,
			Children = children,
		};
	}

	/// <summary>Builds a panel that is not on screen: same key and content, but not drawn, hit or laid out.</summary>
	private static Blob BuildHiddenBody( PanelSession session ) => new Container
	{
		Key = $"panel:{session.Info.Id}",
		MinWidth = 0,
		MinHeight = 0,
		Overflow = Overflow.Hidden,
		Visibility = Visibility.Hidden,
		Display = Display.None,
		Opacity = 0,
		Accessibility = new Goo.Accessibility { Hidden = true },
		Children = [BuildPanelSurface( session, false )],
	};

	/// <summary>Mounts a panel's content under whether it is on screen, the same way shown or hidden, so it keeps its state.</summary>
	private static Blob BuildPanelSurface( PanelSession session, bool isShown ) =>
		LiveMotion.IsShown.Scope( isShown, () => Mount<PanelSurface>( session.Info.Id.ToString(), () => new( session ) ) );

	/// <summary>Builds a dismissible notice for a contained module failure, under the status bar.</summary>
	private Blob BuildError( string error )
	{
		var theme = Theme.Current;
		return new Row
		{
			Key = "error",
			Position = PositionType.Absolute,
			Left = 0,
			Top = 0,
			Right = 0,
			Padding = new Edges( _insets.Top + theme.Spacing, _insets.Right + theme.Spacing, theme.Spacing, _insets.Left + theme.Spacing ),
			Gap = theme.Spacing,
			AlignItems = AlignItems.Center,
			BackgroundColor = theme.Raised,
			Children =
			[
				new Text { Content = error, FlexGrow = 1, MinWidth = 0, TextWrap = TextWrap.Wrap },
				theme.BuildButton( "Dismiss", app.ClearError ),
			],
		};
	}

	/// <summary>Builds one popup: its panel in a <see cref="ModalWindow"/> with a close button, or why the panel failed, as the desktop shows it.</summary>
	private Blob BuildPopup( ShellPopup popup )
	{
		Blob content = popup.Content is { } panel
			? new Container { Key = "popup-panel", FlexGrow = 1, MinHeight = 0, Children = [panel.Build()] }
			: new Text { Key = "popup-failure", Content = popup.Failure ?? "", Color = Theme.Current.Error, Margin = Theme.Current.Spacing * 2 };
		return Mount<ModalWindowInput, ModalWindow>( "popup:" + popup.TypeId, new( app, popup.Title, [content], () => app.Popups.Close( popup ) )
		{
			Width = popup.Options.Width,
			Height = popup.Options.Height,
			ShowsClose = true,
		} );
	}
}
