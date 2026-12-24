using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Ticket;
using static Nfty.Core.Items.ItemSchemaValidator;

namespace Nfty.Core.Items;

/// <summary>Validates an explicit or ticket selection by stable IDs against an independently pinned source. Never rolls, renders or retries.</summary>
public static partial class SelectionValidator
{
    // Only archive readers issue this marker. Editor copies deliberately retain SourceSha256 for
    // provenance, but can never manufacture a SavedBook. Pin protects the frozen selection and
    // metadata graph, not caller-owned pixel mutations or proof that a ticket was issued.
    private sealed class SavedBook : LoadedCookBook;

    internal static LoadedCookBook RegisterArchive(LoadedCookBook source)
    {
        var frozen = ItemResolver.Snapshot(PeekedCookBook.Of(source));
        return new SavedBook
        {
            SourceSha256 = source.SourceSha256,
            Manifest = frozen.Manifest,
            Recipes = Array.AsReadOnly(source.Recipes.Select((r, n) => new LoadedRecipe
            {
                Manifest = frozen.Recipes[n].Manifest,
                Ingredients = Array.AsReadOnly(r.Ingredients.Select((i, m) => new LoadedIngredient
                {
                    Manifest = frozen.Recipes[n].Ingredients[m],
                    VariantImages = i.VariantImages.ToDictionary(StringComparer.Ordinal).AsReadOnly(),
                    Depths = i.Depths.ToDictionary(StringComparer.Ordinal).AsReadOnly()
                }).ToArray())
            }).ToArray())
        };
    }

    internal static void Pin(LoadedCookBook book, string? pinned)
    {
        var loaded = book.SourceSha256;
        Require(book is SavedBook && loaded is { Length: 64 } && loaded.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            string.Equals(loaded, pinned, StringComparison.Ordinal), "selection.source", "/", "/bookDigest",
            "Expected a verified matching lowercase SHA-256 book binding.");
    }

    internal static PeekedRecipe Recipe(PeekedCookBook book, string id, bool forced)
    {
        var matches = book.Recipes.Where(r => r.Manifest.Id == id).Take(2).ToArray();
        Require(matches.Length == 1, "selection.recipe", "/", "/recipeId", "Expected exactly one recipe with the supplied ID.");
        RequireRecipeWeight(book.Manifest,id,forced);
        return matches[0];
    }

    internal static void RequireRecipeWeight(CookBookManifest manifest,string id,bool forced)
    {
        var w = manifest.RecipeWeights.GetValueOrDefault(id);
        Require(double.IsFinite(w) && w >= 0 && (forced || w > 0), "selection.recipe.disabled", RecipeOwner(id), "",
            "A normal weighted-book selection cannot select a shelved recipe.");
    }

    internal static Dictionary<string, IngredientManifest> LayerMap(PeekedRecipe recipe)
    {
        string owner = RecipeOwner(recipe.Manifest.Id);
        var map = new Dictionary<string, IngredientManifest>(StringComparer.Ordinal);
        foreach (var i in recipe.Ingredients)
        {
            Require(map.TryAdd(i.Id, i), "selection.layer", owner, "", "Ingredient IDs must be distinct.");
            Require(i.Variants.Select(v => v.Id).Distinct(StringComparer.Ordinal).Count() == i.Variants.Count,
                "selection.variant", LayerOwner(owner, i.Id), "", "Variant IDs must be distinct within an ingredient.");
        }
        Require(recipe.Manifest.LayerOrder.Count == map.Count && map.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(recipe.Manifest.LayerOrder),
            "selection.order", owner, "", "Layer order must list each ingredient exactly once.");
        return map;
    }

