using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Omp;

/// <summary>Places a model on the frontier plot.</summary>
/// <param name="Model">The model.</param>
/// <param name="Score">Its intelligence score.</param>
/// <param name="Price">The price of a million blended tokens, at least one cent so the log scale has it.</param>
/// <param name="Speed">Its speed in tokens per second, or null.</param>
/// <param name="IsFrontier">Whether no cheaper model scores as high.</param>
/// <param name="Tag">"smartest", "fastest", "cheapest", several joined by " · ", or empty.</param>
internal sealed record OmpFrontierPoint( OmpModelInfo Model, double Score, double Price, double? Speed, bool IsFrontier, string Tag );

/// <summary>Configures the frontier plot.</summary>
/// <param name="Points">The models to plot.</param>
/// <param name="Highlighted">The selector of the model the list highlights, which the ring marks, or empty.</param>
/// <param name="Hover">Highlights a model's row as the pointer enters its dot.</param>
/// <param name="Choose">Chooses a model whose dot was clicked.</param>
internal sealed record OmpFrontierPlotInput( IReadOnlyList<OmpFrontierPoint> Points, string Highlighted, Action<OmpModelInfo> Hover, Action<OmpModelInfo> Choose );

/// <summary>Plots intelligence against the price of a million blended tokens on a log scale, with the frontier joined by a line, and moves smoothly
/// between what it shows: when the models change, dots glide to their new places, the axes rescale, new dots grow in one after another and
/// dropped ones shrink away; a ring glides to the highlighted model.</summary>
/// <remarks>
/// Both motions are numbers from 0 to 1 this cell owns, which rebuild only the plot while they run; every place is drawn from where it was when the
/// motion started to where it goes.
/// </remarks>
internal sealed class OmpFrontierPlot : GuardedCell<OmpFrontierPlotInput>
{
	/// <summary>Defines the plot's left margin, for the score labels, in logical pixels.</summary>
	private const int PlotLeft = 30;

	/// <summary>Defines the plot's bottom margin, for the price labels, in logical pixels.</summary>
	private const int PlotBottom = 22;

	/// <summary>Defines the plot's top margin, above the highest score, for the score axis' name, in logical pixels.</summary>
	private const int PlotTop = 24;

	/// <summary>Defines the plot's right margin, after the highest price, for the price axis' name, in logical pixels.</summary>
	private const int PlotRight = 40;

	/// <summary>Defines the score between horizontal grid lines.</summary>
	private const int ScoreStep = 20;

	/// <summary>Defines the smallest and largest dot radius, by speed, in logical pixels.</summary>
	private const double DotMin = 3.5, DotMax = 7;

	/// <summary>Defines the smallest square a dot answers the pointer in, in logical pixels.</summary>
	private const double HitSize = 18;

	/// <summary>Defines the opacity of dots off the frontier.</summary>
	private const double OffFrontierOpacity = 0.45;

	/// <summary>Defines the width of one label character, as a share of its font size, to place labels without measuring them.</summary>
	private const double CharacterWidth = 0.58;

	/// <summary>Defines how long dots and axes take to move, in milliseconds.</summary>
	private const double MoveMs = 520;

	/// <summary>Defines how long the ring takes to reach another model, in milliseconds.</summary>
	private const double RingMs = 240;

	/// <summary>Defines the share of the move by which the last entering dot starts after the first, cheapest first.</summary>
	private const double Stagger = 0.4;

	/// <summary>Defines how far outside the plot a grid line still shows, fading, as it scrolls out, in logical pixels.</summary>
	private const double GridFade = 14;

	/// <summary>Defines the emphasis weight of the highlighted label and the tags.</summary>
	private const int TitleWeight = 600;

	/// <summary>Holds every dot drawn, those leaving included, in drawing order.</summary>
	private readonly List<Dot> _dots = [];

	/// <summary>Holds the axes the move starts from.</summary>
	private Axes _fromAxes;

	/// <summary>Holds the axes the move goes to.</summary>
	private Axes _toAxes;

