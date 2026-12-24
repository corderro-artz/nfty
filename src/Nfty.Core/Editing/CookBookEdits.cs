using Nfty.Core.Formats;
using Nfty.Core.Model;

namespace Nfty.Core.Editing;

/// <summary>
/// Splices an edited ingredient back into a loaded cookbook. Returns a new graph that reuses the
/// existing image objects plus the new ingredient's — it disposes nothing, so the caller manages the
/// lifetime of whatever it replaces.
/// </summary>
public static class CookBookEdits
{
    // Legacy art-only draft edits may be temporarily incomplete. Validate the item domain only.
    // Future owners cannot be "fixed" by deleting their unsupported block with an older editor.
    private static LoadedCookBook Checked(LoadedCookBook before, LoadedCookBook result)
    {
        static IEnumerable<ItemMetadataBlock> Blocks(LoadedCookBook b) => b.Recipes.SelectMany(r =>
            r.Ingredients.SelectMany(i => i.Manifest.Variants.Select(v => v.ItemMetadata).Prepend(i.Manifest.ItemMetadata))
                .Prepend(r.Manifest.ItemMetadata)).Prepend(b.Manifest.ItemMetadata).OfType<ItemMetadataBlock>();
        // Inspect the *source* even when edits remove a subtree. Otherwise the candidate can
        // look perfectly current precisely because its unreadable owner was discarded.
        RequireCurrentVersions(before);
        RequireCurrentVersions(result);
        RequireUniqueEntries(result.Recipes.Select(r => r.Manifest.Id), "recipe");
        foreach (var recipe in result.Recipes)
        {
            RequireUniqueEntries(recipe.Ingredients.Select(i => i.Manifest.Id), "ingredient");
            foreach (var layer in recipe.Ingredients) IngredientArchive.EnsureUniqueVariantIds(layer.Manifest);
        }
        if (Blocks(before).Any(b => b.Format is not (null or 1)))
            throw new InvalidDataException("A future metadata grammar cannot be edited.");
        return Blocks(result).Any() ? MetadataEdits.Validated(result) : result;
    }

    private static void RequireCurrentVersions(LoadedCookBook graph)
    {
        UnsupportedSchemaVersionException.Require(graph.Manifest);
        foreach (var r in graph.Recipes)
        {
            UnsupportedSchemaVersionException.Require(r.Manifest);
            foreach (var i in r.Ingredients) UnsupportedSchemaVersionException.Require(i.Manifest);
        }
    }

    private static void RequireUniqueEntries(IEnumerable<string> ids, string kind)
    {
        var seen = new HashSet<string>(ArchiveInputBudget.MemberComparer);
        foreach (var id in ids)
            if (!AuthoringContract.IsMemberId(id, kind) || !seen.Add(id))
                throw new InvalidDataException($"An invalid or duplicate {kind} ID cannot form a distinct archive member.");
    }

    private static void AssertNotDropped(IngredientManifest? before, IngredientManifest next)
    {
        if (before is null) return;
        if (before.ItemMetadata is not null && next.ItemMetadata is null)
            throw new InvalidDataException("Replacing this ingredient would discard its metadata. Use a whole-block clear.");
        var previous = before.Variants.Where(v => v.ItemMetadata is not null).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        if (next.Variants.Any(v => v.ItemMetadata is null && previous.Contains(v.Id)))
            throw new InvalidDataException("Replacing this variant would discard its metadata. Use a whole-block clear.");
    }

