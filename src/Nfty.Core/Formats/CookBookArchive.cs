using System.IO.Compression;
using Nfty.Core.Imaging;
using Nfty.Core.Model;

namespace Nfty.Core.Formats;

/// <summary>Reads and writes <c>.cbk</c> archives — a manifest plus one nested <c>.rcp</c> per recipe.</summary>
public static class CookBookArchive
{
    /// <summary>Stamps <see cref="CookBookManifest.PartialAlpha"/> from the recipes' own pixels
    /// rather than trusting whatever the caller (a writer) or the file (a reader) said. Shared by
    /// every sync/async write and read path so they cannot drift on the definition.</summary>
    private static CookBookManifest Stamped(CookBookManifest manifest, IReadOnlyList<LoadedRecipe> recipes) =>
        manifest with { PartialAlpha = recipes.Any(Opacity.HasPartialAlpha) };

    /// <summary>
    /// The recipe entries in the order the book asks for: <see cref="CookBookManifest.RecipeOrder"/>
    /// first, then anything it does not mention, ordinally.
    /// </summary>
    /// <remarks>
    /// <para>The order used to be the ZIP entry names sorted ordinally, which is the recipe IDS
    /// sorted ordinally — a book had no say in how its own recipes were listed, and no field to say
    /// it with. Ordinal is still the answer for every archive that carries no order, so a v1 book
    /// reads back exactly as it always did; the sort key is simply (rank, name) with an unlisted
    /// recipe ranked last, and with no field at all every rank ties and the name decides.</para>
    ///
    /// <para>Nothing here validates. An id in the order that names no entry is skipped by not
    /// matching anything, and an entry the order forgets sorts after the ones it remembers — the
    /// listing is a preference, and a preference that has gone stale must not stop a book opening.
    /// </para>
    /// </remarks>
    private static IEnumerable<string> InOrder(IEnumerable<string> names, CookBookManifest manifest)
    {
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        if (manifest.RecipeOrder is { } order)
            for (int i = 0; i < order.Count; i++)
                rank.TryAdd(order[i], i);

        return names
            .OrderBy(n => rank.TryGetValue(IdOf(n), out int i) ? i : int.MaxValue)
            .ThenBy(n => n, StringComparer.Ordinal);
    }

    /// <summary>The recipe id an entry name carries: <c>recipes/chest.rcp</c> is <c>chest</c>.</summary>
    private static string IdOf(string entryName) => Path.GetFileNameWithoutExtension(entryName);

