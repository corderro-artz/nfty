using System.Globalization;
using System.Text;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Output;

namespace Nfty.Core.Stats;

/// <summary>On-demand local inspection only. Nothing is stored, uploaded, or added to the public projection.</summary>
internal static class NativeRateReport
{
    // A single item can travel with its recorded source Set statistics, without its book, media,
    // marketplace siblings or an index. Checking that snapshot is not authentication of ownership.
    internal static string RenderItem(string nativeItemPath) => Render(SetReader.ReadNativeItem(nativeItemPath));

    // The folder reader checks cross-item counts and resources as it advances. Do not return early:
    // even a requested first item must not get a report from an inconsistent complete Set.
    internal static async Task<string> RenderSetItemAsync(string nativeSetDirectory, int setNumber,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(setNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(setNumber, ObservedSelections.MaxItems);
        NftyMetadata? selected = null;
        await foreach (var record in SetReader.StreamNativeAsync(nativeSetDirectory, ct).ConfigureAwait(false))
            if (record.SetNumber == setNumber) selected = record;
        ct.ThrowIfCancellationRequested();
        return selected is null
            ? throw new ArgumentOutOfRangeException(nameof(setNumber), "No such logical item number in this Set.")
            : Render(selected);
    }

    // Only the validated-reader entry points above reach this function. Quote dynamic text as JSON
    // strings to keep embedded quotes, Unicode line separators and control bytes from forging headings.
    private static string Render(NftyMetadata record)
    {
        static string Q(string s) => JsonSerializer.Serialize(s, Json.Options);
        static string D(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        static string M(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
        static string Flag(bool value) => value ? "true" : "false";
        static string Figure(string certainty, string? exact, string? floor, string? reason) => certainty switch
        {
            "exact" when exact is not null => "exact " + exact,
            "atLeast" when floor is not null => "at least " + floor + " (lower bound)",
            "unknown" when reason is not null => "unknown; reason=" + Q(reason),
            _ => throw new InvalidDataException("Unsupported native rate certainty.")
        };

        var result = new StringBuilder();
        void Line(string value) => result.Append(value).Append('\n');
        var rates = record.DropRates!;
        var policy = record.Policy!;
        var gen = rates.Generation;
        var observed = rates.Observed;
        Line("PRIVATE native rate report v1 | fractions, not percentages");
        Line(FormattableString.Invariant($"Source Set {Q(observed.SetId)} | item {record.SetNumber}"));
        Line($"Selection: recipe={Q(record.Recipe)}");
        foreach (var layer in record.Selection!)
            Line($"  ingredient={Q(layer.IngredientId)}: " +
                (layer.VariantId is null ? "omitted" : "variant=" + Q(layer.VariantId)));
        Line("Generation | baseline per legal draw before uniqueness; excludes exact color and DNA");
        Line(FormattableString.Invariant($"  event={gen.Event}; scope={gen.Scope}; algorithm={policy.AlgorithmVersion}; enumerationBudget={policy.EnumerationBudget}"));
        Line($"  mode={gen.RecipeMode}; uniqueDNA={Flag(gen.UniqueDna)}" +
            (policy.ForcedRecipeId is null ? "" : "; forcedRecipe=" + Q(policy.ForcedRecipeId)));
        Line("  rate=" + Figure(gen.Certainty, gen.Probability is { } p ? D(p) : null,
            gen.LowerBound is { } b ? D(b) : null, gen.Reason));
        Line("Observed | recorded selection count across the entire source Set");
        Line($"  event={observed.Event}; sourceSet={Q(observed.SetId)}");
        Line(FormattableString.Invariant($"  count/size={observed.Count}/{observed.SetSize}; frequency={D(observed.Frequency)}"));
        Line("Game | server-supplied rates for the pinned definition, separate by context");
        if (record.Item!.Key is { } key)
            Line(FormattableString.Invariant($"  family={Q(key.Family)}; revision={key.Revision}; componentDigest={key.ComponentDigest}"));
        if (rates.Game.Count == 0) Line("  unavailable; reason=" + Q(rates.GameUnavailableReason!));
        foreach (var row in GameRateManifest.OrderContexts(rates.Game))
        {
            Line(FormattableString.Invariant($"  event={row.Event}; pool={Q(row.PoolId)}; revision={row.PoolRevision}; eligibility={Q(row.Eligibility)}; draws={row.Draws}; replacement={Flag(row.Replacement)}; pity={Q(row.Pity)}"));
            Line("    rate=" + Figure(row.Certainty, row.Probability is { } gp ? M(gp) : null,
                row.LowerBound is { } gb ? M(gb) : null, row.Reason) +
                (row.Reason is not null && row.Certainty != "unknown" ? "; basis=" + Q(row.Reason) : ""));
        }
        return result.ToString();
    }
}