    /// <summary>Returns a book with one ingredient replaced or added.</summary>
    /// <exception cref="KeyNotFoundException">No recipe has <paramref name="recipeId"/>.</exception>
    /// <param name="book">The book to edit.</param>
    /// <param name="recipeId">Which recipe owns the layer.</param>
    /// <param name="ingredient">The replacement.</param>
    /// <returns>A NEW graph SHARING the previous book's images, which is why the session
    /// swaps it in with <c>Replace</c> rather than <c>Open</c> — disposing the old book would
    /// dispose images the new one still points at.</returns>
    public static LoadedCookBook UpsertIngredient(LoadedCookBook book, string recipeId, LoadedIngredient ingredient)
    {
        if (!book.Recipes.Any(r => r.Manifest.Id == recipeId))
            throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");

        var recipes = book.Recipes.Select(r =>
        {
            if (r.Manifest.Id != recipeId) return r;

            AssertNotDropped(r.Ingredients.FirstOrDefault(i => i.Manifest.Id == ingredient.Manifest.Id)?.Manifest, ingredient.Manifest);
            var ings = r.Ingredients
                .Where(i => i.Manifest.Id != ingredient.Manifest.Id)
                .Append(ingredient)
                .ToList();

            var order = r.Manifest.LayerOrder.Contains(ingredient.Manifest.Id)
                ? r.Manifest.LayerOrder
                : r.Manifest.LayerOrder.Append(ingredient.Manifest.Id).ToList();

            return new LoadedRecipe { Manifest = r.Manifest with { LayerOrder = order }, Ingredients = ings };
        }).ToList();

        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest,
            Recipes = recipes,
            SourceSha256 = book.SourceSha256
        });
    }

    /// <summary>
    /// A recipe manifest with one layer gone: out of <c>layerOrder</c>, its absent chance dropped, and
    /// every rule that names it (as trigger or target) dropped with it. Leaving either behind writes a
    /// book <c>Validator</c> refuses - a chance for a layer the recipe does not stack, a rule naming
    /// an unknown ingredient - so removal is one operation here rather than three for each caller.
    /// </summary>
    /// <param name="manifest">The recipe manifest to edit.</param>
    /// <param name="ingredientId">The layer to take out.</param>
    /// <returns>The edited manifest; the input is unchanged.</returns>
    public static RecipeManifest WithoutLayer(RecipeManifest manifest, string ingredientId)
    {
        UnsupportedSchemaVersionException.Require(manifest);
        var absent = manifest.AbsentPercent?
            .Where(kv => kv.Key != ingredientId)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        return manifest with
        {
            LayerOrder = manifest.LayerOrder.Where(id => id != ingredientId).ToList(),
            Rules = manifest.Rules
                .Where(rule => rule.When.IngredientId != ingredientId
                    && rule.Targets.All(t => t.IngredientId != ingredientId))
                .ToList(),
            AbsentPercent = absent is { Count: > 0 } ? absent : null,
        };
    }

    /// <summary>Removes an ingredient from a recipe (dropping it from the layer order, its absent
    /// chance and the rules that name it too). Reuses every
    /// surviving image; the caller owns the removed ingredient's images.</summary>
    /// <param name="book">The book to edit; not modified.</param>
    /// <param name="recipeId">Id of the recipe that holds the ingredient.</param>
    /// <param name="ingredientId">Id of the ingredient (layer) to remove.</param>
    /// <returns>A new book without the layer; every surviving image is shared with <paramref name="book"/>.</returns>
    /// <exception cref="KeyNotFoundException">No recipe has <paramref name="recipeId"/>, or that recipe has no such ingredient.</exception>
    public static LoadedCookBook RemoveIngredient(LoadedCookBook book, string recipeId, string ingredientId)
    {
        var recipe = book.Recipes.FirstOrDefault(r => r.Manifest.Id == recipeId)
            ?? throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");
        if (recipe.Ingredients.All(i => i.Manifest.Id != ingredientId))
            throw new KeyNotFoundException($"No ingredient '{ingredientId}' in recipe '{recipeId}'.");

        var recipes = book.Recipes.Select(r =>
        {
            if (r.Manifest.Id != recipeId) return r;
            var ings = r.Ingredients.Where(i => i.Manifest.Id != ingredientId).ToList();
            return new LoadedRecipe { Manifest = WithoutLayer(r.Manifest, ingredientId), Ingredients = ings };
        }).ToList();

        return Checked(book, new LoadedCookBook { Manifest = book.Manifest, Recipes = recipes, SourceSha256 = book.SourceSha256 });
    }

    /// <summary>
    /// Moves one of a recipe's layers to a depth, shifting the layers it passes. Depth is the 1-based
    /// position in <c>layerOrder</c>, bottom-first — see <see cref="LayerDepth"/>, which does the
    /// reordering and whose clamping rules apply here unchanged.
    /// </summary>
    /// <param name="book">The book to edit.</param>
    /// <param name="recipeId">Which recipe owns the layer.</param>
    /// <param name="ingredientId">The layer to move.</param>
    /// <param name="toDepth">The 1-based depth to move it to; clamped to the stack rather than rejected.</param>
    /// <returns>A NEW graph SHARING every image with the previous book — only one recipe's manifest
    /// differs, and only in the order of its layer ids. Nothing is disposed.</returns>
    /// <exception cref="KeyNotFoundException">No such recipe, or no such ingredient in it.</exception>
    public static LoadedCookBook MoveLayer(
        LoadedCookBook book, string recipeId, string ingredientId, int toDepth)
    {
        var recipe = book.Recipes.FirstOrDefault(r => r.Manifest.Id == recipeId)
            ?? throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");
        if (recipe.Ingredients.All(i => i.Manifest.Id != ingredientId))
            throw new KeyNotFoundException($"No ingredient '{ingredientId}' in recipe '{recipeId}'.");

        var recipes = book.Recipes.Select(r => r.Manifest.Id != recipeId ? r : new LoadedRecipe
        {
            Manifest = LayerDepth.MoveTo(r.Manifest, ingredientId, toDepth),
            // Reused wholesale: the ingredient collection has no order of its own that matters —
            // layerOrder is what generation walks — so a move rewrites nothing but that one list.
            Ingredients = r.Ingredients,
        }).ToList();

        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest,
            Recipes = recipes,
            SourceSha256 = book.SourceSha256,
        });
    }

    /// <summary>
    /// Applies an edit to one recipe's MANIFEST, leaving its ingredients and every image alone.
    /// </summary>
    /// <param name="book">The book to edit.</param>
    /// <param name="recipeId">Which recipe.</param>
    /// <param name="edit">The manifest edit — one of the <see cref="RuleEdits"/> methods, or
    /// anything else pure. Taking the function rather than the finished manifest is what keeps the
    /// caller from having to hand-splice a recipe back into a book, which is the step every one of
    /// these methods exists to stop being written twice.</param>
    /// <returns>A NEW graph SHARING every image the old one held, like the rest of this class — so a
    /// caller swaps it in rather than disposing the book it replaces.</returns>
    /// <exception cref="KeyNotFoundException">No such recipe.</exception>
    public static LoadedCookBook EditRecipeManifest(
        LoadedCookBook book, string recipeId, Func<RecipeManifest, RecipeManifest> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (!book.Recipes.Any(r => r.Manifest.Id == recipeId))
            throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");

        var recipes = book.Recipes.Select(r =>
        {
            if (r.Manifest.Id != recipeId) return r;
            var next = edit(r.Manifest);
            if (!ReferenceEquals(next.ItemMetadata, r.Manifest.ItemMetadata))
                throw new InvalidDataException("Recipe identity edits must retain the authored block. Use MetadataEdits for an explicit metadata edit.");
            return new LoadedRecipe { Manifest = next, Ingredients = r.Ingredients };
        }).ToList();

        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest,
            Recipes = recipes,
            SourceSha256 = book.SourceSha256,
        });
    }

    /// <summary>Adds a recipe to a cookbook (or replaces one with the same id) and sets its selection
    /// weight. Reuses every other recipe/image by reference; disposes nothing.</summary>
    /// <param name="book">The book to edit; not modified.</param>
    /// <param name="recipe">The recipe to add, or to put in place of the one with the same id.</param>
    /// <param name="weight">The recipe's selection weight in the book.</param>
    /// <returns>A new book holding <paramref name="recipe"/> with <paramref name="weight"/>; every other recipe is shared.</returns>
    public static LoadedCookBook UpsertRecipe(LoadedCookBook book, LoadedRecipe recipe, double weight)
    {
        if (book.TryRecipe(recipe.Manifest.Id, out var previous))
        {
            if (previous.Manifest.ItemMetadata is not null && recipe.Manifest.ItemMetadata is null)
                throw new InvalidDataException("Replacing this recipe would discard its metadata. Use a whole-block clear.");
            foreach (var i in recipe.Ingredients)
                if (previous.TryIngredient(i.Manifest.Id, out var old)) AssertNotDropped(old.Manifest, i.Manifest);
        }
        var recipes = book.Recipes.Where(r => r.Manifest.Id != recipe.Manifest.Id).Append(recipe).ToList();
        var weights = book.Manifest.RecipeWeights
            .Where(kv => kv.Key != recipe.Manifest.Id)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        weights[recipe.Manifest.Id] = weight;
        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest with { RecipeWeights = weights },
            Recipes = recipes,
            SourceSha256 = book.SourceSha256,
        });
    }

    /// <summary>
    /// Removes one variant from an ingredient.
    /// </summary>
    /// <remarks>
    /// <para>Reuses every surviving image; the caller owns the removed one, exactly as
    /// <see cref="RemoveIngredient"/> leaves the removed subtree in the caller's ownership.</para>
    /// <para>It REFUSES to empty an ingredient. A layer with no variants has nothing to roll, and
    /// <c>Validator</c> reports it as a problem - so a book saved that way is broken from then on,
    /// reported on a screen nowhere near the delete. A front-end is expected to gray the control as
    /// well; this is the backstop that makes the rule true of the operation rather than true of
    /// whichever caller remembered it.</para>
    /// </remarks>
    /// <param name="book">The book to edit.</param>
    /// <param name="recipeId">The recipe holding the layer.</param>
    /// <param name="ingredientId">The layer holding the variant.</param>
    /// <param name="variantId">The variant to remove.</param>
    /// <returns>A book with that variant gone.</returns>
    /// <exception cref="KeyNotFoundException">No such recipe, ingredient or variant.</exception>
    /// <exception cref="InvalidOperationException">It is the ingredient's only variant, or a rule
    /// references it as a trigger or target. Edit or remove that rule before deleting the variant.</exception>
    public static LoadedCookBook RemoveVariant(LoadedCookBook book, string recipeId,
        string ingredientId, string variantId)
    {
        var recipe = book.Recipes.FirstOrDefault(r => r.Manifest.Id == recipeId)
            ?? throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");
        var ingredient = recipe.Ingredients.FirstOrDefault(i => i.Manifest.Id == ingredientId)
            ?? throw new KeyNotFoundException($"No ingredient '{ingredientId}' in recipe '{recipeId}'.");
        if (ingredient.Manifest.Variants.All(v => v.Id != variantId))
            throw new KeyNotFoundException($"No variant '{variantId}' in ingredient '{ingredientId}'.");
        if (ingredient.Manifest.Variants.Count <= 1)
            throw new InvalidOperationException(
                $"'{ingredient.Manifest.Name}' has one variant left. A layer with none has nothing "
                + "to roll; delete the layer instead.");

        var removed = new RuleTarget(ingredientId, variantId);
        for (int i = 0; i < recipe.Manifest.Rules.Count; i++)
        {
            var rule = recipe.Manifest.Rules[i];
            string? reference = rule.When == removed ? "trigger"
                : rule.Targets.Contains(removed) ? "target" : null;
            if (reference is not null)
                throw new InvalidOperationException(
                    FormattableString.Invariant($"Cannot delete variant '{ingredientId}:{variantId}': recipe '{recipeId}' rule {i + 1} ")
                    + $"references it as a {reference}. Edit or remove that rule first.");
        }

        var variants = ingredient.Manifest.Variants.Where(v => v.Id != variantId).ToList();
        var images = ingredient.VariantImages
            .Where(kv => kv.Key != variantId)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var depths = ingredient.Depths
            .Where(kv => kv.Key != variantId)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var trimmed = new LoadedIngredient
        {
            Manifest = ingredient.Manifest with { Variants = variants },
            VariantImages = images,
            Depths = depths,
        };

        var recipes = book.Recipes.Select(r =>
        {
            if (r.Manifest.Id != recipeId) return r;
            var ings = r.Ingredients.Select(i => i.Manifest.Id == ingredientId ? trimmed : i).ToList();
            return new LoadedRecipe { Manifest = r.Manifest, Ingredients = ings };
        }).ToList();

        return Checked(book, new LoadedCookBook { Manifest = book.Manifest, Recipes = recipes, SourceSha256 = book.SourceSha256 });
    }

    /// <summary>
    /// Moves one recipe to a position in the book's listing, shifting the recipes it passes.
    /// </summary>
    /// <param name="book">The book to edit.</param>
    /// <param name="recipeId">The recipe to move.</param>
    /// <param name="toIndex">Where to put it, 0-based; clamped to the list rather than rejected, so
    /// nudging the first or last recipe off the end is a no-op exactly as
    /// <see cref="LayerDepth.MoveTo"/> makes it one for a layer.</param>
    /// <returns>A NEW graph SHARING every image with the previous book. Only the manifest's
    /// <see cref="CookBookManifest.RecipeOrder"/> and the order of <c>Recipes</c> differ. Nothing is
    /// disposed.</returns>
    /// <exception cref="KeyNotFoundException">No such recipe.</exception>
    /// <remarks>
    /// <para>THIS CHANGES NOTHING ABOUT WHAT A COOK PRODUCES, and that is the whole difference
    /// between it and <see cref="MoveLayer"/> one level down. <c>WeightedRoller.Prepare</c> sorts
    /// its keys ordinally before building the cumulative table, so which Recipe a random number
    /// lands on is decided by the ids and their weights and never by the listing; a layer move, by
    /// contrast, moves which RNG draw reaches which layer and produces a different collection from
    /// the same seed. A reader who knows the layer rule would reasonably assume this one reorders
    /// their assets too. It does not.</para>
    ///
    /// <para>The order is written WHOLE rather than as a patch — every id in the book, in the new
    /// order — so the field never describes a partial listing that the reader has to merge with a
    /// fallback to interpret.</para>
    /// </remarks>
    public static LoadedCookBook MoveRecipe(LoadedCookBook book, string recipeId, int toIndex)
    {
        ArgumentNullException.ThrowIfNull(book);
        int from = -1;
        for (int i = 0; i < book.Recipes.Count; i++)
            if (string.Equals(book.Recipes[i].Manifest.Id, recipeId, StringComparison.Ordinal)) from = i;
        if (from < 0)
            throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");

        int to = Math.Clamp(toIndex, 0, book.Recipes.Count - 1);
        var recipes = book.Recipes.ToList();
        var moved = recipes[from];
        recipes.RemoveAt(from);
        recipes.Insert(to, moved);

        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest with
            {
                RecipeOrder = recipes.Select(r => r.Manifest.Id).ToArray(),
            },
            Recipes = recipes,
            SourceSha256 = book.SourceSha256,
        });
    }

    /// <summary>
    /// Edits the book's identity: its own name, the marketplace-facing collection record, and the
    /// intended supply. Nothing else in the manifest moves.
    /// </summary>
    /// <param name="book">The book to edit.</param>
    /// <param name="name">The book's display name (what the titlebar, tree and recents show).</param>
    /// <param name="collection">What <c>SetWriter</c> publishes: the collection name that prefixes
    /// every asset, plus description and symbol.</param>
    /// <param name="targetSupply">How many assets the author intends to mint, or null for no commitment.</param>
    /// <returns>A NEW graph SHARING every image and recipe with the previous book. Nothing is
    /// disposed. Nothing is validated either: <c>Validator</c> is the one place that decides what a
    /// legal book is, and the caller runs it before writing.</returns>
    /// <remarks>None of these fields is read by a roll, so this can never change what a seed
    /// produces.</remarks>
    public static LoadedCookBook EditIdentity(
        LoadedCookBook book, string name, Collection collection, int? targetSupply)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(collection);
        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest with { Name = name, Collection = collection, TargetSupply = targetSupply },
            Recipes = book.Recipes,
            SourceSha256 = book.SourceSha256,
        });
    }

    /// <summary>
    /// Sets one recipe's selection weight in the book. Zero shelves the recipe: it stays in the book
    /// and the roll skips it.
    /// </summary>
    /// <param name="book">The book to edit.</param>
    /// <param name="recipeId">Which recipe.</param>
    /// <param name="weight">The new weight. Not validated here; <c>Validator</c> reports a negative one.</param>
    /// <returns>A NEW graph SHARING every image. Nothing is disposed.</returns>
    /// <remarks>UNLIKE an identity edit, this DOES change which assets a seed produces: the weight is
    /// part of the roll's cumulative table.</remarks>
    /// <exception cref="KeyNotFoundException">No such recipe.</exception>
    public static LoadedCookBook SetRecipeWeight(LoadedCookBook book, string recipeId, double weight)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (book.Recipes.All(r => r.Manifest.Id != recipeId))
            throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");
        var weights = book.Manifest.RecipeWeights.ToDictionary(kv => kv.Key, kv => kv.Value);
        weights[recipeId] = weight;
        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest with { RecipeWeights = weights },
            Recipes = book.Recipes,
            SourceSha256 = book.SourceSha256,
        });
    }

    /// <summary>Replaces the swatches the book carries.</summary>
    /// <param name="book">The book to edit.</param>
    /// <param name="swatches">Prefixed color specs (<c>hex:d6249f</c>), in order. An empty list stores
    /// null ("the book has never saved a palette") rather than an empty array, so a book with no
    /// swatches is written the way every book before the field was.</param>
    /// <returns>A NEW graph SHARING every image. Nothing is disposed.</returns>
    public static LoadedCookBook SetPalette(LoadedCookBook book, IReadOnlyList<string> swatches)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(swatches);
        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest with { Palette = swatches.Count == 0 ? null : swatches.ToArray() },
            Recipes = book.Recipes,
            SourceSha256 = book.SourceSha256,
        });
    }

    /// <summary>Removes a recipe from a cookbook (and its selection-weight entry). Reuses every surviving
    /// image; the caller owns the removed recipe's ingredient images.</summary>
    /// <param name="book">The book to edit; not modified.</param>
    /// <param name="recipeId">Id of the recipe to remove.</param>
    /// <returns>A new book without the recipe or its weight entry.</returns>
    /// <exception cref="KeyNotFoundException">No recipe has <paramref name="recipeId"/>.</exception>
    public static LoadedCookBook RemoveRecipe(LoadedCookBook book, string recipeId)
    {
        if (book.Recipes.All(r => r.Manifest.Id != recipeId))
            throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");

        var recipes = book.Recipes.Where(r => r.Manifest.Id != recipeId).ToList();
        var weights = book.Manifest.RecipeWeights.Where(kv => kv.Key != recipeId)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        return Checked(book, new LoadedCookBook
        {
            Manifest = book.Manifest with { RecipeWeights = weights },
            Recipes = recipes,
            SourceSha256 = book.SourceSha256,
        });
    }
    /// <summary>
    /// Sets (or clears) one recipe's own canvas.
    /// </summary>
    /// <remarks>
    /// <para>nfty never resizes art, so the change is REFUSED when any variant of the recipe would
    /// not match the new effective canvas. That covers both directions: stating a size the art is
    /// not, and clearing back to the book's default (<paramref name="canvas"/> null) when the art is
    /// not the default size. An empty recipe — no variant images — changes freely.</para>
    /// <para>The value is stored as given: a canvas equal to the book's default is kept explicit.
    /// A caller that means "the default" passes null.</para>
    /// </remarks>
    /// <param name="book">The book to edit; not modified.</param>
    /// <param name="recipeId">The recipe whose canvas changes.</param>
    /// <param name="canvas">The recipe's own canvas, or null to use the book's default.</param>
    /// <returns>A new book SHARING every image of the old one, like the rest of this class.</returns>
    /// <exception cref="KeyNotFoundException">No recipe has <paramref name="recipeId"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="canvas"/> is not positive on
    /// both sides, or exceeds <see cref="Dimensions.MaxPixels"/>.</exception>
    /// <exception cref="InvalidOperationException">The recipe holds art of another size; the
    /// message names the recipe, both sizes, and why.</exception>
    public static LoadedCookBook SetRecipeCanvas(LoadedCookBook book, string recipeId, Dimensions? canvas)
    {
        ArgumentNullException.ThrowIfNull(book);
        var recipe = book.Recipes.FirstOrDefault(r => r.Manifest.Id == recipeId)
            ?? throw new KeyNotFoundException($"No recipe '{recipeId}' in cookbook '{book.Manifest.Id}'.");

        if (canvas is { } c && (c.Width <= 0 || c.Height <= 0 || (long)c.Width * c.Height > Dimensions.MaxPixels))
            throw new ArgumentOutOfRangeException(nameof(canvas),
                $"A canvas of {c.Width}x{c.Height} is not possible: both sides must be positive and the "
                + $"area at most {Dimensions.MaxPixels.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} pixels.");

        var target = canvas ?? book.Manifest.Canvas;
        var off = recipe.Ingredients
            .SelectMany(i => i.VariantImages.Values)
            .FirstOrDefault(img => img.Width != target.Width || img.Height != target.Height);
        if (off is not null)
        {
            var size = new Dimensions(off.Width, off.Height);
            string to = canvas is null
                ? $"go back to the CookBook's default {target.Width}x{target.Height}"
                : $"become {target.Width}x{target.Height}";
            throw new InvalidOperationException(
                $"Recipe '{recipe.Manifest.Name}' holds art at {size.Width}x{size.Height}, so its canvas "
                + $"cannot {to}: nfty never resizes art. Remove its layers first.");
        }

        return EditRecipeManifest(book, recipeId, m => m with { Canvas = canvas });
    }

    /// <summary>
    /// Adopts a recipe joining a book at its art's own size, so a loose part of any size joins
    /// without a picture being touched.
    /// </summary>
    /// <remarks>
    /// <para>A recipe that states a canvas keeps it. One that states none, whose variant images
    /// all share one size different from the book's default, gets <see cref="RecipeManifest.Canvas"/>
    /// stamped to that size. Art equal to the default stamps nothing (the book stays override-free),
    /// and art that does not share one size — or no art at all — stamps nothing either: the
    /// <c>Validator</c> reports the first, and the second fits any canvas.</para>
    /// <para>The returned recipe SHARES <paramref name="incoming"/>'s ingredients (and their
    /// images): dispose one of the two, never both.</para>
    /// </remarks>
    /// <param name="book">The book the recipe joins; read for its default canvas only.</param>
    /// <param name="incoming">The recipe being added.</param>
    /// <returns>The recipe to add, and the size stamped onto it — null when nothing was stamped,
    /// so a caller can say "adopted at WxH" exactly when it happened.</returns>
    public static (LoadedRecipe Recipe, Dimensions? Adopted) AdoptCanvas(LoadedCookBook book, LoadedRecipe incoming)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Manifest.Canvas is not null) return (incoming, null);
        if (ArtSize(incoming) is not { } size) return (incoming, null);
        if (size == book.Manifest.Canvas) return (incoming, null);
        var adopted = new LoadedRecipe
        {
            Manifest = incoming.Manifest with { Canvas = size },
            Ingredients = incoming.Ingredients,
        };
        return (adopted, size);
    }

    /// <summary>The one size every variant image of a recipe shares, or null when it holds no
    /// images or they differ.</summary>
    private static Dimensions? ArtSize(LoadedRecipe recipe)
    {
        var sizes = recipe.Ingredients
            .SelectMany(i => i.VariantImages.Values)
            .Select(img => new Dimensions(img.Width, img.Height))
            .Distinct()
            .Take(2)
            .ToList();
        return sizes.Count == 1 ? sizes[0] : null;
    }
}
