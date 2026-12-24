using System.IO.Compression;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using Nfty.Core.Items;

namespace Nfty.Core.Formats;

/// <summary>
/// Reads an archive's own manifest without decoding anything inside it.
/// </summary>
/// <remarks>
/// <para>This is what makes a workspace <em>listing</em> possible. <see cref="KitchenContents"/>
/// deliberately holds paths rather than <c>Loaded*</c> graphs, because
/// <see cref="CookBookArchive.Read"/> eagerly decodes every variant PNG in the tree — materialising a
/// whole folder just to name what is in it would pull the entire workspace into memory. But a listing
/// that can only show file names is a poor listing, and everything worth showing is already in the
/// outer manifest: a CookBook's <c>recipeWeights</c> gives its recipe count and its <c>canvas</c>
/// gives its size, with no nested read and no image touched at all.</para>
///
/// <para>So: open the zip, read <c>manifest.json</c>, close. Same
/// <see cref="ArchiveIo.ReadManifest{T}(ZipArchive)"/> every other reader goes through, so the schema gate
/// applies here too and a future-version archive is refused rather than half-understood.</para>
/// </remarks>
public static class ArchivePeek
{
    /// <summary>Reads a CookBook's manifest alone.</summary>
    /// <param name="path">Path to a <c>.cbk</c>.</param>
    /// <returns>Its manifest.</returns>
    /// <exception cref="InvalidDataException">The archive or its manifest is unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">It declares a schema outside this build's supported range, including versions below the floor.</exception>
    public static CookBookManifest CookBook(string path) => Peek<CookBookManifest>(path);

    /// <summary>Reads a Recipe's manifest alone.</summary>
    /// <param name="path">Path to a <c>.rcp</c>.</param>
    /// <returns>Its manifest.</returns>
    /// <exception cref="InvalidDataException">The archive or its manifest is unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">It declares a schema outside this build's supported range, including versions below the floor.</exception>
    public static RecipeManifest Recipe(string path) => Peek<RecipeManifest>(path);

    /// <summary>Reads an Ingredient's manifest alone.</summary>
    /// <param name="path">Path to an <c>.igt</c>.</param>
    /// <returns>Its manifest.</returns>
    /// <exception cref="InvalidDataException">The archive or its manifest is unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">It declares a schema outside this build's supported range, including versions below the floor.</exception>
    public static IngredientManifest Ingredient(string path) => Peek<IngredientManifest>(path);

    /// <summary>
    /// Reads a CookBook and every manifest nested inside it — recipes and their ingredients —
    /// without decoding a single variant image.
    /// </summary>
    /// <remarks>
    /// The whole argument for this type, applied one level deeper: see <see cref="PeekedCookBook"/>
    /// for what the shape is for and what it deliberately does not carry. Same
    /// <see cref="ArchiveIo.ReadManifest{T}(ZipArchive)"/> gate at every level, so a nested archive declaring a
    /// newer schema is refused here exactly as it would be by a full read.
    /// </remarks>
    /// <param name="path">Path to a <c>.cbk</c>.</param>
    /// <returns>The book's manifests, recipes ordinally by id.</returns>
    /// <exception cref="InvalidDataException">The archive or a manifest inside it is unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">It, or something inside it, declares a
    /// schema outside this build's supported range, including versions below the floor.</exception>
    public static PeekedCookBook CookBookTree(string path) => InspectCookBookTree(path, inspectRich: false);

