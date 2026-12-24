using System.Globalization;
using System.Text;
using Nfty.Core.Items;

namespace Nfty.Core.Stats;

/// <summary>One cook result for computing actual Set frequencies. Every omitted layer must be explicit.</summary>
/// <param name="RecipeId">Stable ID of the emitted recipe.</param>
/// <param name="Layers">Explicit selected IDs and per-layer omissions, excluding color from the event.</param>
public sealed record SelectionObservation(string RecipeId, IReadOnlyList<ExactLayerSelection> Layers);

/// <summary>An observed frequency for this exact recipe, variant and omission pattern, not a forecast.</summary>
/// <param name="SetId">Stable source Set identity, retained after export.</param>
/// <param name="Count">Number of actual matching records in this Set.</param>
/// <param name="SetSize">Positive total number of observed records, not the number of distinct selections.</param>
public sealed record ObservedRate(string SetId, int Count, int SetSize)
{
    /// <summary>The event counted, independent of exact colors and DNA.</summary>
    public string Event => "recipeVariantsAndOmissions";

    /// <summary>The actual proportion of this source Set.</summary>
    public double Frequency => (double)Count / SetSize;
}

/// <summary>Immutable per-Set count index. On extension, rebuild in one pass over old plus new records.</summary>
public sealed class ObservedSelections
{
    /// <summary>Hard item count limit shared with the native item contract.</summary>
    public const int MaxItems = 1_000_000;

    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

    private ObservedSelections(string setId, IEnumerable<SelectionObservation> items, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setId);
        ArgumentNullException.ThrowIfNull(items);
        SetId = setId;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (SetSize == MaxItems) throw new InvalidDataException("Observed Set exceeds the item count limit.");
            ArgumentNullException.ThrowIfNull(item);
            var key = Key(item.RecipeId, item.Layers);
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
            SetSize++;
        }
        if (SetSize == 0) throw new InvalidDataException("Observed Set needs a positive denominator.");
    }

    /// <summary>Stable identity provided by the native source Set.</summary>
    public string SetId { get; }

    /// <summary>Total number of emitted records, including repeated selections.</summary>
    public int SetSize { get; }

    /// <summary>Count once for the entire Set, never once per item.</summary>
    /// <param name="setId">Stable source Set identity retained by standalone exports.</param>
    /// <param name="items">Stream of actual accepted items; include duplicate events.</param>
    /// <param name="cancellationToken">Cancels preparation or scoring without advancing the generator.</param>
    /// <returns>An immutable index over the entire supplied Set.</returns>
    public static ObservedSelections Count(string setId, IEnumerable<SelectionObservation> items,
        CancellationToken cancellationToken = default) => new(setId, items, cancellationToken);

    /// <summary>An unobserved event in a nonempty Set really has zero occurrences.</summary>
    /// <param name="recipeId">The accepted recipe's stable ID, never its display label.</param>
    /// <param name="layers">Complete ingredient IDs and selected variant IDs; null marks an explicit omission.</param>
    /// <returns>The number of matches and the original denominator.</returns>
    public ObservedRate Of(string recipeId, IReadOnlyList<ExactLayerSelection> layers) =>
        new(SetId, _counts.GetValueOrDefault(Key(recipeId, layers)), SetSize);

    // Length prefixes make this a bijection even if IDs contain punctuation or sentinel-like words.
    private static string Key(string recipeId, IReadOnlyList<ExactLayerSelection> layers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipeId);
        ArgumentNullException.ThrowIfNull(layers);
        var result = new StringBuilder();
        void AppendId(string value) => result.Append(value.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':').Append(value);
        AppendId(recipeId);
        string? previous = null;
        foreach (var row in layers.OrderBy(x => x?.IngredientId, StringComparer.Ordinal))
        {
            if (row is null || string.IsNullOrWhiteSpace(row.IngredientId) || row.IngredientId == previous ||
                (row.VariantId is not null && string.IsNullOrWhiteSpace(row.VariantId)))
                throw new InvalidDataException("Observed selection contains an invalid or duplicate ID.");
            previous = row.IngredientId;
            AppendId(row.IngredientId);
            if (row.VariantId is null) result.Append('-');
            else AppendId(row.VariantId);
        }
        return result.ToString();
    }
}