	/// <summary>Tracks the move from 0, as it starts, to 1, settled; reading it rebuilds only the plot.</summary>
	private Anim<double>? _move;

	/// <summary>Tracks the ring's glide from 0 to 1; reading it rebuilds only the plot.</summary>
	private Anim<double>? _ring;

	/// <summary>Holds what the plotted points were when the move started, to start another only when they change.</summary>
	private string _signature = "";

	/// <summary>Holds the selector of the model the ring goes to.</summary>
	private string _ringTarget = "";

	/// <summary>Holds the ring's center when its glide started, or null to show it in place.</summary>
	private Point? _ringFrom;

	/// <summary>Holds the ring's center as last drawn, or null when no ring showed.</summary>
	private Point? _ringShown;

	/// <summary>Tracks the plot container's measured size.</summary>
	private readonly ElementHandle _plotHandle = new();
	private LayoutSize _plotSize = new( 400, 260 );

	protected override void Mounted() => _plotHandle.MetricsChanged += UpdatePlotMetrics;
	protected override void Unmounting() => _plotHandle.MetricsChanged -= UpdatePlotMetrics;

	private void UpdatePlotMetrics( ElementMetrics metrics )
	{
		var next = new LayoutSize( metrics.BorderBox.Width, metrics.BorderBox.Height );
		if ( next.Width > 0 && next.Height > 0 && next != _plotSize )
		{
			_plotSize = next;
			Rebuild();
		}
	}

	/// <summary>Starts a move when the points change, and a glide when the highlighted model changes.</summary>
	protected override void InputChanged( OmpFrontierPlotInput input )
	{
		_move ??= Animate( 1.0 );
		_ring ??= Animate( 1.0 );
		var signature = string.Join( "|", input.Points.Select( point => $"{point.Model.Selector}:{point.Score}:{point.Price}:{point.IsFrontier}:{point.Tag}" ) );
		if ( signature != _signature )
		{
			_signature = signature;
			UpdatePoints( input.Points );
		}

		if ( input.Highlighted != _ringTarget )
		{
			_ringTarget = input.Highlighted;
			_ringFrom = _ringShown;
			if ( _ringFrom is null )
				_ring.Set( 1 );
			else
				_ring.Play( 0, 1, Motion.Tween( TimeSpan.FromMilliseconds( RingMs ), Easing.EaseOut ) );
		}
	}

	/// <summary>Starts every dot and the axes from where they show now towards the new points.</summary>
	private void UpdatePoints( IReadOnlyList<OmpFrontierPoint> points )
	{
		var progress = _move!.Value;
		var isFirst = _dots.Count == 0;
		var axes = ComputeAxes( points ) ?? Lerp( _fromAxes, _toAxes, progress );
		_fromAxes = isFirst ? axes : Lerp( _fromAxes, _toAxes, progress );
		_toAxes = axes;

		// Dots that finished leaving are gone; every other one starts from where it shows now.
		_dots.RemoveAll( dot => dot.IsLeaving && dot.Show( progress ).Radius < 0.01 );
		foreach ( var dot in _dots )
		{
			dot.From = dot.Show( progress );
			dot.Delay = 0;
		}

		var bySelector = _dots.ToDictionary( dot => dot.Point.Model.Selector );
		var speeds = points.Select( point => point.Speed ).OfType<double>().Where( speed => speed > 0 ).ToArray();
		var (slow, fast) = speeds.Length > 0 ? (Math.Log( speeds.Min() ), Math.Log( speeds.Max() )) : (0.0, 0.0);
		var entering = points.Where( point => !bySelector.ContainsKey( point.Model.Selector ) ).OrderBy( point => point.Price ).ToList();
		foreach ( var point in points )
		{
			var radius = point.Speed is > 0 and var speed && fast > slow ? DotMin + (Math.Log( speed ) - slow) / (fast - slow) * (DotMax - DotMin) : (DotMin + DotMax) / 2;
			var isNamed = point.IsFrontier || point.Tag.Length > 0;
			var target = new DotState( Math.Log10( point.Price ), point.Score, radius, isNamed ? 1 : OffFrontierOpacity, isNamed ? 1 : 0 );
			if ( bySelector.Remove( point.Model.Selector, out var dot ) )
			{
				dot.Point = point;
				dot.To = target;
				dot.IsLeaving = false;
				continue;
			}

			// A new dot grows in place, the cheapest first.
			var rank = entering.IndexOf( point );
			_dots.Add( new Dot
			{
				Point = point,
				From = target with { Radius = 0, Alpha = 0, LabelAlpha = 0 },
				To = target,
				Delay = entering.Count > 1 ? Stagger * rank / (entering.Count - 1) : 0,
			} );
		}

		foreach ( var dot in bySelector.Values )
		{
			dot.To = dot.From with { Radius = 0, Alpha = 0, LabelAlpha = 0 };
			dot.IsLeaving = true;
		}

		// Named dots draw over the others.
		_dots.Sort( ( a, b ) => (a.To.LabelAlpha > 0).CompareTo( b.To.LabelAlpha > 0 ) );
		_move.Play( 0, 1, Motion.Tween( TimeSpan.FromMilliseconds( MoveMs ), Easing.EaseOut ) );
	}