    internal static PeekedCookBook InspectCookBookTree(string path, bool inspectRich, ArchiveReadLimits? limits = null,
        CancellationToken ct = default)
    {
        var scope = new ArchiveInputBudget(path, limits);
        using var zip = scope.OpenFile(ct);
        return InspectBookAsync(zip, scope, inspectRich, false, ct).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Reads a Recipe and every Ingredient manifest nested inside it, without decoding an image.
    /// </summary>
    /// <param name="path">Path to a <c>.rcp</c>.</param>
    /// <returns>The recipe's manifests.</returns>
    /// <exception cref="InvalidDataException">The archive or a manifest inside it is unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">It, or something inside it, declares a
    /// schema outside this build's supported range, including versions below the floor.</exception>
    public static PeekedRecipe RecipeTree(string path) => InspectRecipeTree(path, inspectRich: false);

    internal static PeekedRecipe InspectRecipeTree(string path, bool inspectRich, ArchiveReadLimits? limits = null,
        CancellationToken ct = default)
    {
        var scope = new ArchiveInputBudget(path, limits);
        using var zip = scope.OpenFile(ct);
        return InspectRecipeAsync(zip, scope, inspectRich, false, ct).GetAwaiter().GetResult();
    }

    // These are local, private source viewers, not permissions to generate, export or publish.
    // Art-only callers keep their old routes; rich roots must bind the complete manifest graph
    // on the held native source before any tile can ask for pixels.
    internal static ViewerSource<PeekedCookBook> OpenCookBookForViewer(string path) =>
        ForViewer<CookBookManifest, PeekedCookBook>(path, CookBookTree, BindBookTree);

    internal static ViewerSource<PeekedRecipe> OpenRecipeForViewer(string path) =>
        ForViewer<RecipeManifest, PeekedRecipe>(path, RecipeTree, BindRecipeTree);

    internal static ViewerSource<IngredientManifest> OpenIngredientForViewer(string path) =>
        ForViewer<IngredientManifest, IngredientManifest>(path, Ingredient, BindIngredient);

    // Use the same bounded rich graph/owner checks for a short-lived private shelf summary.
    // The shelf reads no images or source snapshot; the selection's full native reader still
    // independently admits the actual archive before any editor can work on it.
    internal static PeekedCookBook CookBookForShelf(string path)
    {
        if (!AuthoringContract.HasBlock(Peek<CookBookManifest>(path, true))) return CookBookTree(path);
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile();
        return BindBookTree(zip, scope);
    }

    internal static RecipeManifest RecipeForShelf(string path)
    {
        var root = Peek<RecipeManifest>(path, true);
        if (!AuthoringContract.HasBlock(root)) return root;
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile();
        return BindRecipeTree(zip, scope).Manifest;
    }

    internal static IngredientManifest IngredientForShelf(string path)
    {
        var root = Peek<IngredientManifest>(path, true);
        AuthoringContract.Bind(ItemSchemaValidator.ValidateStandalone(root));
        return root;
    }

    // Classification is only routing; it is never approval to edit, import or publish. The
    // standalone readers/review still bind the actual bytes on their own held source.
    internal static bool IsRichRecipe(string path) => AuthoringContract.HasBlock(Peek<RecipeManifest>(path, true));
    internal static bool IsRichIngredient(string path) => AuthoringContract.HasBlock(Peek<IngredientManifest>(path, true));

    private static PeekedCookBook BindBookTree(ZipArchive zip, ArchiveInputBudget scope)
    {
        var tree = InspectBookAsync(zip, scope, true, true, default).GetAwaiter().GetResult();
        AuthoringContract.Bind(ItemSchemaValidator.ValidateBook(tree));
        return tree;
    }

    private static PeekedRecipe BindRecipeTree(ZipArchive zip, ArchiveInputBudget scope)
    {
        var tree = InspectRecipeAsync(zip, scope, true, true, default).GetAwaiter().GetResult();
        AuthoringContract.Bind(ItemSchemaValidator.ValidateStandalone(tree));
        return tree;
    }

    private static IngredientManifest BindIngredient(ZipArchive zip, ArchiveInputBudget scope)
    {
        var manifest = ArchiveIo.ReadManifest<IngredientManifest>(zip, scope, true);
        AuthoringContract.Bind(ItemSchemaValidator.ValidateStandalone(manifest));
        return manifest;
    }

    private static ViewerSource<TTree> ForViewer<TManifest, TTree>(string path, Func<string, TTree> artOnly,
        Func<ZipArchive, ArchiveInputBudget, TTree> native) where TManifest : ISchemaVersioned
    {
        // A bounded root peek distinguishes the paths without reading a second complete tree.
        // Valid descendants cannot declare rich metadata without a rich root. If a loose art-only
        // file changes before its legacy read, that read still refuses any rich declarations.
        if (!AuthoringContract.HasBlock(Peek<TManifest>(path, true))) return new(path, artOnly(path), null);
        var scope = new ArchiveInputBudget(path);
        var held = scope.OpenViewerSource(default).GetAwaiter().GetResult();
        try
        {
            using var zip = scope.Open(held, leaveOpen: true);
            // Validate the actual held bytes; the earlier routing peek is not a source proof.
            return new(path, native(zip, scope), held);
        }
        catch { held.Dispose(); throw; }
    }

    // No images are decoded at admission. A private native viewer keeps the exact source checked
    // above in a private snapshot, leaving the source editable. Each lazy read has its own budget
    // and BCL ZIP, but shares the stream, so extraction and disposal must be serialized. Art-only
    // source viewers retain the old per-tile path reads and no long-lived file handle.
    internal sealed class ViewerSource<T>(string path, T tree, Stream? held) : IDisposable
    {
        private readonly bool _native = held is not null;
        private Stream? _held = held;
        private readonly object _sync = new();
        internal T Tree { get; } = tree;

        internal byte[] VariantPng(string? recipeId, string? ingredientId, string variantId)
        {
            if (!_native) return ArchivePeek.VariantPng(path, recipeId, ingredientId, variantId);
            lock (_sync)
            {
                var source = _held ?? throw new ObjectDisposedException(nameof(ViewerSource<T>));
                var scope = new ArchiveInputBudget(path);
                using var zip = scope.Open(source, leaveOpen: true);
                return ReadVariantPng(zip, scope, recipeId, ingredientId, variantId, true);
            }
        }

        public void Dispose()
        {
            lock (_sync) { _held?.Dispose(); _held = null; }
        }
    }

    /// <summary>
    /// One variant's stored PNG bytes, read out of a <c>.igt</c>, a <c>.rcp</c> or a <c>.cbk</c>
    /// without opening any other variant: only the nested archives on the way to it are read.
    /// </summary>
    /// <param name="path">The archive.</param>
    /// <param name="recipeId">The recipe holding the ingredient; required for a <c>.cbk</c>, null otherwise.</param>
    /// <param name="ingredientId">The ingredient holding the variant; required for a <c>.cbk</c> or <c>.rcp</c>, null for a <c>.igt</c>.</param>
    /// <param name="variantId">The variant.</param>
    /// <returns>The encoded PNG exactly as stored: a Dynamic or Static variant is its gray value-map.</returns>
    /// <exception cref="InvalidDataException">The archive, or an entry on the way, is missing or unreadable.</exception>
    public static byte[] VariantPng(string path, string? recipeId, string? ingredientId, string variantId)
    {
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile();
        return ReadVariantPng(zip, scope, recipeId, ingredientId, variantId, false);
    }

    private static byte[] ReadVariantPng(ZipArchive zip, ArchiveInputBudget scope, string? recipeId,
        string? ingredientId, string variantId, bool nativeItems)
    {
        static void CheckId(string id)
        {
            if (!ArchiveInputBudget.IsRelativeName(id) || id.Contains('/'))
                throw new InvalidDataException("Expected a single archive member id.");
        }
        CheckId(variantId);
        byte[] FromIngredient(ZipArchive ingredient, ArchiveInputBudget budget)
        {
            var manifest = ArchiveIo.ReadManifest<IngredientManifest>(ingredient, budget, nativeItems);
            if (!manifest.Variants.Any(v => v.Id == variantId))
                throw new InvalidDataException($"Archive is missing variants/{variantId}.png.");
            string member = $"variants/{variantId}.png";
            // The rich source has been bound. Check just the requested still PNG's envelope and
            // decoded-size budget before the viewer allocates or decodes its image bytes.
            if (nativeItems)
            {
                var entry = ingredient.GetEntry(member)
                    ?? throw new InvalidDataException($"Archive is missing {member}.");
                using var image = entry.Open();
                IngredientArchive.CheckNativePng(image, entry.Length, budget, default);
            }
            return ArchiveIo.ReadImageBytes(ingredient, member);
        }
        byte[] FromRecipe(ZipArchive recipe, ArchiveInputBudget budget)
        {
            ArchiveIo.ReadManifest<RecipeManifest>(recipe, budget, nativeItems);
            if (ingredientId is null) throw new InvalidDataException("An ingredient id is required.");
            CheckId(ingredientId);
            string name = $"ingredients/{ingredientId}.igt";
            return ArchiveIo.ReadNested(recipe, name, budget.Child(name), FromIngredient);
        }
        if (recipeId is null) return ingredientId is null ? FromIngredient(zip, scope) : FromRecipe(zip, scope);
        CheckId(recipeId);
        ArchiveIo.ReadManifest<CookBookManifest>(zip, scope, nativeItems);
        string entry = $"recipes/{recipeId}.rcp";
        return ArchiveIo.ReadNested(zip, entry, scope.Child(entry), FromRecipe);
    }

    /// <summary>
    /// The pixel sizes of a loose <c>.igt</c>'s art, read without decoding: the manifest, then
    /// EVERY variant's PNG header (24 bytes each) and nothing else.
    /// </summary>
    /// <remarks>Every variant, not the first: a loose ingredient states no canvas, so its art's size
    /// is its size, and that is only one size when every variant agrees. A part whose variants
    /// disagree fits no canvas, and reading one header would call it whichever size came first.</remarks>
    /// <param name="path">Path to a <c>.igt</c>.</param>
    /// <returns>The distinct sizes in manifest order (one entry when the art agrees, empty when the
    /// ingredient has no variants), or null when the file cannot be read or any variant's image is
    /// missing or not a PNG — a size this cannot vouch for is not reported. A schema outside the
    /// supported range is NOT swallowed: it raises <see cref="UnsupportedSchemaVersionException"/>
    /// exactly as every other peek does.</returns>
    /// <exception cref="UnsupportedSchemaVersionException">The archive declares an unsupported schema.</exception>
    public static IReadOnlyList<Dimensions>? IngredientSizes(string path) => IngredientSizes(path, false);

    // A local reference is preview-only. Admit rich declarations through the standalone binder,
    // then keep the cheap all-variant header probe; toggle-time read validates and decodes the art.
    internal static IReadOnlyList<Dimensions>? IngredientSizesForReference(string path) => IngredientSizes(path, true);

    private static IReadOnlyList<Dimensions>? IngredientSizes(string path, bool localReference)
    {
        try
        {
            var scope = new ArchiveInputBudget(path);
            using var zip = scope.OpenFile();
            var manifest = ArchiveIo.ReadManifest<IngredientManifest>(zip, scope, localReference);
            if (localReference && AuthoringContract.HasBlock(manifest))
                AuthoringContract.Bind(ItemSchemaValidator.ValidateStandalone(manifest));
            var sizes = new List<Dimensions>();
            foreach (var variant in manifest.Variants)
            {
                var entry = zip.GetEntry($"variants/{variant.Id}.png");
                if (entry is null) return null;
                Dimensions? size;
                using (var s = entry.Open()) size = PngHeader.TryReadSize(s);
                if (size is null) return null;
                if (!sizes.Contains(size)) sizes.Add(size);
            }
            return sizes;
        }
        catch (InvalidDataException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // The full image readers use this manifest-only pass on the same open archive before
    // decoding any pixels. Only a nested ZIP wrapper must be inflated to reach its directory.
    // No whole-graph DTO or art bytes are retained. Each I/O path observes cancellation.
    internal static void RequireTree<T>(ZipArchive zip, ArchiveInputBudget scope, CancellationToken ct = default)
        where T : ISchemaVersioned
    {
        ArchiveIo.ReadManifest<T>(zip, scope, ct: ct);
        if (typeof(T) == typeof(IngredientManifest)) return;
        bool book = typeof(T) == typeof(CookBookManifest);
        foreach (string name in ArchiveIo.EntryNamesUnder(zip, book ? "recipes/" : "ingredients/"))
            ArchiveIo.ReadNested(zip, name, scope.Child(name), (inner, child) =>
            {
                if (book) RequireTree<RecipeManifest>(inner, child, ct);
                else RequireTree<IngredientManifest>(inner, child, ct);
                return true;
            }, ct);
    }

    internal static async Task RequireTreeAsync<T>(ZipArchive zip, ArchiveInputBudget scope, CancellationToken ct)
        where T : ISchemaVersioned
    {
        await ArchiveIo.ReadManifestAsync<T>(zip, ct, scope).ConfigureAwait(false);
        if (typeof(T) == typeof(IngredientManifest)) return;
        bool book = typeof(T) == typeof(CookBookManifest);
        foreach (string name in ArchiveIo.EntryNamesUnder(zip, book ? "recipes/" : "ingredients/"))
            await ArchiveIo.ReadNestedAsync(zip, name, scope.Child(name), async (inner, child, token) =>
            {
                if (book) await RequireTreeAsync<RecipeManifest>(inner, child, token).ConfigureAwait(false);
                else await RequireTreeAsync<IngredientManifest>(inner, child, token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
    }

    private static async Task<PeekedCookBook> InspectBookAsync(ZipArchive zip, ArchiveInputBudget scope,
        bool inspectRich, bool verifyMembers, CancellationToken ct)
    {
        var manifest = await ArchiveIo.ReadManifestAsync<CookBookManifest>(zip, ct, scope, inspectRich).ConfigureAwait(false);
        var recipes = new List<PeekedRecipe>();
        foreach (var name in ArchiveIo.EntryNamesUnder(zip, "recipes/").OrderBy(n => n, StringComparer.Ordinal))
        {
            var recipe = await ArchiveIo.ReadNestedAsync(zip, name, scope.Child(name), (inner, child, token) =>
                InspectRecipeAsync(inner, child, inspectRich, verifyMembers, token), ct).ConfigureAwait(false);
            if (verifyMembers) Match(name, recipe.Manifest.Id, "recipe", AuthoringContract.RecipeEntry(recipe.Manifest.Id));
            recipes.Add(recipe);
        }
        return new(manifest, recipes);
    }

    private static async Task<PeekedRecipe> InspectRecipeAsync(ZipArchive zip, ArchiveInputBudget scope,
        bool inspectRich, bool verifyMembers, CancellationToken ct)
    {
        var manifest = await ArchiveIo.ReadManifestAsync<RecipeManifest>(zip, ct, scope, inspectRich).ConfigureAwait(false);
        var ingredients = new List<IngredientManifest>();
        foreach (var name in ArchiveIo.EntryNamesUnder(zip, "ingredients/").OrderBy(n => n, StringComparer.Ordinal))
        {
            var ingredient = await ArchiveIo.ReadNestedAsync(zip, name, scope.Child(name), (inner, child, token) =>
                ArchiveIo.ReadManifestAsync<IngredientManifest>(inner, token, child, inspectRich), ct).ConfigureAwait(false);
            if (verifyMembers) Match(name, ingredient.Id, "ingredient", AuthoringContract.IngredientEntry(ingredient.Id));
            ingredients.Add(ingredient);
        }
        return new(manifest, ingredients);
    }

    private static void Match(string member, string id, string kind, string expected)
    {
        if (!AuthoringContract.IsMemberId(id, kind) || !string.Equals(member, expected, StringComparison.Ordinal))
            throw new InvalidDataException("Archive member name does not match its declared ID.");
    }

    // Always called with the already-held archive, never by reopening its diagnostic pathname.
    // Every child declaration is bounded and bound before the first image is decoded.
    internal static async Task BindNativeAsync<T>(ZipArchive zip, ArchiveInputBudget scope, CancellationToken ct)
        where T : ISchemaVersioned
    {
        ct.ThrowIfCancellationRequested();
        if (typeof(T) == typeof(CookBookManifest))
            AuthoringContract.Bind(ItemSchemaValidator.ValidateBook(
                await InspectBookAsync(zip, scope, true, true, ct).ConfigureAwait(false), ct));
        else if (typeof(T) == typeof(RecipeManifest))
            AuthoringContract.Bind(ItemSchemaValidator.ValidateStandalone(
                await InspectRecipeAsync(zip, scope, true, true, ct).ConfigureAwait(false)));
        else if (typeof(T) == typeof(IngredientManifest))
            AuthoringContract.Bind(ItemSchemaValidator.ValidateStandalone(
                await ArchiveIo.ReadManifestAsync<IngredientManifest>(zip, ct, scope, true).ConfigureAwait(false)));
        else throw new InvalidOperationException("Unsupported native authoring container.");
        ct.ThrowIfCancellationRequested();
        await CheckNativeArtAsync<T>(zip, scope.FreshRoot(), ct).ConfigureAwait(false);
    }

    // Check all native image headers on the same held container before admitting pixels. Keep
    // this separate from schema binding so a bad picture never masks a later declaration error.
    internal static async Task CheckNativeArtAsync<T>(ZipArchive zip, ArchiveInputBudget scope, CancellationToken ct)
        where T : ISchemaVersioned
    {
        if (typeof(T) == typeof(IngredientManifest))
        {
            var ingredient = await ArchiveIo.ReadManifestAsync<IngredientManifest>(zip, ct, scope, true).ConfigureAwait(false);
            foreach (var variant in ingredient.Variants)
            {
                ct.ThrowIfCancellationRequested();
                var entry = zip.GetEntry(AuthoringContract.VariantEntry(variant.Id))
                    ?? throw new InvalidDataException("Native ingredient has no PNG for a declared variant.");
                using var image = entry.Open();
                IngredientArchive.CheckNativePng(image, entry.Length, scope, ct);
            }
            return;
        }
        await ArchiveIo.ReadManifestAsync<T>(zip, ct, scope, true).ConfigureAwait(false);
        bool book = typeof(T) == typeof(CookBookManifest);
        foreach (string name in ArchiveIo.EntryNamesUnder(zip, book ? "recipes/" : "ingredients/"))
            await ArchiveIo.ReadNestedAsync(zip, name, scope.Child(name), async (inner, child, token) =>
            {
                if (book) await CheckNativeArtAsync<RecipeManifest>(inner, child, token).ConfigureAwait(false);
                else await CheckNativeArtAsync<IngredientManifest>(inner, child, token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
    }

    // Verify the actual ZIP budgets and wire grammar after encoding but before the atomic replace.
    // The pre-write bind already checked the full in-memory owner graph; validate the held staged
    // result as well, never install bytes that the current reader cannot inspect.
    internal static async Task VerifyStagedAsync<T>(string path, CancellationToken ct) where T : ISchemaVersioned
    {
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile(ct);
        await BindNativeAsync<T>(zip, scope, ct).ConfigureAwait(false);
    }

    internal static T Peek<T>(string path, bool inspectRich = false, ArchiveReadLimits? limits = null, CancellationToken ct = default) where T : ISchemaVersioned
    {
        var scope = new ArchiveInputBudget(path, limits);
        using var zip = scope.OpenFile(ct);
        return ArchiveIo.ReadManifest<T>(zip, scope, inspectRich, ct);
    }
}
