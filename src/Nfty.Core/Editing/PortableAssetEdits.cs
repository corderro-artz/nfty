using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Editing;

/// <summary>Standalone recipe and ingredient reuse. Extraction returns owned artwork; assembling an imported graph
/// borrows its sources as in CookBookEdits. No archive IO or schema consent dialog is implicit.</summary>
public static class PortableAssetEdits
{
    /// <summary>Package one ingredient with precisely the declarations its local writes and variants reference.</summary>
    /// <param name="book">Source and authoritative registry.</param>
    /// <param name="recipeId">Owning recipe ID.</param>
    /// <param name="ingredientId">Layer ID within that recipe.</param>
    /// <returns>Independently disposable ingredient with the portable registry on its root only.</returns>
    public static LoadedIngredient ExtractIngredient(LoadedCookBook book, string recipeId, string ingredientId)
    {
        UnsupportedSchemaVersionException.Require(book.Manifest);
        MetadataEdits.Validated(book);
        var recipe = book.Recipe(recipeId);
        UnsupportedSchemaVersionException.Require(recipe.Manifest);
        var layer = recipe.Ingredient(ingredientId);
        UnsupportedSchemaVersionException.Require(layer.Manifest);
        var block = PortableRoot(book, layer.Manifest.ItemMetadata, Blocks(layer));
        var output = MetadataEdits.Layer(layer, layer.Manifest with { ItemMetadata = block });
        MetadataEdits.Check(ItemSchemaValidator.ValidateStandalone(output.Manifest));
        return CloneArtwork(output);
    }

    /// <summary>Package a recipe and every nested owner with exactly its referenced schema slice.</summary>
    /// <param name="book">Source and authoritative registry.</param>
    /// <param name="recipeId">Recipe ID to extract.</param>
    /// <returns>Independently disposable recipe, with cloned artwork.</returns>
    public static LoadedRecipe ExtractRecipe(LoadedCookBook book, string recipeId)
    {
        UnsupportedSchemaVersionException.Require(book.Manifest);
        MetadataEdits.Validated(book);
        var recipe = book.Recipe(recipeId);
        UnsupportedSchemaVersionException.Require(recipe.Manifest);
        foreach (var layer in recipe.Ingredients) UnsupportedSchemaVersionException.Require(layer.Manifest);
        var block = PortableRoot(book, recipe.Manifest.ItemMetadata,
            recipe.Ingredients.SelectMany(Blocks).Prepend(recipe.Manifest.ItemMetadata));
        var output = new LoadedRecipe { Manifest = recipe.Manifest with { ItemMetadata = block }, Ingredients = recipe.Ingredients };
        MetadataEdits.Check(ItemSchemaValidator.ValidateStandalone(PeekedRecipe.Of(output)));
        var owned = new List<LoadedIngredient>();
        try
        {
            foreach (var layer in output.Ingredients) owned.Add(CloneArtwork(layer));
            return new LoadedRecipe { Manifest = output.Manifest, Ingredients = owned };
        }
        catch
        {
            foreach (var layer in owned) layer.Dispose();
            throw;
        }
    }

    private static LoadedIngredient CloneArtwork(LoadedIngredient source)
    {
        var images = new Dictionary<string, Image<Rgba32>>(StringComparer.Ordinal);
        try
        {
            foreach (var (id, pixels) in source.VariantImages) images.Add(id, pixels.Clone());
            return new LoadedIngredient { Manifest = source.Manifest with { Variants = source.Manifest.Variants.ToArray() },
                VariantImages = images, Depths = source.Depths.ToDictionary(StringComparer.Ordinal) };
        }
        catch
        {
            foreach (var pixels in images.Values) pixels.Dispose();
            throw;
        }
    }

    private static IEnumerable<ItemMetadataBlock?> Blocks(LoadedIngredient layer) =>
        layer.Manifest.Variants.Select(v => v.ItemMetadata).Prepend(layer.Manifest.ItemMetadata);

