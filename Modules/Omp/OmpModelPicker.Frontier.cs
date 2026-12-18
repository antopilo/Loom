using System.Globalization;
using Goo;
using Lokn.Core;
using Theme = Lokn.Core.Theme;

namespace Lokn.Modules.Omp;

/// <summary>Builds the frontier card beside the list: the highlighted model's details, the plot of the models the list shows
/// (<see cref="OmpFrontierPlot"/>), and the legend of model families.</summary>
public sealed partial class OmpModelPicker
{
	/// <summary>Builds the frontier card. The plot follows the list's search, provider and roles mode, its ring follows the highlighted row, hovering a
	/// dot highlights that row and clicking one chooses the model.</summary>
	private Container BuildFrontier( IReadOnlyList<PickerRow> rows, OmpModelInfo? chosen, OmpModelPickerInput input )
	{
		var theme = Theme.Current;
		var all = ComputePoints( _models.Value );
		var children = new List<Blob>
		{
			new Text { Key = "frontier-title", Content = "Frontier", FontSize = theme.FontSize + 3, FontWeight = TitleWeight, Color = theme.Text },
		};
		if ( chosen is not null )
			children.Add( new Text { Key = "frontier-details", Content = FormatDetails( chosen, _catalog.Value.Stats.GetValueOrDefault( chosen.Selector ) ), FontSize = ViewStyle.SmallSize, Color = theme.Muted, TextWrap = TextWrap.NoWrap, TextTrimming = TextTrimming.Ellipsis, MinWidth = 0 } );

		if ( all.Count < 2 )
		{
			var note = input.ReadCatalog is null ? "Open the picker from a chat to see its models' intelligence against their price."
				: _catalog.Value.Stats.Count == 0 ? "Reading the models' scores…"
				: "Too few of these models have a score and a price to compare.";
			children.Add( new Container { Key = "frontier-note", FlexGrow = 1, JustifyContent = JustifyContent.Center, Children = [BuildNote( note )] } );
		}
		else
		{
			var shown = ComputePoints( rows.Select( row => row.Model ).DistinctBy( model => model.Selector ) );
			children.Add( new Container
			{
				Key = "frontier-plot-holder",
				FlexGrow = 1,
				MinHeight = 160,
				Children =
				[
					Cell.Mount<OmpFrontierPlotInput, OmpFrontierPlot>( new(
						shown,
						chosen?.Selector ?? "",
						model => UpdateHighlight( ComputeRows( Input ), model ),
						model => UpdateUse( model, Input ) ), "frontier-plot" ),
				],
			} );
			children.Add( BuildLegend( all ) );
		}

		return new Container
		{
			Key = "model-picker-frontier",
			AccessibilityRole = AccessibilityRole.Group,
			AccessibilityName = "Frontier: intelligence against price",
			Width = ChartWidth,
			FlexShrink = 1,
			MinWidth = ChartMinWidth,
			MaxWidth = ChartWidth,
			Gap = theme.Spacing,
			Padding = theme.Spacing * 2,
			BackgroundColor = theme.Raised,
			BorderColor = theme.Border,
			BorderWidth = theme.BorderWidth,
			BorderRadius = PickerRadius,
			Children = children,
		};
	}

	/// <summary>Lists the models that have both a score and a price, with their place on the frontier and their tags among them.</summary>
	private List<OmpFrontierPoint> ComputePoints( IEnumerable<OmpModelInfo> models )
	{
		var stats = _catalog.Value.Stats;
		var points = new List<OmpFrontierPoint>();
		foreach ( var model in models )
		{
			if ( stats.GetValueOrDefault( model.Selector ) is not { Intelligence: { } score } known || ComputeBlendedPrice( model ) is not { } price )
				continue;
			// Ids that only add a date to another model's are the same model twice.
			if ( points.Any( point => point.Model.Name == model.Name && point.Score == score && point.Price == Math.Max( price, 0.01 ) ) )
				continue;
			points.Add( new( model, score, Math.Max( price, 0.01 ), known.Speed, false, "" ) );
		}
		if ( points.Count == 0 )
			return points;

		// A model is on the frontier when no cheaper or equally cheap one scores higher.
		var best = double.NegativeInfinity;
		var onFrontier = new HashSet<OmpFrontierPoint>();
		foreach ( var point in points.OrderBy( point => point.Price ).ThenByDescending( point => point.Score ) )
		{
			if ( point.Score <= best )
				continue;
			best = point.Score;
			onFrontier.Add( point );
		}

		var cheapest = points.MinBy( point => (point.Price, -point.Score) );
		var smartest = points.MaxBy( point => (point.Score, -point.Price) );
		var fastest = points.Where( point => point.Speed is not null ).MaxBy( point => point.Speed );
		return [.. points.Select( point => point with
		{
			IsFrontier = onFrontier.Contains( point ),
			Tag = string.Join( " · ", new[] { point == smartest ? "smartest" : "", point == fastest ? "fastest" : "", point == cheapest ? "cheapest" : "" }.Where( tag => tag.Length > 0 ) ),
		} )];
	}

