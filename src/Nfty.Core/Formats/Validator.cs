using System.Globalization;
using Nfty.Core.Imaging;
using Nfty.Core.Items;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Formats;

/// <summary>
/// The single place that decides what a legal CookBook is.
///
/// <para>It REPORTS problems and never throws, because <c>validate</c> — and a GUI asking "what is
/// wrong with this book?" — exists precisely to explain a broken one. A validator that crashes on
/// bad input fails at the only moment it matters.</para>
/// </summary>
public static class Validator
{
    // Inspect declarations without decoding pixels. This is not permission to generate, edit,
    // export native data or publish; those paths keep their own gates.
    internal static IReadOnlyList<ItemDiagnostic> ValidateItemDeclarations(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cbk" => ItemSchemaValidator.ValidateBook(ArchivePeek.InspectCookBookTree(path, true, ct: ct), ct),
            ".rcp" => ItemSchemaValidator.ValidateStandalone(ArchivePeek.InspectRecipeTree(path, true, ct: ct)),
            ".igt" => ItemSchemaValidator.ValidateStandalone(ArchivePeek.Peek<IngredientManifest>(path, true, ct: ct)),
            _ => throw new InvalidDataException("Expected a CookBook, Recipe, or Ingredient archive."),
        };
        ct.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>Checks a book and returns every problem found, rather than stopping at the first.</summary>
    /// <param name="cb">The book to check.</param>
    /// <returns>One human-readable line per problem; empty when the book is legal.</returns>
    public static IReadOnlyList<string> Validate(LoadedCookBook cb) => Validate(cb, null);

    // During a canvas reset alone a shelved, unfinished recipe need not have its first layer yet.
    // Only the named draft's empty-layer diagnostic can be deferred. Generation and validate use
    // the overload above and still reject such a book.
    internal static IReadOnlyList<string> Validate(LoadedCookBook cb, string? resetDraftId)
    {
        var problems = ManifestStructure.OfLoaded(cb);
        if (problems.Count > 0) return problems;
        CheckCookBook(problems, cb);
        foreach (var r in cb.Recipes)
            // A recipe canvas already refused above is not measured against: every variant would
            // add an "expected 0x0" line restating the one problem (ValidateRecipe does the same).
            CheckRecipe(problems, r, CookBookCanvas.Of(cb.Manifest, r.Manifest), LegalStated(r.Manifest),
                allowEmpty: resetDraftId == r.Manifest.Id && r.Ingredients.Count == 0
                    && cb.Manifest.RecipeWeights.TryGetValue(r.Manifest.Id, out double weight) && weight == 0);
        return problems;
    }

    /// <summary>
    /// Validates a standalone ingredient — every check that does NOT need a canvas. The canvas is a
    /// property of the CookBook, so "does this variant match the canvas?" cannot be answered here;
    /// <see cref="Validate(LoadedCookBook)"/> remains the authoritative whole-book gate. Used by the
    /// CLI's <c>new ingredient</c> / <c>add variant</c>, which build an .igt before a canvas exists.
    /// </summary>
    /// <param name="ing">The ingredient to check.</param>
    /// <returns>One sentence per problem; empty when the ingredient is valid. Never throws for a bad ingredient.</returns>
    public static IReadOnlyList<string> ValidateIngredient(LoadedIngredient ing)
    {
        var problems = ManifestStructure.OfLoaded(ing);
        if (problems.Count > 0) return problems;
        string where = $"Ingredient '{ing.Manifest.Id}'";
        CheckIngredient(problems, where, ing);
        CheckUniformSize(problems, where, ing.VariantImages.Values);
        return problems;
    }

    /// <summary>
    /// Validates a standalone recipe — every canvas-independent check, plus the size of its art. A
    /// recipe that states its own canvas validates every variant against it; one that states none
    /// has no book to ask, so its variant images must merely match each other. Used by the CLI's
    /// <c>new recipe</c> / <c>add ingredient</c>.
    /// </summary>
    /// <param name="r">The recipe to check.</param>
    /// <returns>One sentence per problem; empty when the recipe is valid. Never throws for a bad recipe.</returns>
    public static IReadOnlyList<string> ValidateRecipe(LoadedRecipe r)
    {
        var problems = ManifestStructure.OfLoaded(r);
        if (problems.Count > 0) return problems;
        CheckRecipeStructure(problems, r);
        foreach (var ing in r.Ingredients)
            CheckIngredient(problems, $"Ingredient '{ing.Manifest.Id}' in '{r.Manifest.Id}'", ing);
        if (r.Manifest.Canvas is { } stated)
        {
            if (CheckRecipeCanvas(problems, r.Manifest))
                foreach (var ing in r.Ingredients)
                    CheckVariantImagesCanvas(problems, $"Ingredient '{ing.Manifest.Id}' in '{r.Manifest.Id}'",
                        ing, stated, "the recipe's canvas");
        }
        else
        {
            CheckUniformSize(problems, $"Recipe '{r.Manifest.Id}'",
                r.Ingredients.SelectMany(i => i.VariantImages.Values));
        }
        return problems;
    }

