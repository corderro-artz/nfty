using System.Globalization;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Stats;

namespace Nfty.App.Viewer;

/// <summary>Local inspection of the already-verified, private Set snapshot. Never used for a
/// marketplace bundle, public critique, or publication. This projection does not read siblings.</summary>
internal static class SetItemViewerFacts
{
    internal static void Add(List<ViewerFact> facts, SetItem item, bool local)
    {
        if (local)
            facts.Add(new("DNA", item.Dna));
        AddTraits(facts, item.Rarity);

        // Even a legacy sealed Set is only a view. Native public critique has its own builder,
        // never reaches here, and contains only public tokens and media.
        if (!local || item.Native is not {} native) return;
        AddNative(facts, native);
    }

    // Rarity records already contain current color traits and explicit optional omissions.
    // Never append a second row from the color/selection records, or infer unrecorded traits.
    internal static void AddTraits(List<ViewerFact> facts, IReadOnlyList<RarityAttribute> rarity)
    {
        foreach (var trait in rarity)
            facts.Add(new(trait.Trait_type.ToUpperInvariant(), $"{trait.Value} ({RarityText.Percent(trait.RarityPct)})",
                Group: ViewerFactGroup.Traits));
        if (rarity.Count > 0)
            facts.Add(new("RARITY BASIS", "Observed share of the collection for each individual trait",
                Group: ViewerFactGroup.Traits));
    }

    // Shared by a source-free native record viewer without reading a neighboring Set or book.
    internal static void AddNative(List<ViewerFact> facts, NativeItem native)
    {
        facts.Add(new("SOURCE SET", native.SetId, Group: ViewerFactGroup.File));
        facts.Add(new("BOOK DIGEST", native.BookDigest, Group: ViewerFactGroup.File));
        facts.Add(new("NFTY ITEM", $"Native format {native.Format.ToString(CultureInfo.InvariantCulture)}",
            Group: ViewerFactGroup.File));
        if (native.Item.Key is {} key)
        {
            facts.Add(new("DEFINITION", key.Family, Group: ViewerFactGroup.File));
            facts.Add(new("DEFINITION REVISION", key.Revision.ToString(CultureInfo.InvariantCulture), Group: ViewerFactGroup.File));
            facts.Add(new("COMPONENT DIGEST", key.ComponentDigest, Group: ViewerFactGroup.File));
        }

        if (native.Item.Components.Count > 0)
        {
            facts.Add(new("SCOPE", "Private attributes. Trait rarity is separate. Marketplace fields may differ.",
                Group: ViewerFactGroup.Attributes));
            foreach (var (id, component) in native.Item.Components.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var schema = native.Item.Schemas[id];
                facts.Add(new(id, $"Schema v{schema.Version.ToString(CultureInfo.InvariantCulture)}",
                    Group: ViewerFactGroup.Attributes) { PreserveLabelCase = true });
                var value = (MetadataValue.Object)component.Value; // validated by the native reader
                AddFields(id, "", value.Fields, schema.Fields, facts);
            }
        }

        AddRates(facts, native.DropRates);
    }

    private static void AddFields(string component, string parent, IReadOnlyDictionary<string, MetadataValue> fields,
        IReadOnlyDictionary<string, ComponentField> descriptors, List<ViewerFact> facts)
    {
        foreach (var (name, value) in fields.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var descriptor = descriptors[name]; // native snapshot contains its verified, versioned schema
            string path = parent.Length == 0 ? name : parent + " / " + name;
            if (value is MetadataValue.Object obj && obj.Fields.Count > 0 && descriptor.Fields is {} nested)
            {
                AddFields(component, path, obj.Fields, nested, facts);
                continue;
            }
            string text = value is MetadataValue.Text t && t.Value.Length > 0
                ? t.Value : JsonSerializer.Serialize(value, Json.Options);
            if (descriptor.Unit is { Length: > 0 } unit) text += " " + unit;
            facts.Add(new(component + " / " + path, text, Group: ViewerFactGroup.Attributes)
                { PreserveLabelCase = true, FieldPath = path });
        }
    }

    internal static void AddRates(List<ViewerFact> facts, NativeDropRates rates)
    {
        void Rate(string name, string value) => facts.Add(new(name, value, Group: ViewerFactGroup.Rates));
        var generation = rates.Generation;
        Rate("GENERATION", Figure(generation.Certainty,
            generation.Probability is {} p ? Percent(p) : null,
            generation.LowerBound is {} b ? Percent(b) : null, generation.Reason));
        var observed = rates.Observed;
        Rate("OBSERVED", string.Create(CultureInfo.InvariantCulture,
            $"{observed.Count} of {observed.SetSize} ({Percent(observed.Frequency)})"));
        // Put the actual values first: even the smallest rail shows the three domains before
        // their scope notes. Keep each game result next to its own unpooled context.
        if (rates.Game.Count == 0)
        {
            Rate("GAME", rates.GameUnavailableReason switch
            {
                "noDefinitionKey" => "Not applicable (no definition key)",
                "noGameRateManifest" => "Not configured (no game rate manifest)",
                "noMatchingGameRate" => "Unavailable (no matching game rate)",
                _ => "Unavailable: " + rates.GameUnavailableReason,
            });
        }
        else
        {
            foreach (var game in rates.Game)
            {
                Rate($"GAME / {game.PoolId}", Figure(game.Certainty,
                    game.Probability is {} gp ? Percent(gp) : null,
                    game.LowerBound is {} gb ? Percent(gb) : null, game.Reason));
                Rate("GAME CONTEXT", string.Create(CultureInfo.InvariantCulture,
                    $"{game.PoolId}, revision {game.PoolRevision}; {game.Eligibility}; {game.Draws} {(game.Draws == 1 ? "draw" : "draws")}; {(game.Replacement ? "with replacement" : "without replacement")}; pity: {game.Pity}; pinned definition."));
                if (game.Certainty != "unknown" && game.Reason is { Length: > 0 } reason) Rate("GAME BASIS", reason);
            }
        }
        Rate("GENERATION BASIS", $"{(generation.RecipeMode == "forcedRecipe" ? "Forced recipe" : "Weighted book")}; legal recipe, variant and omission draw before uniqueness. "
            + "Excludes exact colors and retry effects. Unique DNA " + (generation.UniqueDna ? "enabled." : "disabled."));
        Rate("OBSERVED BASIS", "Matching recipe, variants and omissions in the source Set, excluding exact colors.");
    }

    private static string Figure(string certainty, string? exact, string? lower, string? reason) => certainty switch
    {
        "exact" when exact is not null => exact,
        "atLeast" when lower is not null => "At least " + lower,
        _ => "Unknown: " + reason,
    };

    // Rarity is a stored marginal percentage; these rates, by contrast, are a fraction.
    // Retain small positive rates as nonzero and the precise decimal supplied by a game.
    private static string Percent(double fraction) =>
        (fraction * 100).ToString("G15", CultureInfo.InvariantCulture) + "%";

    private static string Percent(decimal fraction) =>
        (fraction * 100m).ToString("0.############################", CultureInfo.InvariantCulture) + "%";
}