    internal static void Exact(PeekedRecipe recipe, IReadOnlyList<ExactLayerSelection> layers, bool requireColors,
        Dictionary<string, IngredientManifest>? prepared = null)
    {
        var map = prepared ?? LayerMap(recipe);
        var order = recipe.Manifest.LayerOrder;
        string owner = RecipeOwner(recipe.Manifest.Id);
        Require(layers.Count == order.Count, "selection.complete", owner, "/layers", "Supply one explicit selection or omission for every ingredient.");
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 0; index < order.Count; index++)
        {
            var s = layers[index]; string id = order[index]; var ing = map[id];
            string at = LayerOwner(owner, id);
            Require(s is not null && s.IngredientId == id, "selection.order", at, "", "Selections must be distinct and in the recipe's layer order.");
            double absent = recipe.Manifest.AbsentPercentOf(id);
            Require(double.IsFinite(absent) && absent is >= 0 and <= 100, "selection.probability", at, "", "Invalid layer absence percentage.");
            if (s!.VariantId is null)
            {
                Require(absent > 0 && s.ExactH is null && s.ExactS is null, "selection.omission", at, "", "Only optional layers may be omitted, and an omission has no color.");
                continue;
            }
            Require(absent < 100 && ing.Variants.Any(v => v.Id == s.VariantId && double.IsFinite(v.Weight) && v.Weight > 0),
                "selection.variant", at, "", "Selected variant is unknown, disabled or belongs to an always-absent ingredient.");
            selected.Add(id, s.VariantId);
            if (ing.Kind == LayerKind.Custom)
            {
                Require(s.ExactH is null && s.ExactS is null, "selection.color", at, "", "Custom artwork cannot have a color roll.");
                continue;
            }
            if (!requireColors && s.ExactH is null && s.ExactS is null) continue;
            Require(s.ExactH is { } h && double.IsFinite(h) && s.ExactS is { } sat && double.IsFinite(sat) &&
                LegalColor(ing, h, sat), "selection.color", at, "", "Expected an applicable exact color pair for this layer.");
        }
        Require(RulesEngine.IsLegal(selected, recipe.Manifest.Rules), "selection.rule", owner, "", "Selected IDs violate the recipe's compatibility rules.");
    }

    private static bool LegalColor(IngredientManifest ing, double h, double s)
    {
        if (ing.Colorization is not { } c || !Enum.IsDefined(c.Model) || ing.Kind is not (LayerKind.Static or LayerKind.Dynamic)) return false;
        if (ing.Kind == LayerKind.Static && (c.Entries.Count != 1 || c.Entries[0].Fixed is null)) return false;
        foreach (var e in c.Entries)
        {
            if (ing.Kind == LayerKind.Dynamic && !(e.Weight > 0 && double.IsFinite(e.Weight))) continue;
            if (e.Fixed is { } fixedColor)
            {
                var v = ColorRoller.FromFixed(fixedColor, c.Model);
                if (h == v.H && s == v.S) return true;
            }
            else if (e.Range is { } range)
            {
                double last = Math.BitDecrement(1d);
                if (h >= ColorRoller.SampleHue(range, 0) && h <= ColorRoller.SampleHue(range, last) &&
                    s >= ColorRoller.SampleSat(range, 0) && s <= ColorRoller.SampleSat(range, last)) return true;
            }
        }
        return false;
    }

    /// <summary>Expand a verified source-bound ticket to the complete, legal ordered selection including omissions. DNA verifies consistency, not ownership.</summary>
    /// <param name="book">The loaded book carrying its actual source digest.</param>
    /// <param name="verifiedSourceDigest">Digest independently bound to the supplied ticket by the caller.</param>
    /// <param name="ticket">The accepted ticket, ordered by source layer order.</param>
    /// <param name="forcedRecipe">Whether the cook explicitly pinned this recipe, including a shelved one.</param>
    /// <returns>Complete ordered IDs on success; a redacted diagnostic on refusal.</returns>
    public static ItemOperationResponse<IReadOnlyList<ExactLayerSelection>> FromTicket(LoadedCookBook book,
        string verifiedSourceDigest, AssetTicket ticket, bool forcedRecipe = false)
    {
        try
        {
            Pin(book, verifiedSourceDigest);
            var recipe = Recipe(PeekedCookBook.Of(book), ticket.RecipeId, forcedRecipe);
            return new(1, ExpandTicket(recipe,LayerMap(recipe),ticket), []);
        }
        catch (ItemFault problem) { return new(1, null, [problem.Diagnostic]); }
    }

    // The caller inspected the immutable recipe and bound its lookup to this book before rolling.
    internal static IReadOnlyList<ExactLayerSelection> ExpandTicket(PeekedRecipe recipe,
        Dictionary<string, IngredientManifest> map,AssetTicket ticket)
    {
        var layers = new List<ExactLayerSelection>(map.Count);
        int n = 0;
        foreach (var id in recipe.Manifest.LayerOrder)
        {
            if (n >= ticket.Layers.Count || ticket.Layers[n].IngredientId != id) { layers.Add(new(id, null)); continue; }
            var t = ticket.Layers[n++]; var ing = map[id]; var color = ing.Colorization;
            Require(t.Kind == ing.Kind && t.Model == color?.Model && t.HueQuantize == (color?.HueQuantize ?? 0) &&
                t.SatQuantize == (color?.SatQuantize ?? 0), "ticket.appearance", LayerOwner(RecipeOwner(ticket.RecipeId), id), "",
                "Ticket kind, color model and quantization must match the source.");
            layers.Add(new(id, t.VariantId) { ExactH = t.Hue, ExactS = t.Sat });
        }
        Require(n == ticket.Layers.Count, "ticket.order", RecipeOwner(ticket.RecipeId), "",
            "Ticket contains duplicate, unknown or out-of-order ingredient IDs.");
        Exact(recipe, layers, true, map);
        Require(AssetTicket.ComputeDna(ticket.RecipeId, ticket.Layers) == ticket.Dna, "ticket.dna", RecipeOwner(ticket.RecipeId), "", "Ticket DNA is inconsistent.");
        return layers.AsReadOnly();
    }
}
