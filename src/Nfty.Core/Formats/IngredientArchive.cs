using System.IO.Compression;
using System.Buffers;
using System.Buffers.Binary;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Formats;

/// <summary>Reads and writes <c>.igt</c> archives — a manifest plus one PNG per variant, plus an
/// optional depth map per variant. The <c>ZipArchive</c> overloads exist so a Recipe can nest one
/// without going through a file.</summary>
public static class IngredientArchive
{
    /// <summary>Stamps <see cref="IngredientManifest.PartialAlpha"/> from the actual pixels rather
    /// than trusting whatever the caller (a writer) or the file (a reader) said. Shared by every
    /// sync/async write and read path so they cannot drift on the definition.</summary>
    private static IngredientManifest Stamped(IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages) =>
        manifest with { PartialAlpha = Opacity.HasPartialAlpha(variantImages.Values) };

    /// <summary>The bytes to write for one variant's depth map, or <c>null</c> when nothing should
    /// be written at all — either the map was never painted (flat), or painting over a since-erased
    /// pixel left it flat once the write zeroes depth over transparency.</summary>
    /// <param name="ingredientId">The owning ingredient's id, for the size-mismatch message.</param>
    /// <param name="variantId">The variant's id, for the size-mismatch message.</param>
    /// <param name="image">The variant's decoded image — the map must share its dimensions.</param>
    /// <param name="map">The depth map as authored, before transparency is zeroed.</param>
    /// <exception cref="ArgumentException"><paramref name="map"/>'s dimensions differ from
    /// <paramref name="image"/>'s — a caller bug, not a file problem.</exception>
    /// <remarks>
    /// <b>Internal, not private</b> — <c>MenuWriter</c> (<c>Nfty.Core.Publish</c>) writes the same
    /// <c>depth/</c> entries into a <c>.mnu</c> and must apply the exact same zero-over-transparency
    /// rule; a map already zeroed by an <c>.igt</c> write is not something a Menu write can rely on
    /// (the Menu is projected straight from the in-memory <see cref="LoadedIngredient.Depths"/>, not
    /// from a round trip through a written <c>.igt</c>), so the rule has to run again either way.
    /// Shared here rather than copy-pasted so the two writers cannot drift on the definition.
    /// </remarks>
    internal static byte[]? DepthBytesToWrite(string ingredientId, string variantId,
        Image<Rgba32> image, DepthMap map)
    {
        if (map.Width != image.Width || map.Height != image.Height)
            throw new ArgumentException(
                $"Depth map for ingredient '{ingredientId}' variant '{variantId}' is "
                + $"{map.Width}x{map.Height}; its image is {image.Width}x{image.Height}.");

        var bytes = map.ToBytes();
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    if (Opacity.IsSolid(row[x])) continue;
                    int i = (y * map.Width + x) * 2;
                    bytes[i] = 0;
                    bytes[i + 1] = 0;
                }
            }
        });

        return Array.Exists(bytes, b => b != 0) ? bytes : null;
    }

    /// <summary>Writes an Ingredient into an already-open archive.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The ingredient's manifest. Its <c>PartialAlpha</c> is ignored — the
    /// written value is recomputed from <paramref name="variantImages"/>.</param>
    /// <param name="variantImages">One image per variant id.</param>
    /// <param name="depths">Depth maps by variant id. A variant with no entry, or whose entry is
    /// flat once zeroed over transparency, gets no <c>depth/</c> entry at all. An entry whose key
    /// is not one of this manifest's variants is ignored.</param>
    /// <param name="parallelism">How wide PNG encoding (or decoding) may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    public static void Write(ZipArchive zip, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages,
        IReadOnlyDictionary<string, DepthMap> depths, Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest);
        WriteValidated(zip, manifest, variantImages, depths, parallelism);
    }

    internal static void WriteValidated(ZipArchive zip, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages,
        IReadOnlyDictionary<string, DepthMap> depths, Parallelism? parallelism)
    {
        var (png, depth) = EncodeVariants(manifest, variantImages, depths, parallelism, CancellationToken.None);
        WriteEncoded(zip, manifest, variantImages, png, depth);
    }

    /// <summary>
    /// Encodes every variant's PNG and depth entry in parallel, into slots indexed by manifest
    /// position. Nothing touches the archive, so a failure here leaves it (and the file) untouched.
    /// </summary>
    /// <remarks>Encode wide, write narrow: a <c>ZipArchive</c>'s entries share one stream, so the
    /// caller writes the returned bytes sequentially in manifest order — the entry order, and so the
    /// archive bytes, are the same at any thread count. The images are only read, never disposed.</remarks>
    private static (byte[][] Png, byte[]?[] Depth) EncodeVariants(IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages, IReadOnlyDictionary<string, DepthMap> depths,
        Parallelism? parallelism, CancellationToken ct)
    {
        var variants = manifest.Variants;
        var png = new byte[variants.Count][];
        var depth = new byte[]?[variants.Count];
        ParallelWork.For(variants.Count, parallelism ?? Parallelism.Default, ct, i =>
        {
            var id = variants[i].Id;
            var image = variantImages[id];
            png[i] = ArchiveIo.EncodePng(image);
            if (depths.TryGetValue(id, out var map))
                depth[i] = DepthBytesToWrite(manifest.Id, id, image, map);
        });
        return (png, depth);
    }

    /// <summary>For each variant, the wrong-length message <see cref="ReadDepths"/> and its async
    /// twin both throw — shared so they cannot drift on wording, and reused by
    /// <see cref="ArchiveIo.TryReadBytes"/>'s early, pre-read refusal so a mismatch is reported in
    /// the exact same words whether it is caught before or after the entry is inflated.</summary>
    private static InvalidDataException WrongLength(
        string ingredientId, string variantId, long len, Image<Rgba32> image) =>
        new($"Ingredient '{ingredientId}' variant '{variantId}' has a {len}-byte depth map; "
            + $"its {image.Width}x{image.Height} image needs {image.Width * image.Height * 2}.");

    /// <summary>Reads every variant's depth map, when it has one.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The ingredient's manifest.</param>
    /// <param name="images">The already-decoded variant images, to check each map's size against.</param>
    /// <exception cref="InvalidDataException">A stored depth entry's length disagrees with its
    /// variant image's dimensions.</exception>
    private static Dictionary<string, DepthMap> ReadDepths(
        ZipArchive zip, IngredientManifest manifest, IReadOnlyDictionary<string, Image<Rgba32>> images)
    {
        var depths = new Dictionary<string, DepthMap>();
        foreach (var v in manifest.Variants)
        {
            var image = images[v.Id];
            int expected = image.Width * image.Height * 2;
            // The size check happens twice on purpose: ArchiveIo refuses early, against the entry's
            // stored (uncompressed) length, before a hostile or malformed entry is inflated at all;
            // this one stays as the authority, checking the bytes that were actually read.
            var bytes = ArchiveIo.TryReadBytes(zip, $"depth/{v.Id}.dep", expected,
                len => WrongLength(manifest.Id, v.Id, len, image));
            if (bytes is null) continue;
            if (bytes.Length != expected)
                throw WrongLength(manifest.Id, v.Id, bytes.Length, image);
            depths[v.Id] = DepthMap.FromBytes(image.Width, image.Height, bytes);
        }
        return depths;
    }

    /// <summary>Reads every variant's depth map, when it has one.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The ingredient's manifest.</param>
    /// <param name="images">The already-decoded variant images, to check each map's size against.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="InvalidDataException">A stored depth entry's length disagrees with its
    /// variant image's dimensions.</exception>
    private static async Task<Dictionary<string, DepthMap>> ReadDepthsAsync(
        ZipArchive zip, IngredientManifest manifest, IReadOnlyDictionary<string, Image<Rgba32>> images,
        CancellationToken ct)
    {
        var depths = new Dictionary<string, DepthMap>();
        foreach (var v in manifest.Variants)
        {
            var image = images[v.Id];
            int expected = image.Width * image.Height * 2;
            var bytes = await ArchiveIo.TryReadBytesAsync(zip, $"depth/{v.Id}.dep", ct, expected,
                len => WrongLength(manifest.Id, v.Id, len, image)).ConfigureAwait(false);
            if (bytes is null) continue;
            if (bytes.Length != expected)
                throw WrongLength(manifest.Id, v.Id, bytes.Length, image);
            depths[v.Id] = DepthMap.FromBytes(image.Width, image.Height, bytes);
        }
        return depths;
    }

    /// <summary>Reads an Ingredient from an already-open archive, decoding every variant PNG.</summary>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <param name="zip">The open archive.</param>
    /// <param name="parallelism">How wide PNG encoding (or decoding) may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>The loaded ingredient; the caller owns it. Its manifest's <c>PartialAlpha</c> is
    /// recomputed from the decoded images rather than trusting the stored value.</returns>
    /// <exception cref="InvalidDataException">A stored depth entry's length disagrees with its
    /// variant image's dimensions.</exception>
    public static LoadedIngredient Read(ZipArchive zip, Parallelism? parallelism = null) =>
        Read(zip, parallelism, new ArchiveInputBudget("ingredient"));

    internal static LoadedIngredient Read(ZipArchive zip, Parallelism? parallelism, ArchiveInputBudget scope, bool nativeItems = false)
    {
        var manifest = ArchiveIo.ReadManifest<IngredientManifest>(zip, scope, nativeItems);
        var images = DecodeVariants(zip, manifest, parallelism);
        Dictionary<string, DepthMap> depths;
        try
        {
            depths = ReadDepths(zip, manifest, images);
        }
        catch
        {
            foreach (var img in images.Values) img.Dispose();
            throw;
        }
        return new LoadedIngredient { Manifest = Stamped(manifest, images), VariantImages = images, Depths = depths };
    }

    /// <summary>
    /// Variant ids must be unique within an ingredient: they key the variant-image dictionary,
    /// and a hand-edited (or otherwise malformed) archive could carry duplicates. Catch that here,
    /// before either <see cref="Read(ZipArchive, Parallelism?)"/> or <see cref="ReadAsync(ZipArchive, CancellationToken, Parallelism?)"/>
    /// builds that dictionary, so both fail the same way with a message that names the file's
    /// actual problem instead of a raw "same key" exception from the framework.
    /// </summary>
    internal static void EnsureUniqueVariantIds(IngredientManifest manifest)
    {
        var seen = new HashSet<string>(ArchiveInputBudget.MemberComparer);
        foreach (var v in manifest.Variants)
        {
            if (!AuthoringContract.IsMemberId(v.Id, "variant"))
                throw new InvalidDataException($"Ingredient '{manifest.Id}' has invalid archive member id '{v.Id}'.");
            if (!seen.Add(v.Id))
                throw new InvalidDataException(
                    $"Ingredient '{manifest.Id}' has duplicate variant id '{v.Id}'; every variant must have a unique id.");
        }
    }

    /// <summary>Writes an Ingredient to a file.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The ingredient's manifest.</param>
    /// <param name="variantImages">One image per variant id.</param>
    /// <param name="depths">Depth maps by variant id.</param>
    /// <param name="parallelism">How wide PNG encoding (or decoding) may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    public static void Write(string path, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages,
        IReadOnlyDictionary<string, DepthMap> depths, Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest);
        // Encode before the file exists: a variant that cannot be encoded leaves no archive behind.
        var (png, depth) = EncodeVariants(manifest, variantImages, depths, parallelism, CancellationToken.None);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEncoded(zip, manifest, variantImages, png, depth);
    }

    /// <summary>Writes the manifest and the already-encoded entries, in manifest order.</summary>
    private static void WriteEncoded(ZipArchive zip, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages, byte[][] png, byte[]?[] depth)
    {
        ArchiveIo.WriteManifest(zip, Stamped(manifest, variantImages) with { SchemaVersion = Schema.ForWrite(manifest.SchemaVersion) });
        for (var i = 0; i < manifest.Variants.Count; i++)
        {
            var id = manifest.Variants[i].Id;
            ArchiveIo.WriteBytes(zip, AuthoringContract.VariantEntry(id), png[i]);
            if (depth[i] is { } bytes) ArchiveIo.WriteBytes(zip, AuthoringContract.DepthEntry(id), bytes);
        }
    }

    /// <summary>Reads an Ingredient from a file, decoding every variant PNG.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <param name="path">Archive path.</param>
    /// <param name="parallelism">How wide PNG encoding (or decoding) may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>The loaded ingredient; the caller owns it and must dispose it.</returns>
    public static LoadedIngredient Read(string path, Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile();
        return Read(zip, parallelism, scope);
    }

    /// <summary>Writes an Ingredient into an already-open archive.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The ingredient's manifest.</param>
    /// <param name="variantImages">One image per variant id.</param>
    /// <param name="depths">Depth maps by variant id. See the sync overload for the write rules.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <param name="parallelism">How wide PNG encoding (or decoding) may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>A task that completes when it is written.</returns>
    public static async Task WriteAsync(ZipArchive zip, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages,
        IReadOnlyDictionary<string, DepthMap> depths, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest);
        await WriteValidatedAsync(zip, manifest, variantImages, depths, ct, parallelism).ConfigureAwait(false);
    }

    internal static async Task WriteValidatedAsync(ZipArchive zip, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages,
        IReadOnlyDictionary<string, DepthMap> depths, CancellationToken ct,
        Parallelism? parallelism)
    {
        // The encode is the expensive, CPU-bound half: off the caller's thread, so an async save
        // started from the UI thread neither freezes it nor completes before it can be observed.
        var (png, depth) = await Task.Run(() => EncodeVariants(manifest, variantImages, depths, parallelism, ct), ct)
            .ConfigureAwait(false);
        await WriteEncodedAsync(zip, manifest, variantImages, png, depth, ct).ConfigureAwait(false);
    }

    /// <summary>Async twin of <see cref="WriteEncoded"/>.</summary>
    private static async Task WriteEncodedAsync(ZipArchive zip, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages, byte[][] png, byte[]?[] depth,
        CancellationToken ct)
    {
        await ArchiveIo.WriteManifestAsync(zip, Stamped(manifest, variantImages) with { SchemaVersion = Schema.ForWrite(manifest.SchemaVersion) }, ct).ConfigureAwait(false);
        for (var i = 0; i < manifest.Variants.Count; i++)
        {
            var id = manifest.Variants[i].Id;
            await ArchiveIo.WriteBytesAsync(zip, AuthoringContract.VariantEntry(id), png[i], ct).ConfigureAwait(false);
            if (depth[i] is { } bytes)
                await ArchiveIo.WriteBytesAsync(zip, AuthoringContract.DepthEntry(id), bytes, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads an Ingredient from an already-open archive.</summary>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <param name="zip">The open archive.</param>
    /// <param name="ct">Cancels the read; anything already decoded is disposed first.</param>
    /// <param name="parallelism">How wide PNG encoding (or decoding) may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>The loaded ingredient; the caller owns it. Its manifest's <c>PartialAlpha</c> is
    /// recomputed from the decoded images rather than trusting the stored value.</returns>
    /// <exception cref="InvalidDataException">A stored depth entry's length disagrees with its
    /// variant image's dimensions.</exception>
    public static Task<LoadedIngredient> ReadAsync(ZipArchive zip, CancellationToken ct = default,
        Parallelism? parallelism = null) =>
        ReadAsync(zip, ct, parallelism, new ArchiveInputBudget("ingredient"));

    internal static async Task<LoadedIngredient> ReadAsync(ZipArchive zip, CancellationToken ct,
        Parallelism? parallelism, ArchiveInputBudget scope, bool nativeItems = false)
    {
        var manifest = await ArchiveIo.ReadManifestAsync<IngredientManifest>(zip, ct, scope, nativeItems).ConfigureAwait(false);
        var images = await DecodeVariantsAsync(zip, manifest, ct, parallelism).ConfigureAwait(false);
        Dictionary<string, DepthMap> depths;
        try
        {
            depths = await ReadDepthsAsync(zip, manifest, images, ct).ConfigureAwait(false);
        }
        catch
        {
            foreach (var img in images.Values) img.Dispose();
            throw;
        }
        return new LoadedIngredient
        {
            Manifest = Stamped(manifest, images),
            VariantImages = images,
            Depths = depths,
        };
    }

    /// <summary>Writes an Ingredient to a file.</summary>
    /// <param name="path">Destination path.</param>
    /// <param name="manifest">The ingredient's manifest.</param>
    /// <param name="variantImages">One image per variant id.</param>
    /// <param name="depths">Depth maps by variant id.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <param name="parallelism">How wide PNG encoding (or decoding) may run; null means <see cref="Parallelism.Default"/>. Never changes the bytes.</param>
    /// <returns>A task that completes when it is written.</returns>
    public static async Task WriteAsync(string path, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> variantImages,
        IReadOnlyDictionary<string, DepthMap> depths, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        AuthoringContract.Require(manifest);
        // The encode is the expensive, CPU-bound half: off the caller's thread, so an async save
        // started from the UI thread neither freezes it nor completes before it can be observed.
        var (png, depth) = await Task.Run(() => EncodeVariants(manifest, variantImages, depths, parallelism, ct), ct)
            .ConfigureAwait(false);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        await WriteEncodedAsync(zip, manifest, variantImages, png, depth, ct).ConfigureAwait(false);
    }

    /// <summary>Reads an Ingredient from a file.</summary>
    /// <exception cref="InvalidDataException">The archive, or a manifest or image inside it, is missing or unreadable.</exception>
    /// <exception cref="UnsupportedSchemaVersionException">A manifest declares a schema this build does not read: newer than <see cref="Schema.Current"/>, or older than <see cref="Schema.Oldest"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was canceled.</exception>
    /// <param name="path">Archive path.</param>
    /// <param name="ct">Cancels the read; anything already decoded is disposed first.</param>
    /// <param name="parallelism">How wide decoding may run; null means <see cref="Parallelism.Default"/>.</param>
    /// <returns>The loaded ingredient; the caller owns it.</returns>
    public static async Task<LoadedIngredient> ReadAsync(string path, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var zip = scope.OpenFile(ct);
        return await ReadAsync(zip, ct, parallelism, scope).ConfigureAwait(false);
    }

    /// <summary>
    /// Extracts every variant PNG in manifest order, then decodes them in parallel.
    /// </summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The ingredient's manifest, which fixes the order.</param>
    /// <param name="parallelism">How wide decoding may run; null means <see cref="Parallelism.Default"/>.</param>
    /// <returns>The decoded images by variant id, inserted in manifest order.</returns>
    /// <remarks>
    /// <para>Two phases, because the two halves have opposite threading rules. A ZipArchive's
    /// entries share one stream, so extraction is sequential and always will be. Decoding is pure
    /// and is the expensive half — a 1000px PNG costs an order of magnitude more to decode than to
    /// pull out of the zip — so that is the half that runs wide.</para>
    ///
    /// <para>The dictionary is filled afterwards, in <b>manifest order</b>, never from the parallel
    /// loop. Insertion order is observable when anything enumerates VariantImages, and an order that
    /// depended on which decode finished first would be an order that varied by machine.</para>
    /// </remarks>
    private static Dictionary<string, Image<Rgba32>> DecodeVariants(
        ZipArchive zip, IngredientManifest manifest, Parallelism? parallelism)
    {
        var variants = manifest.Variants;
        var encoded = new byte[variants.Count][];
        for (var i = 0; i < variants.Count; i++)
            encoded[i] = ArchiveIo.ReadImageBytes(zip, $"variants/{variants[i].Id}.png");

        var decoded = new Image<Rgba32>[variants.Count];
        try
        {
            ParallelWork.For(variants.Count, parallelism ?? Parallelism.Default, CancellationToken.None,
                i => decoded[i] = ArchiveIo.DecodeImage(encoded[i]));
        }
        catch
        {
            // A corrupt PNG can throw after its neighbours decoded fine. Those have no other owner
            // yet, so strand-free means disposing them before the original exception propagates.
            foreach (var img in decoded) img?.Dispose();
            throw;
        }

        var images = new Dictionary<string, Image<Rgba32>>(variants.Count);
        for (var i = 0; i < variants.Count; i++) images[variants[i].Id] = decoded[i];
        return images;
    }

    /// <summary>Extracts every variant PNG in manifest order, then decodes them in parallel.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="manifest">The ingredient's manifest, which fixes the order.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <param name="parallelism">How wide decoding may run; null means <see cref="Parallelism.Default"/>.</param>
    /// <returns>The decoded images by variant id, inserted in manifest order.</returns>
    /// <inheritdoc cref="DecodeVariants" path="/remarks"/>
    private static async Task<Dictionary<string, Image<Rgba32>>> DecodeVariantsAsync(
        ZipArchive zip, IngredientManifest manifest, CancellationToken ct, Parallelism? parallelism)
    {
        var variants = manifest.Variants;
        var encoded = new byte[variants.Count][];
        for (var i = 0; i < variants.Count; i++)
            encoded[i] = await ArchiveIo.ReadImageBytesAsync(zip, $"variants/{variants[i].Id}.png", ct).ConfigureAwait(false);

        var decoded = new Image<Rgba32>[variants.Count];
        try
        {
            ParallelWork.For(variants.Count, parallelism ?? Parallelism.Default, ct, i => decoded[i] = ArchiveIo.DecodeImage(encoded[i]));
        }
        catch
        {
            foreach (var img in decoded) img?.Dispose();
            throw;
        }

        var images = new Dictionary<string, Image<Rgba32>>(variants.Count);
        for (var i = 0; i < variants.Count; i++) images[variants[i].Id] = decoded[i];
        return images;
    }
    // This is only the bounded PNG envelope, not a decoder. Dimensions and a single still
    // frame constrain allocation; actual pixels still go through the existing ImageFormats path.
    internal static void CheckNativePng(Stream input, long remaining, ArchiveInputBudget scope, CancellationToken ct)
    {
        static InvalidDataException Invalid() => new("Native variant requires one complete still PNG.");
        Span<byte> head = stackalloc byte[8];
        if (remaining < 33) throw Invalid();
        input.ReadExactly(head);
        if (!head.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw Invalid();
        remaining -= 8;
        bool first = true, seenData = false;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (remaining >= 12)
            {
                ct.ThrowIfCancellationRequested();
                input.ReadExactly(head);
                long length = BinaryPrimitives.ReadUInt32BigEndian(head);
                remaining -= 12; // chunk length, type, CRC
                if (length > remaining) throw Invalid();
                var type = head[4..];
                bool ihdr = type.SequenceEqual("IHDR"u8), end = type.SequenceEqual("IEND"u8);
                if (first != ihdr || ihdr && length != 13 || end && (length != 0 || !seenData || remaining != 0)
                    || type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8))
                    throw Invalid();
                if (type.SequenceEqual("IDAT"u8)) seenData = true;
                first = false;
                if (ihdr)
                {
                    input.ReadExactly(head);
                    scope.ChargeNativePixels(BinaryPrimitives.ReadInt32BigEndian(head), BinaryPrimitives.ReadInt32BigEndian(head[4..]));
                    remaining -= 8;
                    length -= 8;
                }
                remaining -= length;
                // Chunk bytes + CRC are consumed in bounded chunks without allocating on the
                // embedded length. The product decoder validates image data on the subsequent pass.
                long skip = length + 4;
                while (skip > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(skip, scratch.Length);
                    input.ReadExactly(scratch.AsSpan(0, n));
                    skip -= n;
                }
                if (end)
                {
                    if (input.ReadByte() != -1) throw Invalid();
                    return;
                }
            }
            throw Invalid();
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }

    internal static LoadedIngredient ReadForNativeItems(string path, Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var source = scope.OpenBookSource(false, default).GetAwaiter().GetResult();
        using var zip = scope.Open(source, leaveOpen: true);
        ArchivePeek.BindNativeAsync<IngredientManifest>(zip, scope, default).GetAwaiter().GetResult();
        return Read(zip, parallelism, new ArchiveInputBudget(path), nativeItems: true);
    }

    internal static async Task<LoadedIngredient> ReadForNativeItemsAsync(string path, CancellationToken ct = default,
        Parallelism? parallelism = null)
    {
        var scope = new ArchiveInputBudget(path);
        using var source = await scope.OpenBookSource(true, ct).ConfigureAwait(false);
        using var zip = scope.Open(source, ct, leaveOpen: true);
        await ArchivePeek.BindNativeAsync<IngredientManifest>(zip, scope, ct).ConfigureAwait(false);
        return await ReadAsync(zip, ct, parallelism, new ArchiveInputBudget(path), nativeItems: true).ConfigureAwait(false);
    }

    internal static void WriteForNativeItems(string path, LoadedIngredient ingredient, Parallelism? parallelism = null) =>
        AuthoringContract.SaveNative<IngredientManifest>(path, ingredient, zip => WriteValidated(zip, ingredient.Manifest, ingredient.VariantImages, ingredient.Depths, parallelism));

    internal static Task WriteForNativeItemsAsync(string path, LoadedIngredient ingredient, CancellationToken ct = default,
        Parallelism? parallelism = null) => AuthoringContract.SaveNativeAsync<IngredientManifest>(path, ingredient,
            zip => WriteValidatedAsync(zip, ingredient.Manifest, ingredient.VariantImages, ingredient.Depths, ct, parallelism), ct);
}
