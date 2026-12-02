using System.Text.Json;

namespace Lokn.Modules.Omp;

/// <summary>Describes a role a model holds, as Omp's model picker tags it.</summary>
/// <param name="Role">The role's identifier, such as <c>default</c> or <c>smol</c>.</param>
/// <param name="Label">The role's tag.</param>
/// <param name="IsAuto">Whether Omp picked the model for the role because none is configured.</param>
public sealed record OmpModelRole( string Role, string Label, bool IsAuto );

/// <summary>Describes what a live Omp session knows of a model beyond its catalog entry.</summary>
/// <param name="Intelligence">Omp's intelligence score, or null when it has none.</param>
/// <param name="Speed">The output speed Omp measured or knows, in tokens per second, or null.</param>
/// <param name="Roles">The roles the model holds, built-in ones first.</param>
/// <param name="IsOverContext">Whether the session's context is larger than the model's window.</param>
public sealed record OmpModelStats( double? Intelligence, double? Speed, IReadOnlyList<OmpModelRole> Roles, bool IsOverContext );

/// <summary>Holds what a live Omp session's model picker knows: each model's stats, and its rows' order with the recent block first.</summary>
/// <param name="Stats">Each model's stats, by selector.</param>
/// <param name="Order">The selectors in Omp's picker order.</param>
/// <param name="Recent">How many leading selectors of <see cref="Order"/> are recently used or hold a role.</param>
public sealed record OmpPickerCatalog( IReadOnlyDictionary<string, OmpModelStats> Stats, IReadOnlyList<string> Order, int Recent )
{
	/// <summary>Gets the catalog of a picker without a live session: no stats and no order.</summary>
	public static OmpPickerCatalog Empty { get; } = new( new Dictionary<string, OmpModelStats>(), [], 0 );
}

/// <summary>Reads a live session's model stats and picker order, through Omp's <c>get_available_models</c> and <c>get_model_picker</c>.</summary>
public static class OmpModelCatalog
{
	/// <summary>Defines the most picker rows asked for, more than any account lists.</summary>
	private const int PickerLimit = 2000;

	/// <summary>Reads the three answers into one JSON object, <c>{ models, picker, roles }</c>, which can travel to another process as it is: the
	/// models with their scores, the picker's rows, and its <c>@</c> rows, which name roles such as <c>default</c> that the rows leave out.</summary>
	public static async Task<JsonElement> ReadAsync( OmpSession session, CancellationToken cancellationToken )
	{
		var models = await session.RequestAsync( "get_available_models", cancellationToken: cancellationToken ).ConfigureAwait( false );
		var picker = await session.RequestAsync( "get_model_picker", new { limit = PickerLimit }, cancellationToken ).ConfigureAwait( false );
		var roles = await session.RequestAsync( "get_model_picker", new { query = "@", limit = PickerLimit }, cancellationToken ).ConfigureAwait( false );
		return JsonSerializer.SerializeToElement( new { models, picker, roles } );
	}

	/// <summary>Reads what <see cref="ReadAsync"/> answered; anything missing or malformed reads as empty.</summary>
	public static OmpPickerCatalog Read( JsonElement data )
	{
		if ( data.ValueKind != JsonValueKind.Object )
			return OmpPickerCatalog.Empty;

		var scores = new Dictionary<string, (double? Intelligence, double? Speed)>( StringComparer.Ordinal );
		if ( data.TryGetProperty( "models", out var models ) )
		{
			foreach ( var model in ReadArray( models, "models" ) )
				scores[ReadText( model, "provider" ) + "/" + ReadText( model, "id" )] = (ReadNumber( model, "int" ), ReadNumber( model, "tps" ));
		}

		// The @ rows name each role's model, as the role it applies; a role a picker row does not list joins that row's roles first.
		var quick = new Dictionary<string, List<OmpModelRole>>( StringComparer.Ordinal );
		if ( data.TryGetProperty( "roles", out var quickRoles ) )
		{
			foreach ( var row in ReadArray( quickRoles, "rows" ) )
			{
				if ( ReadText( row, "role" ) is not { Length: > 0 } role )
					continue;
				var selector = ReadText( row, "provider" ) + "/" + ReadText( row, "id" );
				if ( !quick.TryGetValue( selector, out var held ) )
					quick[selector] = held = [];
				held.Add( new( role, role, false ) );
			}
		}

		var stats = new Dictionary<string, OmpModelStats>( StringComparer.Ordinal );
		var order = new List<string>();
		var recent = 0;
		if ( data.TryGetProperty( "picker", out var picker ) && picker.ValueKind == JsonValueKind.Object )
		{
			foreach ( var row in ReadArray( picker, "rows" ) )
			{
				var selector = ReadText( row, "provider" ) + "/" + ReadText( row, "id" );
				if ( stats.ContainsKey( selector ) )
					continue;

				var listed = ReadArray( row, "roles" )
					.Select( role => new OmpModelRole( ReadText( role, "role" ), ReadText( role, "label", ReadText( role, "role" ) ), role.TryGetProperty( "auto", out var auto ) && auto.ValueKind == JsonValueKind.True ) )
					.Where( role => role.Label.Length > 0 )
					.ToList();
				var roles = (quick.GetValueOrDefault( selector ) ?? []).Where( role => !listed.Any( held => held.Role == role.Role ) ).Concat( listed ).ToArray();
				var (intelligence, speed) = scores.GetValueOrDefault( selector );
				stats[selector] = new( intelligence, speed, roles, row.TryGetProperty( "overContext", out var over ) && over.ValueKind == JsonValueKind.True );
				order.Add( selector );
			}
			recent = Math.Clamp( (int)(ReadNumber( picker, "recent" ) ?? 0), 0, order.Count );
		}

		// A model the picker did not rank still has its scores.
		foreach ( var (selector, (intelligence, speed)) in scores )
			stats.TryAdd( selector, new( intelligence, speed, [], false ) );
		return new( stats, order, recent );
	}

	/// <summary>Reads an array, either the value itself or one of its properties.</summary>
	private static IEnumerable<JsonElement> ReadArray( JsonElement value, string property ) =>
		value.ValueKind == JsonValueKind.Array ? value.EnumerateArray()
		: value.ValueKind == JsonValueKind.Object && value.TryGetProperty( property, out var items ) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray()
		: [];

	/// <summary>Reads a string property or a fallback.</summary>
	private static string ReadText( JsonElement value, string property, string fallback = "" ) =>
		value.ValueKind == JsonValueKind.Object && value.TryGetProperty( property, out var item ) && item.ValueKind == JsonValueKind.String ? item.GetString() ?? fallback : fallback;

	/// <summary>Reads a finite number property, or null.</summary>
	private static double? ReadNumber( JsonElement value, string property ) =>
		value.ValueKind == JsonValueKind.Object && value.TryGetProperty( property, out var item ) && item.ValueKind == JsonValueKind.Number && double.IsFinite( item.GetDouble() ) ? item.GetDouble() : null;
}