	/// <summary>Builds the legend: a dot and a name for each family the plot can show.</summary>
	private static Row BuildLegend( IReadOnlyList<OmpFrontierPoint> points )
	{
		var theme = Theme.Current;
		var families = points.Select( point => ComputeFamily( point.Model ) ).Distinct().OrderBy( family => Array.IndexOf( Families, family ) );
		return new Row
		{
			Key = "frontier-legend",
			FlexWrap = FlexWrap.Wrap,
			ColumnGap = theme.Spacing * 1.5,
			RowGap = theme.Spacing / 2,
			Children =
			[
				.. families.Select( family => (Blob)new Row
				{
					Key = family,
					AlignItems = AlignItems.Center,
					Gap = 5,
					Children =
					[
						new Container { Width = 7, Height = 7, BorderRadius = 3.5, BackgroundColor = ComputeFamilyColor( family ) },
						new Text { Content = family, FontSize = ViewStyle.SmallSize - 1, Color = theme.Muted },
					],
				} ),
			],
		};
	}

	/// <summary>Lists the model families the legend names, in its order; Other comes last.</summary>
	private static readonly string[] Families = ["GPT", "Gemini", "Claude", "Llama", "Qwen", "DeepSeek", "GLM", "Grok", "Kimi", "Other"];

	/// <summary>Names a model's family from its id and name.</summary>
	internal static string ComputeFamily( OmpModelInfo model )
	{
		var text = (model.Id + " " + model.Name).ToLowerInvariant();
		return text.Contains( "gpt" ) || text.Contains( "codex" ) || System.Text.RegularExpressions.Regex.IsMatch( text, @"\bo[1-9]\b" ) ? "GPT"
			: text.Contains( "gemini" ) || text.Contains( "gemma" ) ? "Gemini"
			: text.Contains( "claude" ) ? "Claude"
			: text.Contains( "llama" ) ? "Llama"
			: text.Contains( "qwen" ) ? "Qwen"
			: text.Contains( "deepseek" ) ? "DeepSeek"
			: text.Contains( "glm" ) ? "GLM"
			: text.Contains( "grok" ) ? "Grok"
			: text.Contains( "kimi" ) ? "Kimi"
			: "Other";
	}

	/// <summary>Picks a family's color from the theme.</summary>
	internal static Color ComputeFamilyColor( string family )
	{
		var theme = Theme.Current;
		return family switch
		{
			"GPT" => theme.AnsiRed,
			"Gemini" => theme.AnsiBlue,
			"Claude" => theme.Accent,
			"Llama" => theme.AnsiGreen,
			"Qwen" => theme.AnsiCyan,
			"DeepSeek" => theme.AnsiMagenta,
			"GLM" => theme.AnsiYellow,
			"Grok" => theme.AnsiBrightBlue,
			"Kimi" => theme.AnsiBrightMagenta,
			_ => theme.Inactive,
		};
	}

	/// <summary>Computes the price of a million tokens blended three input to one output, as model leaderboards do, or null when unknown.</summary>
	internal static double? ComputeBlendedPrice( OmpModelInfo model ) =>
		model.InputCost is null && model.OutputCost is null ? null : ((model.InputCost ?? 0) * 3 + (model.OutputCost ?? 0)) / 4;

	/// <summary>Formats a price in dollars as the axis shows it: $0.1, $1, $10.</summary>
	internal static string FormatDollars( double price ) => "$" + price.ToString( price < 1 ? "0.###" : "0.#", CultureInfo.InvariantCulture );

	/// <summary>Formats the highlighted model's limits, prices, score and speed.</summary>
	private static string FormatDetails( OmpModelInfo model, OmpModelStats? stats )
	{
		var parts = new List<string> { model.Name };
		if ( stats?.Intelligence is { } score )
			parts.Add( $"Int {score:0}" );
		if ( stats?.Speed is { } speed )
			parts.Add( $"{speed:0} t/s" );
		if ( model.ContextWindow > 0 )
			parts.Add( "ctx " + FormatTokens( model.ContextWindow ) );
		if ( FormatPrice( model ) is { Length: > 0 } price )
			parts.Add( price == "free" ? "free" : $"{price} per M" );
		if ( model.IsReasoning )
			parts.Add( "reasoning" );
		if ( model.HasImages )
			parts.Add( "images" );
		return string.Join( "  ·  ", parts );
	}
}