	/// <summary>Builds the plot at the size its holder gives it, from the motions' current values.</summary>
	protected override Blob BuildView( OmpFrontierPlotInput input )
	{
		var progress = _move?.Value ?? 1;
		var glide = _ring?.Value ?? 1;
		var axes = Lerp( _fromAxes, _toAxes, progress );
		var shown = _dots.Select( dot => (Dot: dot, State: dot.Show( progress )) ).ToArray();
		var plot = BuildPlot( input, axes, shown, glide, _plotSize );
		plot.Handle = _plotHandle;
		plot.FlexGrow = 1;
		plot.MinHeight = 0;
		plot.Width = Length.Percent( 100 );
		plot.Height = Length.Percent( 100 );
		return plot;
	}

	/// <summary>Builds the grid and axes, the frontier line, the labels, the dots and the ring.</summary>
	private Container BuildPlot( OmpFrontierPlotInput input, Axes axes, (Dot Dot, DotState State)[] shown, double glide, LayoutSize size )
	{
		var theme = Theme.Current;
		var width = double.IsFinite( size.Width ) && size.Width > 0 ? size.Width : 400;
		var height = double.IsFinite( size.Height ) && size.Height > 0 ? size.Height : 260;
		var (left, right, top, bottom) = (PlotLeft, width - PlotRight, (double)PlotTop, height - PlotBottom);
		double X( double logPrice ) => left + (logPrice - axes.Low) / Math.Max( 0.01, axes.High - axes.Low ) * (right - left);
		double Y( double score ) => bottom - score / Math.Max( 1, axes.Ceiling ) * (bottom - top);
		var small = ViewStyle.SmallSize - 1;
		var children = new List<Blob>();

		// Grid lines slide with the axes and fade as they leave the plot.
		for ( var score = 0; score <= axes.Ceiling + ScoreStep; score += ScoreStep )
		{
			var y = Y( score );
			var alpha = Math.Clamp( (y - (top - GridFade)) / GridFade, 0, 1 );
			if ( alpha <= 0 )
				continue;
			children.Add( BuildLine( $"y:{score}", left, y, right, y, width, height, alpha ) );
			children.Add( BuildLabel( $"y-label:{score}", score.ToString( System.Globalization.CultureInfo.InvariantCulture ), 0, y - small * 0.7, left - 6, theme.Inactive, small, TextAlign.Right, alpha ) );
		}
		for ( var decade = Math.Floor( axes.Low ) - 1; decade <= Math.Ceiling( axes.High ) + 1; decade++ )
		{
			var x = X( decade );
			var alpha = Math.Clamp( Math.Min( x - (left - GridFade), right + GridFade - x ) / GridFade, 0, 1 );
			if ( alpha <= 0 )
				continue;
			children.Add( BuildLine( $"x:{decade}", x, top, x, bottom, width, height, alpha ) );
			children.Add( BuildLabel( $"x-label:{decade}", OmpModelPicker.FormatDollars( Math.Pow( 10, decade ) ), x - 30, bottom + 5, 60, theme.Inactive, small, TextAlign.Center, alpha ) );
		}
		children.Add( BuildLabel( "axis-y", "Int", 0, 0, left - 6, theme.Inactive, small, TextAlign.Right, 1 ) );
		children.Add( BuildLabel( "axis-x", "$/M", right + 8, bottom - small * 0.7, PlotRight - 8, theme.Inactive, small, TextAlign.Left, 1 ) );

		// The frontier line joins where its dots show now, so it bends with them.
		var frontier = shown.Where( item => !item.Dot.IsLeaving && item.Dot.Point.IsFrontier ).OrderBy( item => item.Dot.Point.Price ).ToArray();
		if ( frontier.Length > 1 )
		{
			var pts = frontier.Select( item => new Point( X( item.State.LogPrice ), Y( item.State.Score ) ) ).ToArray();
			var stroke = Stroke.Solid( new Paint( theme.Muted ), 1.25, StrokeCap.Round, StrokeJoin.Round );
			children.Add( BuildLayer( "frontier-line", width, height, p =>
			{
				p.Stroke = stroke;
				p.MoveTo( pts[0] );
				for ( var i = 1; i < pts.Length; i++ )
					p.LineTo( pts[i] );
			} ) );
		}

		// Labels under the dots, so a label never takes the pointer from a dot.
		foreach ( var (dot, state) in shown )
		{
			var isHighlighted = dot.Point.Model.Selector == input.Highlighted && !dot.IsLeaving;
			var alpha = isHighlighted ? Math.Max( state.LabelAlpha, Math.Min( 1, state.Radius / Math.Max( 0.01, dot.To.Radius ) ) ) : state.LabelAlpha;
			if ( alpha <= 0.01 )
				continue;

			var (x, y) = (X( state.LogPrice ), Y( state.Score ));
			var fontSize = isHighlighted ? ViewStyle.SmallSize : small;
			var text = dot.Point.Model.Name;
			var textWidth = text.Length * fontSize * CharacterWidth;
			// A label sits left of its dot, or right of it when the plot's left edge would cut it.
			var isRight = x - state.Radius - 6 - textWidth < left;
			var labelLeft = isRight ? x + state.Radius + 6 : x - state.Radius - 6 - textWidth;
			var align = isRight ? TextAlign.Left : TextAlign.Right;
			children.Add( BuildLabel( "label:" + dot.Point.Model.Selector, text, labelLeft, y - fontSize * 0.7, textWidth, isHighlighted ? theme.Text : theme.Muted, fontSize, align,
				alpha, isHighlighted ? TitleWeight : null, isHighlighted ? theme.Raised.WithOpacity( 0.85 ) : null ) );
			if ( dot.Point.Tag.Length > 0 )
			{
				var tag = dot.Point.Tag;
				var tagColor = tag.StartsWith( "smartest", StringComparison.Ordinal ) ? theme.AnsiRed : tag.StartsWith( "fastest", StringComparison.Ordinal ) ? theme.AnsiYellow : theme.AnsiGreen;
				var tagWidth = Math.Max( textWidth, tag.Length * small * CharacterWidth );
				children.Add( BuildLabel( "tag:" + dot.Point.Model.Selector, tag, isRight ? labelLeft : labelLeft + textWidth - tagWidth, y - fontSize * 0.7 - small - 2, tagWidth,
					tagColor, small, align, state.LabelAlpha, TitleWeight ) );
			}
		}

		Point? ring = null;
		var ringRadius = 0.0;
		foreach ( var (dot, state) in shown )
		{
			var (x, y) = (X( state.LogPrice ), Y( state.Score ));
			if ( dot.Point.Model.Selector == input.Highlighted && !dot.IsLeaving )
			{
				ring = new Point { X = x, Y = y };
				ringRadius = Math.Max( state.Radius, 2 ) + 4;
			}
			children.Add( BuildDot( dot, state, x, y ) );
		}

		// The ring glides from where it showed to its model, which may itself be moving.
		if ( ring is { } target && ringRadius > 0 )
		{
			var center = _ringFrom is { } from && glide < 1 ? new Point { X = from.X + (target.X - from.X) * glide, Y = from.Y + (target.Y - from.Y) * glide } : target;
			_ringShown = center;
			children.Add( new Container
			{
				Key = "ring",
				HitTestSelf = false,
				Position = PositionType.Absolute,
				Left = center.X - ringRadius,
				Top = center.Y - ringRadius,
				Width = ringRadius * 2,
				Height = ringRadius * 2,
				BorderRadius = ringRadius,
				BorderWidth = 2,
				BorderColor = theme.Text,
				Accessibility = new Accessibility { Hidden = true },
			} );
		}
		else
		{
			_ringShown = null;
		}

		return new Container
		{
			Key = "frontier-plot",
			Width = width,
			Height = height,
			Overflow = Overflow.Hidden,
			Children = children,
		};
	}