    /// <summary>Writes a CookBook.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The book's manifest. Its <c>PartialAlpha</c> is ignored — the
    /// written value is recomputed from <paramref name="recipes"/>' images.</param>
    /// <param name="recipes">Recipes to nest inside it.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    public static void Write(string path, CookBookManifest manifest, IReadOnlyList<LoadedRecipe> recipes,
        Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest, recipes);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteValidated(zip, manifest, recipes, parallelism);
    }

    private static void WriteValidated(ZipArchive zip, CookBookManifest manifest, IReadOnlyList<LoadedRecipe> recipes,
        Parallelism? parallelism)
    {
        ArchiveIo.WriteManifest(zip, Stamped(manifest, recipes) with { SchemaVersion = Schema.ForWrite(manifest.SchemaVersion) });
        foreach (var r in recipes)
            ArchiveIo.WriteNested(zip, AuthoringContract.RecipeEntry(r.Manifest.Id),
                inner => RecipeArchive.WriteValidated(inner, r.Manifest, r.Ingredients, parallelism));
    }

    /// <summary>
    /// What a Set records for this archive: the SHA-256 of its bytes, lowercase hex.
    /// </summary>
    /// <remarks>
    /// The same value <see cref="LoadedCookBook.SourceSha256"/> carries and <c>set.json</c> stores
    /// as <c>cookbookSha256</c> - without decoding the book. Answering "is this the book that Set
    /// was cooked from?" by reading it would pull every variant PNG in the collection into memory
    /// to compare one string, which is the argument <c>ArchivePeek</c> already makes about
    /// manifests.
    /// </remarks>
    /// <param name="path">Archive path.</param>
    /// <returns>The hash, lowercase hex.</returns>
    public static string HashOf(string path) => ArchiveIo.HashFile(path);

    /// <summary>The awaiting twin of <see cref="HashOf"/>.</summary>
    /// <param name="path">Archive path.</param>
    /// <param name="ct">Cancels the hash.</param>
    /// <returns>The hash, lowercase hex.</returns>
    public static Task<string> HashOfAsync(string path, CancellationToken ct = default) =>
        ArchiveIo.HashFileAsync(path, ct);

    /// <summary>Reads a CookBook, eagerly decoding every variant image inside it.</summary>
    /// <param name="path">Archive path.</param>
    /// <param name="parallelism">How wide decoding may run; null means <see cref="Parallelism.Default"/>.</param>
    /// <returns>The loaded book. The caller owns it and must dispose it — that frees every
    /// decoded image in the tree. Its manifest's <c>PartialAlpha</c> is recomputed from its loaded
    /// recipes rather than trusting the stored value.</returns>
    /// <exception cref="InvalidDataException">The archive or a manifest inside it is unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">It declares a schema outside this build's supported range, including versions below the floor.</exception>
    public static LoadedCookBook Read(string path, Parallelism? parallelism = null)
    {
        using var source = new ArchiveInputBudget(path).OpenBookSource(false, default).GetAwaiter().GetResult();
        return ReadSnapshot(source, path, parallelism);
    }

    internal static LoadedCookBook ReadSnapshot(Stream source, string sourceName, Parallelism? parallelism = null, bool nativeItems = false)
    {
        var first = new ArchiveInputBudget(sourceName);
        using var zip = first.Open(source, leaveOpen: true);
        if (nativeItems) ArchivePeek.BindNativeAsync<CookBookManifest>(zip, first, default).GetAwaiter().GetResult();
        else ArchivePeek.RequireTree<CookBookManifest>(zip, first);
        var scope = new ArchiveInputBudget(sourceName);
        var manifest = ArchiveIo.ReadManifest<CookBookManifest>(zip, scope, nativeItems);
        var recipes = new List<LoadedRecipe>();
        try
        {
            foreach (var name in InOrder(ArchiveIo.EntryNamesUnder(zip, "recipes/"), manifest))
                recipes.Add(ArchiveIo.ReadNested(zip, name, scope.Child(name), (inner, child) => RecipeArchive.Read(inner, parallelism, child, nativeItems)));

            // Inside the try, not after it. The hash reads the whole file and can fail — on I/O, or
            // on cancellation in the async twin — and at this point `recipes` owns every decoded
            // variant image in the book with no other owner to free them.
            return Items.SelectionValidator.RegisterArchive(new LoadedCookBook
            {
                Manifest = Stamped(manifest, recipes),
                Recipes = recipes,
                SourceSha256 = ArchiveIo.HashSnapshot(source),
            });
        }
        catch
        {
            // Recipes already decoded (each owning its ingredients and their variant images)
            // before a later one threw have no other owner yet — dispose them before the
            // original exception propagates.
            foreach (var r in recipes) r.Dispose();
            throw;
        }
    }

    /// <summary>Writes a CookBook.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The book's manifest. Its <c>PartialAlpha</c> is ignored — the
    /// written value is recomputed from <paramref name="recipes"/>' images.</param>
    /// <param name="recipes">Recipes to nest inside it.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <param name="parallelism">How wide image encoding or decoding may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>A task that completes when the archive is written.</returns>
    public static async Task WriteAsync(string path, CookBookManifest manifest,
        IReadOnlyList<LoadedRecipe> recipes, CancellationToken ct = default, Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest, recipes);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        await WriteValidatedAsync(zip, manifest, recipes, ct, parallelism).ConfigureAwait(false);
    }

    private static async Task WriteValidatedAsync(ZipArchive zip, CookBookManifest manifest,
        IReadOnlyList<LoadedRecipe> recipes, CancellationToken ct, Parallelism? parallelism)
    {
        await ArchiveIo.WriteManifestAsync(zip, Stamped(manifest, recipes) with { SchemaVersion = Schema.ForWrite(manifest.SchemaVersion) }, ct).ConfigureAwait(false);
        foreach (var r in recipes)
            await ArchiveIo.WriteNestedAsync(zip, AuthoringContract.RecipeEntry(r.Manifest.Id),
                inner => RecipeArchive.WriteValidatedAsync(inner, r.Manifest, r.Ingredients, ct, parallelism), ct).ConfigureAwait(false);
    }

    /// <summary>Reads a CookBook, eagerly decoding every variant image inside it.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled.</exception>
    /// <param name="path">Archive path.</param>
    /// <param name="ct">Cancels the read. Anything already decoded is disposed before the
    /// cancellation propagates.</param>
    /// <param name="parallelism">How wide decoding may run; null means <see cref="Parallelism.Default"/>.</param>
    /// <returns>The loaded book; the caller owns it. Its manifest's <c>PartialAlpha</c> is
    /// recomputed from its loaded recipes rather than trusting the stored value.</returns>
    public static async Task<LoadedCookBook> ReadAsync(string path, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        using var source = await new ArchiveInputBudget(path).OpenBookSource(true, ct).ConfigureAwait(false);
        return await ReadSnapshotAsync(source, path, ct, parallelism).ConfigureAwait(false);
    }

    internal static async Task<LoadedCookBook> ReadSnapshotAsync(Stream source, string sourceName,
        CancellationToken ct, Parallelism? parallelism = null, bool nativeItems = false)
    {
        var recipes = new List<LoadedRecipe>();
        try
        {
            CookBookManifest manifest;
            var first = new ArchiveInputBudget(sourceName);
            using (var zip = first.Open(source, ct, leaveOpen: true))
            {
                if (nativeItems) await ArchivePeek.BindNativeAsync<CookBookManifest>(zip, first, ct).ConfigureAwait(false);
                else await ArchivePeek.RequireTreeAsync<CookBookManifest>(zip, first, ct).ConfigureAwait(false);
                var scope = new ArchiveInputBudget(sourceName);
                manifest = await ArchiveIo.ReadManifestAsync<CookBookManifest>(zip, ct, scope, nativeItems).ConfigureAwait(false);
                foreach (var name in InOrder(ArchiveIo.EntryNamesUnder(zip, "recipes/"), manifest))
                    recipes.Add(await ArchiveIo.ReadNestedAsync(zip, name, scope.Child(name), (inner, child, token) => RecipeArchive.ReadAsync(inner, token, parallelism, child, nativeItems), ct).ConfigureAwait(false));
            }

            // The hash is inside the try because cancellation genuinely lands here: this method
            // takes a CancellationToken as a first-class input, a GUI passes one that fires when the
            // user navigates away, and hashing awaits the whole held snapshot. Leaving it outside
            // stranded every decoded image in the book.
            return Items.SelectionValidator.RegisterArchive(new LoadedCookBook
            {
                Manifest = Stamped(manifest, recipes),
                Recipes = recipes,
                SourceSha256 = await ArchiveIo.HashSnapshotAsync(source, ct).ConfigureAwait(false),
            });
        }
        catch
        {
            foreach (var r in recipes) r.Dispose();
            throw;
        }
    }
    // Opt-in native operations never authorize an existing CLI, artist, or publish path.
    internal static LoadedCookBook ReadForNativeItems(string path, Parallelism? parallelism = null)
    {
        using var source = new ArchiveInputBudget(path).OpenBookSource(false, default).GetAwaiter().GetResult();
        return ReadSnapshot(source, path, parallelism, nativeItems: true);
    }

    internal static async Task<LoadedCookBook> ReadForNativeItemsAsync(string path, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        using var source = await new ArchiveInputBudget(path).OpenBookSource(true, ct).ConfigureAwait(false);
        return await ReadSnapshotAsync(source, path, ct, parallelism, nativeItems: true).ConfigureAwait(false);
    }

    internal static void WriteForNativeItems(string path, LoadedCookBook book, Parallelism? parallelism = null) =>
        AuthoringContract.SaveNative<CookBookManifest>(path, book, zip => WriteValidated(zip, book.Manifest, book.Recipes, parallelism));

    internal static Task WriteForNativeItemsAsync(string path, LoadedCookBook book, CancellationToken ct = default,
        Parallelism? parallelism = null) => AuthoringContract.SaveNativeAsync<CookBookManifest>(path, book,
            zip => WriteValidatedAsync(zip, book.Manifest, book.Recipes, ct, parallelism), ct);
}