    private static ItemMetadataBlock? PortableRoot(LoadedCookBook book, ItemMetadataBlock? owner,
        IEnumerable<ItemMetadataBlock?> blocks)
    {
        var refs = new SortedSet<string>(StringComparer.Ordinal);
        bool rich = false;
        foreach (var b in blocks.OfType<ItemMetadataBlock>())
        {
            rich = true;
            refs.UnionWith(b.Values?.Keys ?? []);
            refs.UnionWith(b.Requires ?? []);
            foreach (var p in (b.Overrides ?? []).Concat((b.Traits ?? []).Select(t => t.Path)))
                refs.Add(ItemSchemaValidator.Pointer(p, "/")[0]); // source passed shared validation above
        }
        if (!rich) return null;
        var source = book.Manifest.ItemMetadata?.Schemas ?? ItemSchemaValidator.EmptySchemas;
        return (owner ?? new()) with { Format = 1, Schemas = refs.ToDictionary(id => id, id => source[id], StringComparer.Ordinal) };
    }

    /// <summary>Check full schema compatibility and list IDs requiring explicit author approval.</summary>
    /// <param name="book">Destination registry.</param>
    /// <param name="portable">Standalone ingredient; review the corresponding definitions on its root.</param>
    /// <returns>Ordinal missing IDs, or throws for invalid or conflicting declarations.</returns>
    public static IReadOnlyList<string> MissingSchemas(LoadedCookBook book, LoadedIngredient portable)
    {
        MetadataEdits.Check(ItemSchemaValidator.ValidateStandalone(portable.Manifest));
        return Compare(book, portable.Manifest.ItemMetadata);
    }

    /// <summary>Check full schema compatibility and list IDs requiring explicit author approval.</summary>
    /// <param name="book">Destination registry.</param>
    /// <param name="portable">Standalone recipe whose immutable declarations are being reviewed.</param>
    /// <returns>Ordinal missing IDs, or throws for invalid or conflicting declarations.</returns>
    public static IReadOnlyList<string> MissingSchemas(LoadedCookBook book, LoadedRecipe portable)
    {
        MetadataEdits.Check(ItemSchemaValidator.ValidateStandalone(PeekedRecipe.Of(portable)));
        return Compare(book, portable.Manifest.ItemMetadata);
    }