    private static void CheckCookBook(List<string> problems, LoadedCookBook cb)
    {
        // Id uniqueness comes first: every ToDictionary below would throw on a duplicate, and
        // a validator that crashes cannot report anything.
        foreach (var dup in Duplicates(cb.Recipes.Select(r => r.Manifest.Id)))
            problems.Add($"CookBook has duplicate recipe id '{dup}'.");

        double recipeTotal = cb.Manifest.RecipeWeights.Values.Sum();
        if (!double.IsFinite(recipeTotal))
            problems.Add("CookBook has a non-finite total recipe weight; the total must be finite.");
        else if (recipeTotal <= 0)
            problems.Add("CookBook has zero total recipe weight.");

        // Target supply is optional (absent on every schemaVersion-1 archive), but a book that
        // states one must state a real one. Zero or negative is not "unset" - it is a number the
        // author typed that cannot be minted, and it would otherwise sit in the UI looking deliberate.
        // Whether the target is ACHIEVABLE is deliberately not checked here: that needs
        // UniqueSpace.Count, which enumerates, and Validator must stay cheap enough to run on open.
        if (cb.Manifest.TargetSupply is { } target && target < 1)
            problems.Add($"CookBook target supply must be at least 1 (found {target}).");
        if (cb.Manifest.TargetSupply is > CookBookManifest.MaxTargetSupply)
            problems.Add("CookBook target supply must be at most 999,999,999.");

        // Canvas is the single source of truth for every image size. A non-positive dimension
        // is an impossible collection — ImageSharp cannot allocate a zero- or negative-sized
        // image — and left unchecked it surfaces only as a confusing per-variant size mismatch
        // (or an allocation throw deep in Compositor). The GUI feeds this straight from user
        // input, so reject it here where the message can name the real problem.
        if (cb.Manifest.Canvas.Width <= 0 || cb.Manifest.Canvas.Height <= 0)
            problems.Add($"CookBook canvas is {cb.Manifest.Canvas.Width}x{cb.Manifest.Canvas.Height}; "
                + "both canvas dimensions must be positive.");
        foreach (var r in cb.Recipes)
            CheckRecipeCanvas(problems, r.Manifest);

        // A weight of zero shelves a recipe without deleting it, which is legitimate. A NEGATIVE
        // weight is not: the roller accumulates weights in order and returns the first entry whose
        // running total passes the sample, so a negative one silently steals the share of the
        // entries after it and makes the counted space unreachable.
        foreach (var (id, weight) in cb.Manifest.RecipeWeights)
            if (!double.IsFinite(weight))
                problems.Add($"Recipe '{id}' has a non-finite recipe weight ({Num(weight)}); "
                    + "weights must be a finite number, zero or greater.");
            else if (weight < 0)
                problems.Add($"Recipe '{id}' has a negative recipe weight ({Num(weight)}); "
                    + "weights must be zero or greater, and zero means never rolled.");

        var recipeIds = cb.Recipes.Select(r => r.Manifest.Id).ToHashSet();
        foreach (var id in cb.Manifest.RecipeWeights.Keys)
            if (!recipeIds.Contains(id))
                problems.Add($"recipeWeights references unknown recipe '{id}'.");

        foreach (var r in cb.Recipes)
            if (!cb.Manifest.RecipeWeights.ContainsKey(r.Manifest.Id))
                problems.Add($"Recipe '{r.Manifest.Id}' has no recipe weight.");
    }

    /// <summary>A canvas a recipe STATES must be one an image can have: positive on both sides and
    /// no more than <see cref="Dimensions.MaxPixels"/> in area, the cap a recipe canvas is written
    /// under (<c>CookBookEdits.SetRecipeCanvas</c>). The book's default is checked for positive sides
    /// only, as it always was. A recipe stating none is fine: it uses the book's.</summary>
    /// <returns>True when the recipe states no canvas or a legal one.</returns>
    private static bool CheckRecipeCanvas(List<string> problems, RecipeManifest r)
    {
        if (r.Canvas is not { } c) return true;
        if (c.Width <= 0 || c.Height <= 0)
        {
            problems.Add($"Recipe '{r.Id}' has canvas {c.Width}x{c.Height}; "
                + "both canvas dimensions must be positive.");
            return false;
        }
        if ((long)c.Width * c.Height > Dimensions.MaxPixels)
        {
            problems.Add($"Recipe '{r.Id}' has canvas {c.Width}x{c.Height}; a canvas may have at most "
                + $"{Dimensions.MaxPixels.ToString("N0", CultureInfo.InvariantCulture)} pixels.");
            return false;
        }
        return true;
    }

    private static void CheckRecipe(List<string> problems, LoadedRecipe r, Dimensions canvas, bool measure, bool allowEmpty)
    {
        CheckRecipeStructure(problems, r, allowEmpty);
        foreach (var ing in r.Ingredients)
        {
            string where = $"Ingredient '{ing.Manifest.Id}' in '{r.Manifest.Id}'";
            CheckIngredient(problems, where, ing);
            if (measure) CheckVariantImagesCanvas(problems, where, ing, canvas, "canvas");
        }
    }