	/// <summary>Builds a dot: a button around it, never smaller than <see cref="HitSize"/>, that grows under the pointer, highlights its model's row as
	/// the pointer enters and chooses the model on a click; a leaving dot takes no input.</summary>
	private Blob BuildDot( Dot dot, DotState state, double x, double y )
	{
		var theme = Theme.Current;
		var model = dot.Point.Model;
		var hit = Math.Max( HitSize, state.Radius * 2 + 6 );
		var mark = new Container
		{
			Width = state.Radius * 2,
			Height = state.Radius * 2,
			BorderRadius = state.Radius,
			BackgroundColor = OmpModelPicker.ComputeFamilyColor( OmpModelPicker.ComputeFamily( model ) ).WithOpacity( state.Alpha ),
		};
		if ( dot.IsLeaving )
		{
			return new Container
			{
				Key = "dot:" + model.Selector,
				HitTestSelf = false,
				Position = PositionType.Absolute,
				Left = x - hit / 2,
				Top = y - hit / 2,
				Width = hit,
				Height = hit,
				AlignItems = AlignItems.Center,
				JustifyContent = JustifyContent.Center,
				Accessibility = new Accessibility { Hidden = true },
				Children = [mark],
			};
		}

		return new Button
		{
			Key = "dot:" + model.Selector,
			AccessibilityName = $"Use {model.Name}: intelligence {dot.Point.Score:0}, {OmpModelPicker.FormatDollars( dot.Point.Price )} per million tokens",
			Focusable = false,
			Cursor = Cursor.Pointer,
			Position = PositionType.Absolute,
			Left = x - hit / 2,
			Top = y - hit / 2,
			Width = hit,
			Height = hit,
			AlignItems = AlignItems.Center,
			JustifyContent = JustifyContent.Center,
			BackgroundColor = Color.Transparent,
			TransitionDuration = TimeSpan.FromMilliseconds( 140 ),
			TransitionEasing = Easing.EaseOut,
			TransitionProperties = [TransitionProperty.Transform],
			HoverStyle = new Style { Transform = new Transform { Scale = 1.35 } },
			ActiveStyle = new Style { Transform = new Transform { Scale = 0.9 } },
			OnPointerEnter = _ => InvokeInputCallback( Input.Hover, model ),
			OnClick = () => InvokeInputCallback( Input.Choose, model ),
			Children = [mark],
		};
	}