    private static string[] Compare(LoadedCookBook book, ItemMetadataBlock? portable)
    {
        UnsupportedSchemaVersionException.Require(book.Manifest);
        var source = portable?.Schemas ?? ItemSchemaValidator.EmptySchemas;
        var target = book.Manifest.ItemMetadata?.Schemas ?? ItemSchemaValidator.EmptySchemas;
        var common = source.Where(p => target.ContainsKey(p.Key)).ToDictionary(StringComparer.Ordinal);
        MetadataEdits.Check(ItemSchemaValidator.ValidateImport(common, target, "/"));
        return source.Keys.Except(target.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Assemble a new layer without overwriting an existing owner or implicitly authorizing schemas.</summary>
    /// <param name="book">Destination (not changed).</param>
    /// <param name="recipeId">Target recipe.</param>
    /// <param name="portable">Validated source. Keep alive while the result uses its pixels.</param>
    /// <param name="approvedMissing">Exact missing ID list approved for these immutable source declarations.</param>
    /// <returns>Validated assembled graph with a shared book registry.</returns>
    public static LoadedCookBook ImportIngredient(LoadedCookBook book, string recipeId, LoadedIngredient portable,
        IReadOnlyCollection<string> approvedMissing)
    {
        var r = book.Recipe(recipeId);
        if (r.TryIngredient(portable.Manifest.Id, out _)) throw new InvalidDataException("Import would replace an existing ingredient ID.");
        var missing = MissingSchemas(book, portable);
        var root = Registry(book, portable.Manifest.ItemMetadata, missing, approvedMissing);
        var embedded = MetadataEdits.Layer(portable, portable.Manifest with { ItemMetadata = Inherit(portable.Manifest.ItemMetadata) });
        ValidateArt(embedded, r.Manifest.Canvas ?? book.Manifest.Canvas);
        return CookBookEdits.UpsertIngredient(root, recipeId, embedded);
    }

    /// <summary>Assemble a standalone recipe under a book, keeping existing canvas adoption rules.</summary>
    /// <param name="book">Destination (not changed).</param>
    /// <param name="portable">Source whose root carries the declarations being approved.</param>
    /// <param name="weight">Finite, nonnegative selection weight.</param>
    /// <param name="approvedMissing">Exact set of missing IDs approved for this source.</param>
    /// <returns>Validated assembled graph without changing either source.</returns>
    public static LoadedCookBook ImportRecipe(LoadedCookBook book, LoadedRecipe portable, double weight,
        IReadOnlyCollection<string> approvedMissing)
    {
        if (book.TryRecipe(portable.Manifest.Id, out _)) throw new InvalidDataException("Import would replace an existing recipe ID.");
        if (!double.IsFinite(weight) || weight < 0) throw new InvalidDataException("A recipe weight must be finite and nonnegative.");
        UnsupportedSchemaVersionException.Require(portable.Manifest);
        if (Validator.ValidateRecipe(portable) is { Count: > 0 } invalid)
            throw new InvalidDataException(invalid[0]);
        var missing = MissingSchemas(book, portable);
        var root = Registry(book, portable.Manifest.ItemMetadata, missing, approvedMissing);
        var incoming = new LoadedRecipe { Manifest = portable.Manifest with { ItemMetadata = Inherit(portable.Manifest.ItemMetadata) }, Ingredients = portable.Ingredients };
        var (adopted, _) = CookBookEdits.AdoptCanvas(root, incoming);
        foreach (var layer in adopted.Ingredients) ValidateArt(layer, adopted.Manifest.Canvas ?? root.Manifest.Canvas);
        return CookBookEdits.UpsertRecipe(root, adopted, weight);
    }

    private static void ValidateArt(LoadedIngredient i, Dimensions canvas)
    {
        UnsupportedSchemaVersionException.Require(i.Manifest);
        if (Validator.ValidateIngredient(i) is { Count: > 0 } invalid)
            throw new InvalidDataException(invalid[0]);
        var ids = i.Manifest.Variants.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != i.Manifest.Variants.Count || !ids.SetEquals(i.VariantImages.Keys) ||
            !ids.IsSupersetOf(i.Depths.Keys) || i.VariantImages.Values.Any(a => a.Width != canvas.Width || a.Height != canvas.Height) ||
            i.Depths.Values.Any(d => d.Width != canvas.Width || d.Height != canvas.Height))
            throw new InvalidDataException("Portable artwork or depth keys/dimensions do not match the destination.");
    }

    internal static ItemMetadataBlock? Inherit(ItemMetadataBlock? block)
    {
        if (block is null) return null;
        var local = block with { Format = null, Schemas = null };
        return local == new ItemMetadataBlock() ? null : local;
    }

    private static LoadedCookBook Registry(LoadedCookBook book, ItemMetadataBlock? portable,
        IReadOnlyList<string> missing, IReadOnlyCollection<string> approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        if (approved.Count != missing.Count || !missing.ToHashSet(StringComparer.Ordinal).SetEquals(approved))
            throw new InvalidDataException("Import requires approval for exactly the missing declarations.");
        if (portable is null) return book;
        var block = book.Manifest.ItemMetadata ?? new ItemMetadataBlock { Format = 1 };
        if (block.Format != 1) throw new InvalidDataException("Unsupported destination metadata format.");
        if (missing.Count > 0)
        {
            var schemas = (block.Schemas ?? ItemSchemaValidator.EmptySchemas).ToDictionary(StringComparer.Ordinal);
            foreach (string id in missing) schemas.Add(id, portable.Schemas![id]);
            block = block with { Schemas = schemas };
        }
        return MetadataEdits.Book(book, book.Manifest with { ItemMetadata = block }, book.Recipes);
    }
}