    /// <summary>Whether a recipe states no canvas or a legal one (the test <see cref="CheckRecipeCanvas"/>
    /// reports on, asked without reporting).</summary>
    private static bool LegalStated(RecipeManifest r) => CheckRecipeCanvas([], r);

    /// <summary>Recipe checks that need no canvas: id uniqueness, layerOrder, and rule references.</summary>
    private static void CheckRecipeStructure(List<string> problems, LoadedRecipe r, bool allowEmpty = false)
    {
        CheckId(problems, $"Recipe '{r.Manifest.Id}'", r.Manifest.Id);

        foreach (var dup in Duplicates(r.Ingredients.Select(i => i.Manifest.Id)))
            problems.Add($"Recipe '{r.Manifest.Id}' has duplicate ingredient id '{dup}'.");

        // A layer's NAME is the trait_type every generated item is published under
        // (Output.SetWriter writes one attribute per layer, keyed by name). Two layers sharing one
        // name therefore write two attributes with the same trait_type: OpenSea shows one trait
        // where the author drew two, and the rarity table folds both layers' variants into a single
        // bucket — which is how a collection ships percentages above 100. The same reasoning already
        // refuses the reserved name "Type" below; this is the general case of it.
        foreach (var dup in Duplicates(r.Ingredients.Select(i => i.Manifest.Name)))
            problems.Add($"Recipe '{r.Manifest.Id}' has two ingredients named '{dup}'. A layer's name "
                + "is the trait it is published under, so two layers sharing one name merge into a "
                + "single trait and a single rarity bucket.");

        CheckTraitNames(problems, r);

        // Built duplicate-tolerantly (last wins) so a duplicate is reported above rather than
        // thrown here; the rest of the checks still run and report what they find.
        var ingById = RecipeLayers.ById(r);

        CheckLayerOrder(problems, r, ingById, allowEmpty);

        foreach (var rule in r.Manifest.Rules)
        {
            if (!Enum.IsDefined(rule.Type))
                problems.Add($"Recipe '{r.Manifest.Id}' has an undefined rule type ({Num((int)rule.Type)}).");
            foreach (var t in rule.Targets.Append(rule.When))
                if (!ingById.TryGetValue(t.IngredientId, out var target))
                    problems.Add($"Recipe '{r.Manifest.Id}' rule references unknown ingredient '{t.IngredientId}'.");
                // A typo'd VARIANT id used to pass, because only the ingredient was resolved. The
                // rule then matched nothing, so every roll of the real variant stayed legal and the
                // space quietly changed size — and the user's first sign of it was a
                // UniqueSpaceExhaustedException blaming the space rather than the typo.
                else if (!target.Manifest.Variants.Any(v => string.Equals(v.Id, t.VariantId, StringComparison.Ordinal)))
                    problems.Add($"Recipe '{r.Manifest.Id}' rule references unknown variant "
                        + $"'{t.VariantId}' of ingredient '{t.IngredientId}'.");
        }

        CheckRuleSanity(problems, r);
        CheckAbsentChances(problems, r);
    }

    /// <summary>
    /// The names a published trait could be confused with: a layer named like another colorized
    /// layer's color trait, and a variant spelled like the explicit absence.
    /// </summary>
    /// <remarks>
    /// Same family as the reserved <c>Type</c>: an asset publishes <c>"{Layer} Color"</c> for every
    /// Dynamic or Static layer, so a layer actually NAMED that would merge with it in the attributes
    /// and in the rarity table; and an optional layer publishes the value <c>None</c> when the roll
    /// leaves it out, so a variant literally named <c>None</c> on it could not be told from absence.
    /// </remarks>
    private static void CheckTraitNames(List<string> problems, LoadedRecipe r)
    {
        var colorized = r.Ingredients
            .Where(i => i.Manifest.Kind is LayerKind.Dynamic or LayerKind.Static)
            .Select(i => i.Manifest.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var ing in r.Ingredients)
            if (ing.Manifest.Name.EndsWith(Imaging.ColorName.Suffix, StringComparison.Ordinal)
                && colorized.Contains(ing.Manifest.Name[..^Imaging.ColorName.Suffix.Length])
                && !string.Equals(ing.Manifest.Name[..^Imaging.ColorName.Suffix.Length], ing.Manifest.Name, StringComparison.Ordinal))
                problems.Add($"Recipe '{r.Manifest.Id}' has an ingredient named '{ing.Manifest.Name}', which "
                    + $"is the trait the color of '{ing.Manifest.Name[..^Imaging.ColorName.Suffix.Length]}' is published "
                    + "under, so the two would merge into one trait and one rarity bucket. Rename the ingredient.");

        foreach (var ing in r.Ingredients)
            if (r.Manifest.AbsentPercentOf(ing.Manifest.Id) > 0
                && ing.Manifest.Variants.Any(v => string.Equals(v.Name, Output.MetadataTraits.Absent, StringComparison.Ordinal)))
                problems.Add($"Ingredient '{ing.Manifest.Id}' in '{r.Manifest.Id}' is optional and has a variant named "
                    + $"'{Output.MetadataTraits.Absent}', which is what a left-out layer is published as, so a "
                    + "buyer could not tell the variant from the layer being absent. Rename the variant.");
    }

