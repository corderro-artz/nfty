using System.Security.Cryptography;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Stats;

namespace Nfty.Core.Output;

public static partial class SetWriter
{
    /// <summary>Cook an ordinary or metadata-bearing saved CookBook into a new working Set with one private record per item.</summary>
    /// <param name="cookbookPath">Path to the saved source archive; the operation owns its verified snapshot.</param>
    /// <param name="options">Deterministic generation policy and count.</param>
    /// <param name="destination">New output folder in an existing parent. Existing content is never replaced.</param>
    /// <param name="setId">Optional stable collection address. Otherwise derived from the exact source, policy, rates and model configuration.</param>
    /// <param name="ratesPath">Optional private game-rate manifest. No game rates are invented when absent.</param>
    /// <param name="modelerFactory">Optional trusted adapter borrowing a separate decoding of the same saved bytes, not the cook's own images; recorded model settings are null on a fresh cook.</param>
    /// <param name="progress">Accepted output progress.</param>
    /// <param name="ct">Cancels without publishing an incomplete folder.</param>
    /// <returns>The manifest actually committed in the new folder.</returns>
    public static SetManifest CookCurrent(string cookbookPath, GenerateOptions options, string destination, string? setId = null,
        string? ratesPath = null, Func<LoadedCookBook, SetModels?, IAssetModeler?>? modelerFactory = null,
        IProgress<WriteProgress>? progress = null, CancellationToken ct = default) =>
        CookCurrentAsync(cookbookPath, options, destination, setId, ratesPath, modelerFactory, progress, ct).GetAwaiter().GetResult();

    /// <inheritdoc cref="CookCurrent"/>
    public static Task<SetManifest> CookCurrentAsync(string cookbookPath, GenerateOptions options, string destination,
        string? setId = null, string? ratesPath = null, Func<LoadedCookBook, SetModels?, IAssetModeler?>? modelerFactory = null,
        IProgress<WriteProgress>? progress = null, CancellationToken ct = default) =>
        FromSavedSource(cookbookPath, options, ratesPath, modelerFactory, null,
            (book, rates, models) => StageNative(book, options, destination,
                setId ?? DefaultSetId(book, options, rates, models), rates, models, progress, null, null, ct), ct);

    // Keep Wave Five's deterministic default ID; concurrency, output paths and platform settings never enter it.
    private static string DefaultSetId(LoadedCookBook book, GenerateOptions opts, BoundGameRates? rates, IAssetModeler? models) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            book.SourceSha256, opts.Seed, opts.Count, opts.EnforceUniqueDna, opts.RecipeId, opts.MaxRerollsPerAsset,
            rates = rates?.SnapshotDigest, models = models?.Options
        }, Json.Options)));

    /// <summary>Extend a current working Set into a new destination, preserving the original, all issued item identities and original media.</summary>
    /// <param name="cookbookPath">The matching saved source archive. Edited or unverifiable sources refuse before output.</param>
    /// <param name="sourceSetPath">Original working folder, its set.json, or a packed .set.</param>
    /// <param name="destination">A new destination outside the original Set. No in-place conversion.</param>
    /// <param name="additional">Additional count and seed; the policy must match the recorded policy.</param>
    /// <param name="ratesPath">The original private game-rate table when the original run used one.</param>
    /// <param name="modelerFactory">Trusted model adapter, borrowing a separate decode of the same source bytes and given the recorded configuration.</param>
    /// <param name="progress">Accepted output progress.</param>
    /// <param name="ct">Cancels without publishing an incomplete folder.</param>
    /// <returns>The manifest committed in the new location.</returns>
    public static SetManifest ExtendCurrent(string cookbookPath, string sourceSetPath, string destination, GenerateOptions additional,
        string? ratesPath = null, Func<LoadedCookBook, SetModels?, IAssetModeler?>? modelerFactory = null,
        IProgress<WriteProgress>? progress = null, CancellationToken ct = default) =>
        ExtendCurrentAsync(cookbookPath, sourceSetPath, destination, additional, ratesPath, modelerFactory, progress, ct).GetAwaiter().GetResult();

    /// <inheritdoc cref="ExtendCurrent"/>
    public static Task<SetManifest> ExtendCurrentAsync(string cookbookPath, string sourceSetPath, string destination, GenerateOptions additional,
        string? ratesPath = null, Func<LoadedCookBook, SetModels?, IAssetModeler?>? modelerFactory = null,
        IProgress<WriteProgress>? progress = null, CancellationToken ct = default) =>
        WithVerifiedParent(sourceSetPath, destination, async (original, digest, source, dest) =>
            await FromSavedSource(cookbookPath, additional, ratesPath, modelerFactory, original, (book,rates,models) =>
                StageNative(book,additional,dest,original.SetId!,rates,models,progress,source,(original,digest),ct), ct)
                .ConfigureAwait(false), ct);

    private static async Task<SetManifest> FromSavedSource(string path, GenerateOptions options, string? ratesPath,
        Func<LoadedCookBook, SetModels?, IAssetModeler?>? modelerFactory, SetManifest? original,
        Func<LoadedCookBook, BoundGameRates?, IAssetModeler?, Task<SetManifest>> write, CancellationToken ct)
    {
        using var source = await new ArchiveInputBudget(path).OpenBookSource(true, ct).ConfigureAwait(false);
        using var book = await CookBookArchive.ReadSnapshotAsync(source, path, ct, options.Parallelism, nativeItems:true).ConfigureAwait(false);
        if (original is not null) RequireSourceMatch(book, original);
        var rates = ratesPath is null ? null : BookRateTargets.Read(book, ratesPath, ct, options.RecipeId);
        if (modelerFactory is null) return await write(book, rates, null).ConfigureAwait(false);
        // Model adapters may hold or mutate images. Never loan out the authenticated generator's graph.
        // Rewind our SAME already verified snapshot: a second open-by-name could see a different archive.
        source.Position = 0;
        using var modelBook = await CookBookArchive.ReadSnapshotAsync(source, path, ct, options.Parallelism, nativeItems:true).ConfigureAwait(false);
        NativeItemCodec.Check(modelBook.SourceSha256 == book.SourceSha256);
        var models = modelerFactory(modelBook, original?.Models);
        return await write(book, rates, models).ConfigureAwait(false);
    }

    private static void RequireSourceMatch(LoadedCookBook book, SetManifest original)
    {
        if(original.CookbookSha256 != book.SourceSha256 || original.GeneratorVersion != GeneratorVersion ||
            original.Symbol != book.Manifest.Collection.Symbol || original.Name != book.Manifest.Collection.Name)
            throw new InvalidDataException("The saved CookBook does not match this working Set. Open its original CookBook, or re-cook the changed design to a new Set.");
    }

    /// <summary>Pack exactly the verified native files into a new .set archive, without adding unrelated files.</summary>
    /// <param name="sourceDirectory">The current working Set.</param>
    /// <param name="archive">New archive path outside the working Set.</param>
    /// <param name="ct">Cancels without replacing anything.</param>
    public static void PackCurrent(string sourceDirectory,string archive,CancellationToken ct=default) => PackNative(sourceDirectory,archive,ct);

    /// <inheritdoc cref="PackCurrent"/>
    public static Task PackCurrentAsync(string sourceDirectory,string archive,CancellationToken ct=default) => PackNativeAsync(sourceDirectory,archive,ct);
}
