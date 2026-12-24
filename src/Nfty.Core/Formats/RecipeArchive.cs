using System.IO.Compression;
using Nfty.Core.Imaging;
using Nfty.Core.Model;

namespace Nfty.Core.Formats;

/// <summary>Reads and writes <c>.rcp</c> archives — a manifest plus one nested <c>.igt</c> per
/// ingredient. The <c>ZipArchive</c> overloads exist so a CookBook can nest one without a file.</summary>
public static class RecipeArchive
{
    /// <summary>Stamps <see cref="RecipeManifest.PartialAlpha"/> from the ingredients' own pixels
    /// rather than trusting whatever the caller (a writer) or the file (a reader) said. Shared by
    /// every sync/async write and read path so they cannot drift on the definition.</summary>
    private static RecipeManifest Stamped(RecipeManifest manifest, IReadOnlyList<LoadedIngredient> ingredients) =>
        manifest with { PartialAlpha = ingredients.Any(Opacity.HasPartialAlpha) };

    /// <summary>Writes a Recipe into an already-open archive.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The recipe's manifest. Its <c>PartialAlpha</c> is ignored — the
    /// written value is recomputed from <paramref name="ingredients"/>' images.</param>
    /// <param name="ingredients">Its ingredients, nested as <c>.igt</c> entries.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    public static void Write(ZipArchive zip, RecipeManifest manifest, IReadOnlyList<LoadedIngredient> ingredients,
        Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest, ingredients);
        WriteValidated(zip, manifest, ingredients, parallelism);
    }

    internal static void WriteValidated(ZipArchive zip, RecipeManifest manifest, IReadOnlyList<LoadedIngredient> ingredients,
        Parallelism? parallelism)
    {
        ArchiveIo.WriteManifest(zip, Stamped(manifest, ingredients) with { SchemaVersion = Schema.ForWrite(manifest.SchemaVersion) });
        foreach (var ing in ingredients)
            ArchiveIo.WriteNested(zip, AuthoringContract.IngredientEntry(ing.Manifest.Id),
                inner => IngredientArchive.WriteValidated(inner, ing.Manifest, ing.VariantImages, ing.Depths, parallelism));
    }

    /// <summary>Reads a Recipe from an already-open archive, decoding every variant PNG.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <param name="zip">The open archive.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>The loaded recipe; the caller owns it. Its manifest's <c>PartialAlpha</c> is
    /// recomputed from its loaded ingredients rather than trusting the stored value.</returns>
    public static LoadedRecipe Read(ZipArchive zip, Parallelism? parallelism = null) =>
        ReadStandalone(zip, parallelism, new ArchiveInputBudget("recipe"));

    private static LoadedRecipe ReadStandalone(ZipArchive zip, Parallelism? parallelism, ArchiveInputBudget scope)
    {
        ArchivePeek.RequireTree<RecipeManifest>(zip, scope);
        return Read(zip, parallelism, new ArchiveInputBudget(scope.Source));
    }

    internal static LoadedRecipe Read(ZipArchive zip, Parallelism? parallelism, ArchiveInputBudget scope, bool nativeItems = false)
    {
        var manifest = ArchiveIo.ReadManifest<RecipeManifest>(zip, scope, nativeItems);
        var ingredients = new List<LoadedIngredient>();
        try
        {
            foreach (var name in ArchiveIo.EntryNamesUnder(zip, "ingredients/").OrderBy(n => n, StringComparer.Ordinal))
                ingredients.Add(ArchiveIo.ReadNested(zip, name, scope.Child(name), (inner, child) => IngredientArchive.Read(inner, parallelism, child, nativeItems)));
        }
        catch
        {
            // Ingredients already decoded (each owning its own variant images) before a later
            // one threw have no other owner yet — dispose them before the exception propagates.
            foreach (var ing in ingredients) ing.Dispose();
            throw;
        }
        return new LoadedRecipe { Manifest = Stamped(manifest, ingredients), Ingredients = ingredients };
    }

    /// <summary>Writes a Recipe to a file.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The recipe's manifest.</param>
    /// <param name="ingredients">Its ingredients, nested as <c>.igt</c> entries.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    public static void Write(string path, RecipeManifest manifest, IReadOnlyList<LoadedIngredient> ingredients,
        Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest, ingredients);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(zip, manifest, ingredients, parallelism);
    }

    /// <summary>Reads a Recipe from a file, decoding every variant PNG.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <param name="path">Archive path.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>The loaded recipe; the caller owns it and must dispose it.</returns>
    public static LoadedRecipe Read(string path, Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile();
        return ReadStandalone(zip, parallelism, scope);
    }

    /// <summary>Writes a Recipe into an already-open archive.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The recipe's manifest.</param>
    /// <param name="ingredients">Its ingredients, nested as <c>.igt</c> entries.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>A task that completes when it is written.</returns>
    public static async Task WriteAsync(ZipArchive zip, RecipeManifest manifest,
        IReadOnlyList<LoadedIngredient> ingredients, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest, ingredients);
        await WriteValidatedAsync(zip, manifest, ingredients, ct, parallelism).ConfigureAwait(false);
    }

    internal static async Task WriteValidatedAsync(ZipArchive zip, RecipeManifest manifest,
        IReadOnlyList<LoadedIngredient> ingredients, CancellationToken ct,
        Parallelism? parallelism)
    {
        await ArchiveIo.WriteManifestAsync(zip, Stamped(manifest, ingredients) with { SchemaVersion = Schema.ForWrite(manifest.SchemaVersion) }, ct).ConfigureAwait(false);
        foreach (var ing in ingredients)
            await ArchiveIo.WriteNestedAsync(zip, AuthoringContract.IngredientEntry(ing.Manifest.Id),
                inner => IngredientArchive.WriteValidatedAsync(inner, ing.Manifest, ing.VariantImages, ing.Depths, ct, parallelism), ct).ConfigureAwait(false);
    }

    /// <summary>Reads a Recipe from an already-open archive.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled.</exception>
    /// <param name="zip">The open archive.</param>
    /// <param name="ct">Cancels the read; anything already decoded is disposed first.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>The loaded recipe; the caller owns it. Its manifest's <c>PartialAlpha</c> is
    /// recomputed from its loaded ingredients rather than trusting the stored value.</returns>
    public static Task<LoadedRecipe> ReadAsync(ZipArchive zip, CancellationToken ct = default,
        Parallelism? parallelism = null) =>
        ReadStandaloneAsync(zip, ct, parallelism, new ArchiveInputBudget("recipe"));

    private static async Task<LoadedRecipe> ReadStandaloneAsync(ZipArchive zip, CancellationToken ct,
        Parallelism? parallelism, ArchiveInputBudget scope)
    {
        await ArchivePeek.RequireTreeAsync<RecipeManifest>(zip, scope, ct).ConfigureAwait(false);
        return await ReadAsync(zip, ct, parallelism, new ArchiveInputBudget(scope.Source)).ConfigureAwait(false);
    }

    internal static async Task<LoadedRecipe> ReadAsync(ZipArchive zip, CancellationToken ct,
        Parallelism? parallelism, ArchiveInputBudget scope, bool nativeItems = false)
    {
        var manifest = await ArchiveIo.ReadManifestAsync<RecipeManifest>(zip, ct, scope, nativeItems).ConfigureAwait(false);
        var ingredients = new List<LoadedIngredient>();
        try
        {
            foreach (var name in ArchiveIo.EntryNamesUnder(zip, "ingredients/").OrderBy(n => n, StringComparer.Ordinal))
                ingredients.Add(await ArchiveIo.ReadNestedAsync(zip, name, scope.Child(name), (inner, child, token) => IngredientArchive.ReadAsync(inner, token, parallelism, child, nativeItems), ct).ConfigureAwait(false));
        }
        catch
        {
            foreach (var ing in ingredients) ing.Dispose();
            throw;
        }
        return new LoadedRecipe { Manifest = Stamped(manifest, ingredients), Ingredients = ingredients };
    }

    /// <summary>Writes a Recipe to a file.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The recipe's manifest.</param>
    /// <param name="ingredients">Its ingredients, nested as <c>.igt</c> entries.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>A task that completes when it is written.</returns>
    public static async Task WriteAsync(string path, RecipeManifest manifest,
        IReadOnlyList<LoadedIngredient> ingredients, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest, ingredients);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        await WriteAsync(zip, manifest, ingredients, ct, parallelism).ConfigureAwait(false);
    }

    /// <summary>Reads a Recipe from a file.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled.</exception>
    /// <param name="path">Archive path.</param>
    /// <param name="ct">Cancels the read; anything already decoded is disposed first.</param>
    /// <param name="parallelism">How wide decoding may run; null means <see cref="Parallelism.Default"/>.</param>
    /// <returns>The loaded recipe; the caller owns it.</returns>
    public static async Task<LoadedRecipe> ReadAsync(string path, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile(ct);
        return await ReadStandaloneAsync(zip, ct, parallelism, scope).ConfigureAwait(false);
    }
    internal static LoadedRecipe ReadForNativeItems(string path, Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var source = scope.OpenBookSource(false, default).GetAwaiter().GetResult();
        using var zip = scope.Open(source, leaveOpen: true);
        ArchivePeek.BindNativeAsync<RecipeManifest>(zip, scope, default).GetAwaiter().GetResult();
        return Read(zip, parallelism, new ArchiveInputBudget(path), nativeItems: true);
    }

    internal static async Task<LoadedRecipe> ReadForNativeItemsAsync(string path, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var source = await scope.OpenBookSource(true, ct).ConfigureAwait(false);
        using var zip = scope.Open(source, ct, leaveOpen: true);
        await ArchivePeek.BindNativeAsync<RecipeManifest>(zip, scope, ct).ConfigureAwait(false);
        return await ReadAsync(zip, ct, parallelism, new ArchiveInputBudget(path), nativeItems: true).ConfigureAwait(false);
    }

    internal static void WriteForNativeItems(string path, LoadedRecipe recipe, Parallelism? parallelism = null) =>
        AuthoringContract.SaveNative<RecipeManifest>(path, recipe, zip => WriteValidated(zip, recipe.Manifest, recipe.Ingredients, parallelism));

    internal static Task WriteForNativeItemsAsync(string path, LoadedRecipe recipe, CancellationToken ct = default,
        Parallelism? parallelism = null) => AuthoringContract.SaveNativeAsync<RecipeManifest>(path, recipe,
            zip => WriteValidatedAsync(zip, recipe.Manifest, recipe.Ingredients, ct, parallelism), ct);
}