    /// <summary>
    /// The optional-layer chances: that they name real layers, sit in range, and do not describe a
    /// recipe that cannot produce anything.
    /// </summary>
    private static void CheckAbsentChances(List<string> problems, LoadedRecipe r)
    {
        if (r.Manifest.AbsentPercent is not { } chances || chances.Count == 0) return;

        var layers = new HashSet<string>(r.Manifest.LayerOrder, StringComparer.Ordinal);

        foreach (var (id, percent) in chances)
        {
            // A chance for a layer this recipe does not stack is not merely useless — it is almost
            // certainly a chance meant for a layer that IS stacked, silently doing nothing while
            // the author believes their chase item is rare.
            if (!layers.Contains(id))
                problems.Add($"Recipe '{r.Manifest.Id}' sets an absent chance for '{id}', which is "
                    + "not one of its layers.");

            if (!double.IsFinite(percent))
                problems.Add($"Recipe '{r.Manifest.Id}' layer '{id}' has a non-finite absent chance "
                    + $"({Num(percent)}); it must be a finite number between 0 and 100.");
            else if (percent < 0 || percent > 100)
                problems.Add($"Recipe '{r.Manifest.Id}' layer '{id}' has an absent chance of "
                    + $"{Num(percent)}; it must be between 0 and 100, where 0 always appears and "
                    + "100 never does.");
        }

        // Every layer shelved composites nothing at all — the same emptiness an empty layerOrder
        // produces, reached a different way and worth the same sentence.
        if (r.Manifest.LayerOrder.Count > 0
            && r.Manifest.LayerOrder.All(id => r.Manifest.AbsentPercentOf(id) >= 100))
            problems.Add($"Recipe '{r.Manifest.Id}' leaves out every one of its layers, so it "
                + "would generate a fully-transparent asset.");

        // A rule cannot be satisfied by a layer that never appears. As a TARGET of a require rule
        // this is fatal in a way the author will not see coming: every roll that hits the trigger is
        // rejected, so the trigger's own variant becomes unrollable and the space quietly shrinks —
        // the same harm the contradicting-pair check above reports.
        foreach (var rule in r.Manifest.Rules)
        {
            if (r.Manifest.AbsentPercentOf(rule.When.IngredientId) >= 100)
                problems.Add($"Recipe '{r.Manifest.Id}' has a rule triggered by layer "
                    + $"'{rule.When.IngredientId}', which never appears, so the rule can never fire.");

            if (rule.Type != RuleType.Require) continue;
            foreach (var t in rule.Targets)
                if (r.Manifest.AbsentPercentOf(t.IngredientId) >= 100)
                    problems.Add($"Recipe '{r.Manifest.Id}' has a rule requiring "
                        + $"'{t.IngredientId}:{t.VariantId}', but layer '{t.IngredientId}' never "
                        + $"appears — so '{rule.When.IngredientId}:{rule.When.VariantId}' can never "
                        + "be rolled at all.");
        }
    }

    /// <summary>
    /// Checks self-layer constraints and contradictions across rules. <c>RuleEdits.Validate</c>
    /// also refuses self-layer targets during authoring, but its empty/duplicate-target checks
    /// are authoring policy: this gate continues to accept those manifest shapes. Cross-rule
    /// contradictions need the whole recipe and are checked here rather than by that single-rule API.
    ///
    /// <para>They are reported rather than tolerated for the same reason the unknown-variant check
    /// above is: each one silently changes the size of the space, and the author's first sign of it
    /// would be a <c>UniqueSpaceExhaustedException</c> blaming the space rather than the rule.</para>
    /// </summary>
    private static void CheckRuleSanity(List<string> problems, LoadedRecipe r)
    {
        var rules = r.Manifest.Rules;

        // A layer rolls exactly one variant, so a rule pointing a layer at itself is degenerate in
        // one of two opposite ways and neither is ever intended: Exclude(bg:day, bg:day) bans
        // bg:day from the whole collection, and Exclude(bg:day, bg:night) can never fire.
        foreach (var rule in rules)
            foreach (var t in rule.Targets)
                if (string.Equals(t.IngredientId, rule.When.IngredientId, StringComparison.Ordinal))
                    problems.Add($"Recipe '{r.Manifest.Id}' has a rule constraining layer "
                        + $"'{t.IngredientId}' against itself. One layer rolls one variant, so the "
                        + "rule either bans that variant outright or can never fire.");

        // Exclude(W, t) alongside Require(W, t) demands that t be both absent and present whenever
        // W is rolled, so W's own variant becomes unrollable — the space shrinks by a whole variant
        // with nothing on screen saying so.
        for (int i = 0; i < rules.Count; i++)
            for (int j = i + 1; j < rules.Count; j++)
            {
                var (a, b) = (rules[i], rules[j]);
                if (a.Type == b.Type || a.When != b.When) continue;

                foreach (var t in a.Targets.Where(t => b.Targets.Contains(t)))
                    problems.Add($"Recipe '{r.Manifest.Id}' rules {i + 1} and {j + 1} contradict: "
                        + $"'{t.IngredientId}:{t.VariantId}' is both required and excluded when "
                        + $"'{a.When.IngredientId}:{a.When.VariantId}' is rolled, so that variant "
                        + "can never be rolled at all.");
            }
    }

