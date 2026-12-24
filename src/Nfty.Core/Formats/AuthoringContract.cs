using Nfty.Core.Model;
using Nfty.Core.Items;
using System.Text;
using System.IO.Compression;

namespace Nfty.Core.Formats;

// A temporary fail-closed boundary until the native editor/cook/export paths all understand rich
// input. Scan descendants before opening a destination; checking only when each ZIP entry is
// reached can leave an archive whose first entries succeeded and whose last one was refused.
internal static class AuthoringContract
{
    internal const string Pending = "Rich item authoring is unavailable until the native reader, writer and public export gates are enabled.";

    internal static bool HasBlock(object? manifest) => manifest switch
    {
        CookBookManifest b => b.ItemMetadata is not null,
        RecipeManifest r => r.ItemMetadata is not null,
        IngredientManifest i => i.ItemMetadata is not null || i.Variants?.Any(v => v?.ItemMetadata is not null) == true,
        _ => false
    };

    // A pure structural check. It never treats a schema declaration as permission to publish.
    // A book or standalone part owns the format/registry; a nested recipe, ingredient or variant
    // inherits it. The semantic binder verifies the schema slice and qualified pointers later.
    internal static void CheckWireOwner(ISchemaVersioned manifest, ArchiveInputBudget scope, List<string> problems)
    {
        var block = manifest switch
        {
            CookBookManifest b => b.ItemMetadata,
            RecipeManifest r => r.ItemMetadata,
            IngredientManifest i => i.ItemMetadata,
            _ => null
        };
        if (scope.Level == 1) scope.HasGrammar = block?.Format == 1;
        if (block is not null)
        {
            if (scope.Level == 1 && block.Format != 1)
                problems.Add($"itemMetadata.format requires 1; found {block.Format?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(missing)"}.");
            if (scope.Level > 1 && (block.Format is not null || block.Schemas is not null))
                problems.Add("Embedded itemMetadata must inherit its format and schemas from the root.");
            if (!scope.HasGrammar) problems.Add("Unresolved itemMetadata context: root must declare format 1.");
            CheckFields(block, manifest is CookBookManifest, manifest is RecipeManifest, "itemMetadata", problems);
        }
        if (manifest is IngredientManifest ingredient && ingredient.Variants is not null)
            for (int i = 0; i < ingredient.Variants.Count; i++)
            {
                if (ingredient.Variants[i]?.ItemMetadata is not { } variant) continue;
                string at = $"variants[{i}].itemMetadata";
                if (!scope.HasGrammar) problems.Add($"{at}: unresolved root format.");
                if (variant.Format is not null || variant.Schemas is not null)
                    problems.Add($"{at}: variant declarations inherit format and schemas.");
                CheckFields(variant, false, false, at, problems);
            }
    }

    private static void CheckFields(ItemMetadataBlock block, bool book, bool recipe, string at, List<string> problems)
    {
        if (!recipe && (block.Family is not null || block.Revision is not null || block.Requires is not null))
            problems.Add($"{at}: only a recipe may declare family, revision or requires.");
        if (!recipe && !book && block.Traits is not null)
            problems.Add($"{at}: only books and recipes may declare public trait bindings.");
        if ((book || recipe) && block.Overrides is not null)
            problems.Add($"{at}: only ingredient and variant contributions may declare overrides.");
    }

    // The legacy writer remains fail-closed. The private native writer shares version/member
    // admission but must additionally validate the complete owner graph before any entry is written.
    internal static void Require<T>(T manifest, bool nativeItems = false) where T : ISchemaVersioned
    {
        ArgumentNullException.ThrowIfNull(manifest);
        UnsupportedSchemaVersionException.Require(manifest);
        if (!nativeItems && HasBlock(manifest)) throw new InvalidOperationException(Pending);
        if (manifest is IngredientManifest ingredient)
            RequireChildIds(ingredient.Variants.Select(v => v.Id), "variant");
    }

    internal static void Require(RecipeManifest recipe, IReadOnlyList<LoadedIngredient> ingredients, bool nativeItems = false)
    {
        Require(recipe, nativeItems);
        RequireChildIds(ingredients.Select(i => i.Manifest.Id), "ingredient");
        foreach (var ingredient in ingredients) Require(ingredient.Manifest, nativeItems);
    }

    internal static void Require(CookBookManifest book, IReadOnlyList<LoadedRecipe> recipes, bool nativeItems = false)
    {
        Require(book, nativeItems);
        RequireChildIds(recipes.Select(r => r.Manifest.Id), "recipe");
        foreach (var recipe in recipes) Require(recipe.Manifest, recipe.Ingredients, nativeItems);
    }

    internal static void Bind(IReadOnlyList<ItemDiagnostic> diagnostics)
    {
        if (diagnostics.FirstOrDefault(d => !d.Code.StartsWith("warning.", StringComparison.Ordinal)) is { } error)
            throw new InvalidDataException($"{error.Code} at {error.Owner}{error.Path}: {error.Message}");
    }