	/// <summary>Computes the axes that fit points: whole decades of price around them, and scores up to the next grid line; null without points.</summary>
	private static Axes? ComputeAxes( IReadOnlyList<OmpFrontierPoint> points )
	{
		if ( points.Count == 0 )
			return null;

		var low = Math.Floor( Math.Log10( points.Min( point => point.Price ) ) );
		var high = Math.Ceiling( Math.Log10( points.Max( point => point.Price ) ) );
		return new Axes( low, high > low ? high : low + 1, Math.Max( ScoreStep, Math.Ceiling( points.Max( point => point.Score ) / ScoreStep ) * ScoreStep ) );
	}

	/// <summary>Blends two axes.</summary>
	private static Axes Lerp( Axes from, Axes to, double progress ) =>
		new( Lerp( from.Low, to.Low, progress ), Lerp( from.High, to.High, progress ), Lerp( from.Ceiling, to.Ceiling, progress ) );

	/// <summary>Blends two numbers.</summary>
	private static double Lerp( double from, double to, double progress ) => from + (to - from) * progress;

	/// <summary>Draws one dashed grid line over the whole plot.</summary>
	private static Shape BuildLine( string key, double x1, double y1, double x2, double y2, double width, double height, double alpha )
	{
		var stroke = Stroke.Dashed( new Paint( Theme.Current.Border ), 1, [3, 4] );
		var shape = BuildLayer( key, width, height, p =>
		{
			p.Stroke = stroke;
			p.MoveTo( x1, y1 );
			p.LineTo( x2, y2 );
		} );
		shape.Opacity = alpha;
		return shape;
	}