    /// <summary>
    /// layerOrder and the ingredient list must name exactly the same set, each id once:
    /// generation only ever rolls layerOrder, so an ingredient missing from it is never
    /// composited, a layerOrder entry with no ingredient has nothing to roll, and a repeated
    /// entry rolls the same layer twice.
    /// </summary>
    private static void CheckLayerOrder(
        List<string> problems, LoadedRecipe r, Dictionary<string, LoadedIngredient> ingById, bool allowEmpty)
    {
        // No layers means nothing to composite: every asset would be fully transparent.
        if (!allowEmpty && r.Manifest.LayerOrder.Count == 0)
            problems.Add($"Recipe '{r.Manifest.Id}' has an empty layerOrder, so it would "
                + "generate a fully-transparent asset.");

        foreach (var layerId in r.Manifest.LayerOrder)
            if (!ingById.ContainsKey(layerId))
                problems.Add($"Recipe '{r.Manifest.Id}' layerOrder references unknown ingredient '{layerId}'.");

        // A repeated entry rolls that layer once per appearance: the asset gets two selections
        // for one trait category, its rarity is counted twice, and only the last roll is what
        // the incompatibility rules ever see. There is no reading of a repeat that makes sense,
        // so it is rejected rather than given semantics.
        foreach (var dup in Duplicates(r.Manifest.LayerOrder))
            problems.Add($"Recipe '{r.Manifest.Id}' lists ingredient '{dup}' more than once in its "
                + "layerOrder, so that layer would be rolled more than once per asset.");

        var ordered = r.Manifest.LayerOrder.ToHashSet(StringComparer.Ordinal);
        foreach (var ing in r.Ingredients)
            if (!ordered.Contains(ing.Manifest.Id))
                problems.Add($"Recipe '{r.Manifest.Id}' has ingredient '{ing.Manifest.Id}' "
                    + "that is missing from its layerOrder, so it is never rolled.");
    }

    /// <summary>The canvas-independent per-ingredient checks. <paramref name="where"/> carries the
    /// caller's context ("Ingredient 'x'" standalone, or "…in 'r'" inside a recipe).</summary>
    private static void CheckIngredient(List<string> problems, string where, LoadedIngredient ing)
    {
        if (ing.Manifest.Variants.Count == 0)
            problems.Add($"{where} has no variants.");
        double variantTotal = ing.Manifest.Variants.Sum(v => v.Weight);
        if (!double.IsFinite(variantTotal))
            problems.Add($"{where} has a non-finite total variant weight; the total must be finite.");
        else if (variantTotal <= 0)
            problems.Add($"{where} has zero total variant weight.");
        foreach (var dup in Duplicates(ing.Manifest.Variants.Select(v => v.Id)))
            problems.Add($"{where} has duplicate variant id '{dup}'.");

        // Zero is a legitimate way to shelve a variant; negative is not — see CheckCookBook.
        foreach (var v in ing.Manifest.Variants)
            if (!double.IsFinite(v.Weight))
                problems.Add($"{where} has variant '{v.Id}' with a non-finite weight ({Num(v.Weight)}); "
                    + "weights must be a finite number, zero or greater.");
            else if (v.Weight < 0)
                problems.Add($"{where} has variant '{v.Id}' with a negative weight ({Num(v.Weight)}); "
                    + "weights must be zero or greater, and zero means never rolled.");

        CheckId(problems, where, ing.Manifest.Id);
        // Keep historical DNA bytes: '=' separates ingredient from variant in the hash input.
        // Refuse ambiguous ingredient ids at authoring/generation gates, not archive reads, so an
        // old book can still be inspected and repaired. Variant ids may still contain '='.
        if (ing.Manifest.Id?.Contains('=') == true)
            problems.Add($"{where} has id '{ing.Manifest.Id}', which contains '='; DNA uses '=' "
                + "to separate ingredient and variant ids. Rename the ingredient before generating.");
        foreach (var v in ing.Manifest.Variants)
            CheckId(problems, $"{where} variant '{v.Id}'", v.Id);

        // "Type" is the pseudo trait-type an asset's Recipe is published under, in the same
        // namespace as ingredient names. An ingredient of that name merges with it in the rarity
        // table and ships rarityPct above 100. It cannot be disambiguated after the fact — on
        // extend both read back as the bare string "Type" — so it is refused up front.
        if (string.Equals(ing.Manifest.Name, Output.SetWriter.TypeTrait, StringComparison.Ordinal))
            problems.Add($"{where} is named '{Output.SetWriter.TypeTrait}', which is reserved: it is "
                + "the trait type an asset's Recipe is published under, so the two would merge in "
                + "the rarity table. Rename the ingredient.");

        CheckKind(problems, where, ing.Manifest.Kind, ing.Manifest.Colorization);
        CheckColorEntries(problems, where, ing.Manifest.Colorization);
        CheckVariantImagesPresentAndGray(problems, where, ing);
        CheckDepths(problems, where, ing);
    }