    internal static void PrepareNative(object loaded, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var problems = ManifestStructure.OfLoaded(loaded);
        if (problems.Count != 0) throw new InvalidDataException(string.Join(" ", problems));
        // Unlike component validation alone, wire validation distinguishes a nested child from
        // an exported root even when it has no own declarations. This is shared with archive reads.
        var scope = new ArchiveInputBudget("native authoring");
        void Wire(ISchemaVersioned manifest, ArchiveInputBudget budget)
        {
            ct.ThrowIfCancellationRequested();
            CheckWireOwner(manifest, budget, problems);
            if (problems.Count != 0) throw new InvalidDataException(string.Join(" ", problems));
        }
        void Recipe(LoadedRecipe recipe, ArchiveInputBudget budget)
        {
            Wire(recipe.Manifest, budget);
            foreach (var ing in recipe.Ingredients) Wire(ing.Manifest, budget.Child(IngredientEntry(ing.Manifest.Id)));
        }
        switch (loaded)
        {
            case LoadedCookBook book:
                Require(book.Manifest, book.Recipes, true);
                Wire(book.Manifest, scope);
                foreach (var r in book.Recipes) Recipe(r, scope.Child(RecipeEntry(r.Manifest.Id)));
                Bind(ItemSchemaValidator.ValidateBook(PeekedCookBook.Of(book), ct));
                break;
            case LoadedRecipe recipe:
                Require(recipe.Manifest, recipe.Ingredients, true);
                Recipe(recipe, scope);
                Bind(ItemSchemaValidator.ValidateStandalone(PeekedRecipe.Of(recipe)));
                break;
            case LoadedIngredient ing:
                Require(ing.Manifest, true);
                Wire(ing.Manifest, scope);
                Bind(ItemSchemaValidator.ValidateStandalone(ing.Manifest));
                break;
            default: throw new ArgumentException("Expected a native authoring graph.", nameof(loaded));
        }
        // Bound in-memory authoring input as well; after staging, recheck compressed media
        // entries and RGBA together against the same frozen aggregate archive limit.
        IEnumerable<LoadedIngredient> all = loaded switch
        {
            LoadedCookBook b => b.Recipes.SelectMany(r => r.Ingredients),
            LoadedRecipe r => r.Ingredients,
            LoadedIngredient i => [i],
            _ => [],
        };
        foreach (var i in all)
            foreach (var variant in i.Manifest.Variants)
            {
                ct.ThrowIfCancellationRequested();
                if (!i.VariantImages.TryGetValue(variant.Id, out var image) || image.Frames.Count != 1)
                    throw new InvalidDataException("Native variant requires one still image per declared ID.");
                scope.ChargeNativePixels(image.Width, image.Height);
            }
        ct.ThrowIfCancellationRequested();
    }

    internal static void SaveNative<T>(string path, object graph, Action<ZipArchive> write) where T : ISchemaVersioned
    {
        PrepareNative(graph, default);
        AtomicFile.Replace(path, tmp =>
        {
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create)) write(zip);
            ArchivePeek.VerifyStagedAsync<T>(tmp, default).GetAwaiter().GetResult();
        });
    }

    internal static Task SaveNativeAsync<T>(string path, object graph, Func<ZipArchive, Task> write, CancellationToken ct)
        where T : ISchemaVersioned
    {
        PrepareNative(graph, ct);
        return AtomicFile.ReplaceAsync(path, async tmp =>
        {
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create)) await write(zip).ConfigureAwait(false);
            await ArchivePeek.VerifyStagedAsync<T>(tmp, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        });
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static string RecipeEntry(string id) => $"recipes/{id}.rcp";
    internal static string IngredientEntry(string id) => $"ingredients/{id}.igt";
    internal static string VariantEntry(string id) => $"variants/{id}.png";
    internal static string DepthEntry(string id) => $"depth/{id}.dep";

    internal static bool IsMemberId(string? id, string kind)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > ushort.MaxValue || id.Contains('/') ||
            !ArchiveInputBudget.IsRelativeName(id)) return false;
        try
        {
            // ZIP stores the encoded length of the entire name in an unsigned 16-bit field.
            // A replacement encoder would silently turn an unpaired surrogate into another ID.
            bool Fits(string name) => StrictUtf8.GetByteCount(name) <= ushort.MaxValue;
            return kind switch
            {
                "variant" => Fits(VariantEntry(id)) && Fits(DepthEntry(id)),
                "ingredient" => Fits(IngredientEntry(id)),
                "recipe" => Fits(RecipeEntry(id)),
                _ => false
            };
        }
        catch (EncoderFallbackException) { return false; }
    }

    private static void RequireChildIds(IEnumerable<string> ids, string kind)
    {
        var names = new HashSet<string>(ArchiveInputBudget.MemberComparer);
        foreach (string id in ids)
        {
            if (!IsMemberId(id, kind))
                throw new InvalidDataException($"Invalid {kind} id: its generated ZIP member must be a relative, lossless UTF-8 name of at most 65535 bytes.");
            if (!names.Add(id)) throw new InvalidDataException($"Ambiguous {kind} id '{id}'.");
        }
    }
}