	/// <summary>Places a painted layer over the whole plot.</summary>
	private static Shape BuildLayer( string key, double width, double height, Action<Painter> draw ) => new( ( p, _ ) => draw( p ) )
	{
		Key = key,
		Position = PositionType.Absolute,
		Left = 0,
		Top = 0,
		Width = width,
		Height = height,
		Accessibility = new Accessibility { Hidden = true },
	};

	/// <summary>Places a one-line label in a box at a top-left corner.</summary>
	private static Text BuildLabel( string key, string text, double left, double top, double width, Color color, double fontSize, TextAlign align, double alpha,
		int? weight = null, Color? background = null ) => new()
	{
		Key = key,
		Content = text,
		Position = PositionType.Absolute,
		Left = left,
		Top = top,
		Width = Math.Max( 1, width ),
		FontSize = fontSize,
		FontWeight = weight ?? 400,
		Color = color,
		Opacity = alpha,
		TextAlign = align,
		TextWrap = TextWrap.NoWrap,
		BackgroundColor = background ?? Color.Transparent,
		BorderRadius = 3,
	};

	/// <summary>Describes the plot's axes.</summary>
	/// <param name="Low">The lowest price shown, as a power of ten.</param>
	/// <param name="High">The highest price shown, as a power of ten.</param>
	/// <param name="Ceiling">The highest score shown.</param>
	private readonly record struct Axes( double Low, double High, double Ceiling );

	/// <summary>Describes how a dot shows.</summary>
	/// <param name="LogPrice">Its price, as a power of ten.</param>
	/// <param name="Score">Its score.</param>
	/// <param name="Radius">Its radius in logical pixels; 0 hides it.</param>
	/// <param name="Alpha">Its opacity.</param>
	/// <param name="LabelAlpha">Its label's opacity; 0 hides the label.</param>
	private readonly record struct DotState( double LogPrice, double Score, double Radius, double Alpha, double LabelAlpha );

	/// <summary>Tracks one dot through a move.</summary>
	private sealed class Dot
	{
		/// <summary>Gets or sets the model and its place among the points.</summary>
		public required OmpFrontierPoint Point { get; set; }

		/// <summary>Gets or sets how the dot showed when the move started.</summary>
		public DotState From { get; set; }

		/// <summary>Gets or sets how the dot shows once the move settles.</summary>
		public DotState To { get; set; }

		/// <summary>Gets or sets the share of the move that passes before this dot starts.</summary>
		public double Delay { get; set; }

		/// <summary>Gets or sets whether the dot's model left the plot, so it shrinks away and takes no input.</summary>
		public bool IsLeaving { get; set; }

		/// <summary>Computes how the dot shows at a point of the move.</summary>
		public DotState Show( double progress )
		{
			var local = Delay > 0 ? Math.Clamp( (progress - Delay) / (1 - Delay), 0, 1 ) : progress;
			return new( Lerp( From.LogPrice, To.LogPrice, local ), Lerp( From.Score, To.Score, local ), Lerp( From.Radius, To.Radius, local ), Lerp( From.Alpha, To.Alpha, local ),
				Lerp( From.LabelAlpha, To.LabelAlpha, local ) );
		}
	}
}