    /// <summary>
    /// A depth map whose dimensions differ from its variant's image, or whose key names no variant
    /// at all, is reported rather than thrown — the writer (<c>IngredientArchive.DepthBytesToWrite</c>)
    /// keeps its own throw as the backstop for the file it is about to write, but an in-memory
    /// mismatch reaching Save today surfaces mid-write with no Validator problem to explain it first.
    /// </summary>
    private static void CheckDepths(List<string> problems, string where, LoadedIngredient ing)
    {
        foreach (var (variantId, depth) in ing.Depths)
        {
            if (!ing.VariantImages.TryGetValue(variantId, out var img))
            {
                problems.Add($"{where} has a depth map for variant '{variantId}', which does not exist.");
                continue;
            }
            if (depth.Width != img.Width || depth.Height != img.Height)
                problems.Add($"{where} variant '{variantId}' has a depth map sized {depth.Width}x{depth.Height}, "
                    + $"but its image is {img.Width}x{img.Height}; they must match.");
        }
    }

    /// <summary>Each layer kind admits exactly one shape of colorization — see spec 4.1.</summary>
    private static void CheckKind(List<string> problems, string where, LayerKind kind, Colorization? col)
    {
        switch (kind)
        {
            case LayerKind.Custom:
                // Composited as-is; must NEVER carry a colorization.
                if (col is not null)
                    problems.Add($"{where} is custom but has a colorization; custom layers must have none.");
                break;

            case LayerKind.Static:
                // Colorized with exactly one fixed color, deterministically.
                if (col is null)
                    problems.Add($"{where} is static but has no colorization; static requires exactly one fixed color.");
                else if (col.Entries.Count != 1)
                    problems.Add($"{where} is static but has {col.Entries.Count} colorization entries; static requires exactly one fixed color.");
                else if (col.Entries[0].Fixed is null || col.Entries[0].Range is not null)
                    problems.Add($"{where} is static but its colorization entry is not a single fixed color (no ranges allowed).");
                break;

            case LayerKind.Dynamic:
                // Value-map rolled from one or more weighted entries.
                if (col is null)
                {
                    problems.Add($"{where} is dynamic but has no colorization.");
                    break;
                }

                // Spec 4.1: dynamic needs >=1 entries. Spec 5.1: non-zero total weight.
                // Without both, the roll has nothing to pick from.
                if (col.Entries.Count == 0)
                    problems.Add($"{where} is dynamic but has no colorization entries; dynamic requires at least one.");
                else
                {
                    double colorTotal = col.Entries.Sum(e => e.Weight);
                    if (!double.IsFinite(colorTotal))
                        problems.Add($"{where} has a non-finite total colorization weight; the total must be finite.");
                    else if (colorTotal <= 0)
                        problems.Add($"{where} is dynamic but its colorization entries have zero total weight.");
                }

                foreach (var entry in col.Entries)
                    if ((entry.Fixed is null) == (entry.Range is null))
                        problems.Add($"{where} has a colorization entry that must have exactly one of fixed or range.");
                break;
            default:
                problems.Add($"{where} has an undefined layer kind ({Num((int)kind)}).");
                break;
        }
    }

    /// <summary>Checks every entry's payload, whichever kind declared it.</summary>
    private static void CheckColorEntries(List<string> problems, string where, Colorization? col)
    {
        if (col is null) return;
        if (!Enum.IsDefined(col.Model))
            problems.Add($"{where} has an undefined color model ({Num((int)col.Model)}).");

        // Dna.cs and UniqueSpace.cs both floor a non-positive quantize up to 1 via Math.Max(1, q)
        // so the count-versus-generate promise stays intact — but that coercion is silent, and a
        // quantize of 0 is a plausible hand-edit or a GUI spinner bottoming out. Left unreported,
        // the author asked for one bucket width and generation silently used another. Report it
        // here instead, since Validator is the one place that decides what a legal book is.
        if (col.HueQuantize <= 0)
            problems.Add($"{where} has a hueQuantize of {col.HueQuantize}; it must be a positive "
                + "integer (the bucket width in hue degrees). A value of zero or less is silently "
                + "treated as 1 during generation, producing a far finer color space than the "
                + "author most likely intended.");
        if (col.SatQuantize <= 0)
            problems.Add($"{where} has a satQuantize of {col.SatQuantize}; it must be a positive "
                + "integer (the bucket width in saturation percent). A value of zero or less is "
                + "silently treated as 1 during generation, producing a far finer color space "
                + "than the author most likely intended.");

        foreach (var entry in col.Entries)
        {
            // Zero is a legitimate way to shelve a color entry; negative is not — see CheckCookBook.
            if (!double.IsFinite(entry.Weight))
                problems.Add($"{where} has a colorization entry with a non-finite weight "
                    + $"({Num(entry.Weight)}); weights must be a finite number, zero or greater.");
            else if (entry.Weight < 0)
                problems.Add($"{where} has a colorization entry with a negative weight "
                    + $"({Num(entry.Weight)}); weights must be zero or greater, and zero means never rolled.");

            // Ranges are sampled ascending and never wrap, so an inverted or out-of-axis range
            // is author error — the roller would silently sample nonsense.
            if (entry.Range is { } range)
                CheckRange(problems, where, range);

            // Spec 9: a color spec must carry an explicit prefix and is never guessed. Parsing
            // here is what makes `validate` catch it instead of Generate throwing FormatException later.
            if (entry.Fixed is { } spec)
            {
                try { ColorSpec.Parse(spec); }
                catch (FormatException ex)
                {
                    problems.Add($"{where} has an invalid fixed color '{spec}': {ex.Message}");
                }
            }
        }
    }

    /// <summary>Presence of every variant's image and grayscale for dynamic/static — no canvas needed.</summary>
    private static void CheckVariantImagesPresentAndGray(List<string> problems, string where, LoadedIngredient ing)
    {
        foreach (var v in ing.Manifest.Variants.DistinctBy(v => v.Id, StringComparer.Ordinal))
        {
            if (!ing.VariantImages.TryGetValue(v.Id, out var img))
            {
                problems.Add($"{where} variant '{v.Id}' has no image.");
                continue;
            }
            if (ing.Manifest.Kind != LayerKind.Custom && !IsGrayscale(img))
                problems.Add($"{where} variant '{v.Id}' is not grayscale; "
                    + "dynamic/static value-maps must have R=G=B.");
        }
    }

    /// <summary>The canvas-dependent half: every present variant image must match its recipe's
    /// effective canvas. <paramref name="what"/> names that canvas in the sentence.</summary>
    private static void CheckVariantImagesCanvas(
        List<string> problems, string where, LoadedIngredient ing, Dimensions canvas, string what)
    {
        foreach (var v in ing.Manifest.Variants.DistinctBy(v => v.Id, StringComparer.Ordinal))
        {
            if (!ing.VariantImages.TryGetValue(v.Id, out var img)) continue; // presence reported elsewhere
            if (img.Width != canvas.Width || img.Height != canvas.Height)
                problems.Add($"{where} variant '{v.Id}' has dimensions {img.Width}x{img.Height}, "
                    + $"expected {what} {canvas.Width}x{canvas.Height}.");
        }
    }

    /// <summary>
    /// Every image in the set must share one size. Without a canvas (ingredient authoring, or a
    /// recipe that states none), this is the closest reachable check: images that already differ
    /// from each other can never all be one recipe's art.
    /// </summary>
    private static void CheckUniformSize(List<string> problems, string where, IEnumerable<Image<Rgba32>> images)
    {
        var sizes = images.Select(i => (i.Width, i.Height)).Distinct().ToList();
        if (sizes.Count > 1)
        {
            string list = string.Join(", ", sizes
                .OrderBy(s => s.Width).ThenBy(s => s.Height)
                .Select(s => $"{s.Width}x{s.Height}"));
            problems.Add($"{where} has variant images of differing sizes ({list}); variant images "
                + "must match each other.");
        }
    }

    /// <summary>Every pixel must have R==G==B: dynamic/static layers are grayscale value-maps
    /// colorized at generation time, so a colored pixel here would be silently misinterpreted.</summary>
    private static bool IsGrayscale(Image<Rgba32> img)
    {
        bool gray = true;
        img.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height && gray; y++)
            {
                Span<Rgba32> row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    var p = row[x];
                    if (p.R != p.G || p.G != p.B) { gray = false; break; }
                }
            }
        });
        return gray;
    }

    /// <summary>Each id that appears more than once, in first-seen order.</summary>
    /// <summary>
    /// Ids become zip entry paths — <c>recipes/{id}.rcp</c>, <c>variants/{id}.png</c> — and the CLI
    /// resolves authoring inputs by the same <c>{id}.png</c> convention against the real filesystem.
    /// An id carrying a separator or a <c>..</c> therefore writes an archive that no longer round-trips
    /// through an ordinary unzip tool, which is a property CLAUDE.md advertises: "the custom extension
    /// is a renamed .zip, so any unzip tool can inspect it". Nothing checked, so <c>../../escape</c>
    /// validated clean and produced <c>variants/../../escape.png</c>.
    ///
    /// <para>Not exploitable inside Core — entries are read back by exact name and <c>SetReader</c>'s
    /// extraction is framework-guarded — so this is about keeping the format honest rather than a
    /// vulnerability fix.</para>
    /// </summary>
    private static void CheckId(List<string> problems, string what, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) { problems.Add($"{what} has an empty id."); return; }

        if (id.Contains("..", StringComparison.Ordinal))
            problems.Add($"{what} has id '{id}', which contains '..'; ids become file names inside the archive.");

        foreach (char c in InvalidIdChars)
            if (id.Contains(c))
            {
                problems.Add($"{what} has id '{id}', which contains '{c}'; ids become file names "
                    + "inside the archive and may not contain path separators or these characters: "
                    + new string(InvalidIdChars));
                break;
            }

        if (id.Any(char.IsControl))
            problems.Add($"{what} has id '{id}', which contains a control character.");

        // UTF-8 replaces unpaired surrogates, merging distinct in-memory ids in the DNA input.
        // Paired surrogates encode valid Unicode and remain accepted without normalization.
        for (int i = 0; i < id.Length; i++)
        {
            if (!char.IsSurrogate(id[i])) continue;
            if (char.IsSurrogatePair(id, i)) { i++; continue; }
            problems.Add($"{what} has an unpaired UTF-16 surrogate in its id; ids must contain "
                + "valid Unicode so distinct ids remain distinct in DNA.");
            break;
        }
    }

    /// <summary>Explicit rather than <c>Path.GetInvalidFileNameChars</c>: that set is
    /// platform-dependent, and an archive written on Linux has to stay readable on Windows.</summary>
    private static readonly char[] InvalidIdChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// A number as it should appear inside a problem string. Invariant, for the same reason the
    /// reports in <c>Stats/</c> are: a problem gets pasted into an issue or diffed against another
    /// machine's run, and under a comma-decimal locale the default formatting renders <c>-1.5</c>
    /// as <c>−1,5</c> — with U+2212, not an ASCII hyphen — which is neither comparable nor
    /// greppable.
    /// </summary>
    private static string Num(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static IEnumerable<string> Duplicates(IEnumerable<string> ids) =>
        ids.GroupBy(id => id, StringComparer.Ordinal)
           .Where(g => g.Count() > 1)
           .Select(g => g.Key);

    /// <summary>
    /// A colorization range must run ascending and stay on its axis. Hue is 0..360 degrees and
    /// saturation 0..100 percent, both inclusive; wrap-around is not a feature (the roller
    /// samples <c>Min + r*(Max-Min)</c>, so an inverted range walks backwards off the range).
    ///
    /// <para><b>FINITENESS IS CHECKED FIRST, AND THAT ORDER IS LOAD-BEARING.</b> Every comparison
    /// below is FALSE for <c>NaN</c> — <c>NaN &gt; NaN</c>, <c>NaN &lt; 0</c> and <c>NaN &gt; 360</c>
    /// alike — so a range carrying one used to pass all four checks and validate clean. This file
    /// already knows the trap: <c>WeightedRoller.Prepare</c> comments it in two places and
    /// every weight and absent-percent here is guarded, and a range was the one axis it was never
    /// applied to. A non-finite endpoint reaches <c>ColorRoller.Roll</c>, which samples it into a
    /// non-finite hue, which <c>ColorBuckets</c> then folds into a bucket by a floating-point
    /// conversion — so the book cooks, and what it produces is decided by a saturating cast rather
    /// than by anything the author wrote.</para>
    /// </summary>
    private static void CheckRange(List<string> problems, string where, ColorRange range)
    {
        // Reported once for the whole range rather than per endpoint: all four come from one JSON
        // object, and a book that says "NaN" says it because the object is wrong, not the number.
        if (!double.IsFinite(range.HueMin) || !double.IsFinite(range.HueMax)
            || !double.IsFinite(range.SatMin) || !double.IsFinite(range.SatMax))
        {
            problems.Add($"{where} has a colorization range with a non-finite endpoint "
                + $"(hue {Num(range.HueMin)}..{Num(range.HueMax)}, "
                + $"sat {Num(range.SatMin)}..{Num(range.SatMax)}); every endpoint must be a finite "
                + "number. Nothing below this line can judge one: every comparison against NaN is "
                + "false, so an unchecked range would be reported as being on its axis and running "
                + "ascending.");
            return;
        }

        if (range.HueMin > range.HueMax)
            problems.Add($"{where} has a colorization range whose hueMin ({Num(range.HueMin)}) is "
                + $"greater than its hueMax ({Num(range.HueMax)}); ranges do not wrap around.");
        if (range.SatMin > range.SatMax)
            problems.Add($"{where} has a colorization range whose satMin ({Num(range.SatMin)}) is "
                + $"greater than its satMax ({Num(range.SatMax)}); ranges do not wrap around.");

        if (range.HueMin < 0 || range.HueMin > 360 || range.HueMax < 0 || range.HueMax > 360)
            problems.Add($"{where} has a colorization hue range {Num(range.HueMin)}..{Num(range.HueMax)} "
                + "outside the hue axis 0..360.");
        if (range.SatMin < 0 || range.SatMin > 100 || range.SatMax < 0 || range.SatMax > 100)
            problems.Add($"{where} has a colorization sat range {Num(range.SatMin)}..{Num(range.SatMax)} "
                + "outside the saturation axis 0..100.");
    }
}
