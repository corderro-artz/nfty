using Nfty.Core.Imaging;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Formats;

internal static class ArchiveIo
{
    public static void WriteManifest<T>(ZipArchive zip, T manifest)
    {
        var entry = zip.CreateEntry("manifest.json");
        using var s = entry.Open();
        JsonSerializer.Serialize(s, manifest, Json.Options);
    }

    private static readonly JsonSerializerOptions Wire = new(Json.Options) { MaxDepth = 32 };

    public static T ReadManifest<T>(ZipArchive zip) where T : ISchemaVersioned =>
        ReadManifest<T>(zip, new ArchiveInputBudget("archive"));

    internal static T ReadManifest<T>(ZipArchive zip, ArchiveInputBudget scope, bool inspectRich = false,
        CancellationToken ct = default) where T : ISchemaVersioned
    {
        scope.Inspect(zip, ct);
        var entry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException($"{scope.Source}: archive is missing manifest.json.");
        using var input = entry.Open();
        using var data = ArchiveInputBudget.Extract(input, entry.Length, ct);
        return Bind<T>(data, scope, scope.Source + "!manifest.json", inspectRich, ct);
    }

    // One loose/ZIP boundary: cap bytes before allocation, check the same required fields/grammar,
    // and preserve the actual source path. The CLI must not read a whole unbounded string first.
    internal static T ReadLoose<T>(string path, bool inspectRich = false, CancellationToken ct = default,
        ArchiveReadLimits? limits = null) where T : ISchemaVersioned
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        var scope = new ArchiveInputBudget(path, limits);
        long length = input.Length;
        scope.ChargeManifest(length);
        using var data = ArchiveInputBudget.Extract(input, length, ct);
        return Bind<T>(data, scope, path, inspectRich, ct);
    }

    private static T Bind<T>(MemoryStream data, ArchiveInputBudget scope, string source, bool inspectRich,
        CancellationToken ct) where T : ISchemaVersioned
    {
        ct.ThrowIfCancellationRequested();
        var bytes = data.GetBuffer().AsSpan(0, checked((int)data.Length));
        if (bytes.StartsWith(System.Text.Encoding.UTF8.Preamble)) bytes = bytes[3..];
        T? manifest;
        try
        {
            if (typeof(T) == typeof(CookBookManifest) || typeof(T) == typeof(RecipeManifest)
                || typeof(T) == typeof(IngredientManifest))
                CheckDiscriminators(bytes, source, scope, ct);
            manifest = JsonSerializer.Deserialize<T>(bytes, Wire);
        }
        catch (JsonException ex)
        {
            string label = source.EndsWith("!manifest.json", StringComparison.Ordinal) ? "manifest.json" : source;
            throw new InvalidDataException($"{label} is not a readable {typeof(T).Name} ({source}): {ex.Message}", ex);
        }
        if (manifest is null) throw new InvalidDataException($"{source} deserialized to null.");
        try { UnsupportedSchemaVersionException.Require(manifest); }
        catch (UnsupportedSchemaVersionException ex)
        {
            throw new UnsupportedSchemaVersionException(ex.Found, ex.Supported, $"{source}: {ex.Message}");
        }
        var problems = ManifestStructure.OfManifest(manifest, scope, inspectRich);
        if (problems.Count > 0)
            throw new InvalidDataException($"{source} is not a readable {typeof(T).Name}: " + string.Join(" ", problems));
        if (manifest is IngredientManifest ingredient) IngredientArchive.EnsureUniqueVariantIds(ingredient);
        if (scope.AmbiguousMembers) throw new InvalidDataException($"{scope.Source}: ambiguous archive entry name.");
        ct.ThrowIfCancellationRequested();
        return manifest;
    }

    // Never bind the fields of a version we do not understand. Scan just the discriminators,
    // without allocating a DOM or interpreting any current DTO; order is immaterial.
    private static void CheckDiscriminators(ReadOnlySpan<byte> bytes, string source, ArchiveInputBudget scope, CancellationToken ct)
    {
        var r = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 32 });
        if (!r.Read()) throw new JsonException("Expected a manifest object.");
        if (r.TokenType == JsonTokenType.Null) throw new JsonException("A manifest must not be null.");
        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected a manifest object.");
        int? version = null;
        int blockStart = 0, blockEnd = 0, variantsStart = 0, variantsEnd = 0;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            bool schema = r.ValueTextEquals("schemaVersion"u8), block = r.ValueTextEquals("itemMetadata"u8),
                variants = r.ValueTextEquals("variants"u8);
            if (!r.Read()) throw new JsonException("Missing property value.");
            int start = checked((int)r.TokenStartIndex);
            if (schema) ReadNumber(ref r, ref version, "schemaVersion");
            SkipValue(ref r, ct);
            if (block)
            {
                if (blockEnd != 0) throw new JsonException("Duplicate itemMetadata.");
                blockStart = start; blockEnd = (int)r.BytesConsumed;
            }
            if (variants) { variantsStart = start; variantsEnd = (int)r.BytesConsumed; }
        }
        if (r.TokenType != JsonTokenType.EndObject || r.Read()) throw new JsonException("Expected one manifest object.");
        if (!version.HasValue) throw new JsonException("Missing required schemaVersion.");
        if (version < Schema.Oldest || version > Schema.Current)
        {
            string reason = version < 1 ? $"schemaVersion must be at least 1; {version} is not a valid schema."
                : version < Schema.Oldest
                ? $"this build no longer reads schemaVersion {version}; the oldest supported is {Schema.Oldest}."
                : $"this build supports up to schemaVersion {Schema.Current}.";
            throw new UnsupportedSchemaVersionException(version.Value, Schema.Current, $"{source} declares schemaVersion {version}; {reason}");
        }
        if (blockEnd != 0)
            CheckFormat(bytes[blockStart..blockEnd], scope.Level == 1, ct);
        if (variantsEnd != 0)
        {
            var v = new Utf8JsonReader(bytes[variantsStart..variantsEnd], new JsonReaderOptions { MaxDepth = 32 });
            while (v.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (v.CurrentDepth != 2 || v.TokenType != JsonTokenType.PropertyName || !v.ValueTextEquals("itemMetadata"u8)) continue;
                if (!v.Read()) throw new JsonException("Missing variant itemMetadata.");
                int start = (int)v.TokenStartIndex;
                SkipValue(ref v, ct);
                CheckFormat(bytes[(variantsStart + start)..(variantsStart + (int)v.BytesConsumed)], false, ct);
            }
        }
    }

    private static void CheckFormat(ReadOnlySpan<byte> bytes, bool root, CancellationToken ct)
    {
        var r = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 32 });
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected an itemMetadata object.");
        int? format = null;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            bool isFormat = r.ValueTextEquals("format"u8);
            if (!r.Read()) throw new JsonException("Missing itemMetadata property value.");
            if (isFormat) ReadNumber(ref r, ref format, "itemMetadata.format");
            SkipValue(ref r, ct);
        }
        if (format is not null && format != 1)
            throw new JsonException($"itemMetadata.format requires 1; found {format}.");
        if (root && format is null) throw new JsonException("itemMetadata.format requires 1; found (missing).");
    }

    private static void ReadNumber(ref Utf8JsonReader r, ref int? dest, string name)
    {
        if (dest.HasValue) throw new JsonException($"Duplicate {name}.");
        if (r.TokenType != JsonTokenType.Number || !r.TryGetInt32(out int n)) throw new JsonException($"{name} must be an integer.");
        dest = n;
    }

    private static void SkipValue(ref Utf8JsonReader r, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (r.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)) return;
        int depth = r.CurrentDepth;
        do
        {
            if (!r.Read()) throw new JsonException("Incomplete value.");
            ct.ThrowIfCancellationRequested();
        } while (r.CurrentDepth != depth);
    }

    public static void WriteImage(ZipArchive zip, string name, Image<Rgba32> img)
    {
        var entry = zip.CreateEntry(name);
        using var s = entry.Open();
        img.Save(s, new PngEncoder());
    }

    /// <summary>
    /// Extracts one entry's bytes without decoding them.
    /// </summary>
    /// <exception cref="InvalidDataException">The archive has no entry with that name.</exception>
    /// <param name="zip">The open archive.</param>
    /// <param name="name">The entry to read.</param>
    /// <returns>The entry's bytes.</returns>
    /// <remarks>
    /// Split from the decode because the two have opposite threading rules. A
    /// <see cref="ZipArchive"/>'s entries share one underlying stream, so it is <b>not</b>
    /// thread-safe and extraction must stay sequential; decoding a PNG from a byte array touches
    /// nothing shared and is where the time actually goes. Callers that read many images extract in
    /// order and then decode wide.
    /// </remarks>
    public static byte[] ReadImageBytes(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Archive is missing {name}.");
        using var s = entry.Open();
        using var ms = ArchiveInputBudget.Extract(s, entry.Length);
        return ms.ToArray();
    }

    /// <summary>Decodes PNG bytes. Pure, and safe to call from many threads at once.</summary>
    /// <param name="bytes">The encoded image.</param>
    /// <returns>The decoded image; the caller owns it.</returns>
    public static Image<Rgba32> DecodeImage(byte[] bytes) => ImageFormats.Load(bytes);

    /// <summary>Encodes an image as PNG exactly as <see cref="WriteImage"/> would store it. Pure, and
    /// safe to call from many threads at once on different images.</summary>
    /// <param name="img">The image; the caller keeps ownership.</param>
    /// <returns>The encoded bytes.</returns>
    public static byte[] EncodePng(Image<Rgba32> img)
    {
        using var ms = new MemoryStream();
        img.Save(ms, new PngEncoder());
        return ms.ToArray();
    }

    /// <summary>Writes one entry's raw bytes, unencoded.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="name">The entry to write.</param>
    /// <param name="bytes">The bytes to write verbatim.</param>
    public static void WriteBytes(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Reads one entry's raw bytes, unencoded, when the entry exists.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="name">The entry to read.</param>
    /// <param name="expectedLength">When given, the entry's stored length — the uncompressed size
    /// from the central directory, known before a single byte is read — is checked against it FIRST,
    /// so a malformed or hostile entry declaring gigabytes is refused before it is inflated. Omit to
    /// read unconditionally, as every caller but a fixed-size format (a depth map) does.</param>
    /// <param name="wrongLength">Builds the exception to throw when <paramref name="expectedLength"/>
    /// is given and disagrees, so the early refusal reports the exact same problem, in the exact same
    /// words, as a caller's own post-read length check. Falls back to a generic message when omitted.</param>
    /// <returns>The entry's bytes, or <c>null</c> when no such entry is in the archive.</returns>
    public static byte[]? TryReadBytes(ZipArchive zip, string name,
        long? expectedLength = null, Func<long, Exception>? wrongLength = null)
    {
        var entry = zip.GetEntry(name);
        if (entry is null) return null;
        if (expectedLength is { } expected && entry.Length != expected)
            throw wrongLength?.Invoke(entry.Length)
                ?? new InvalidDataException(
                    $"Entry '{name}' is {entry.Length} bytes; expected {expected}.");
        using var s = entry.Open();
        using var ms = ArchiveInputBudget.Extract(s, entry.Length);
        return ms.ToArray();
    }

    public static void WriteNested(ZipArchive zip, string entryName, Action<ZipArchive> build)
    {
        using var ms = new MemoryStream();
        using (var inner = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            build(inner);
        ms.Position = 0;
        var entry = zip.CreateEntry(entryName);
        using var s = entry.Open();
        ms.CopyTo(s);
    }

    public static T ReadNested<T>(ZipArchive zip, string entryName, ArchiveInputBudget child, Func<ZipArchive, ArchiveInputBudget, T> read, CancellationToken ct = default)
    {
        var entry = zip.GetEntry(entryName) ?? throw new InvalidDataException($"Archive is missing {entryName}.");
        using var s = entry.Open();
        using var ms = ArchiveInputBudget.Extract(s, entry.Length, ct);
        ms.Position = 0;
        using var inner = OpenInner(ms, entryName, child, ct);
        return read(inner, child);
    }

    // Name the nested entry when the framework cannot open it, rather than blaming the outer ZIP.
    private static ZipArchive OpenInner(MemoryStream bytes, string entryName, ArchiveInputBudget child, CancellationToken ct)
    {
        try { return child.Open(bytes, ct); }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(
                $"Entry '{entryName}' is not a readable nfty archive: {ex.Message} "
                + "(only nfty archives belong under this folder inside the file).", ex);
        }
    }

    internal static string HashSnapshot(Stream source)
    {
        source.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(source));
    }

    internal static async Task<string> HashSnapshotAsync(Stream source, CancellationToken ct)
    {
        source.Position = 0;
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(source, ct).ConfigureAwait(false));
    }

    /// <summary>SHA-256 of a file's bytes, lowercase hex. Streamed — archives can be large.</summary>
    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        var stream = File.OpenRead(path);
        await using var streamScope = stream.ConfigureAwait(false);
        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    // ---- async twins -------------------------------------------------------------------
    // ZipArchive's own directory parsing is synchronous with no async API; what genuinely
    // awaits here is the per-entry stream I/O, JSON, and PNG codec work.

    public static async Task WriteManifestAsync<T>(ZipArchive zip, T manifest, CancellationToken ct)
    {
        var entry = zip.CreateEntry("manifest.json");
        var s = entry.Open();
        await using var sScope = s.ConfigureAwait(false);
        await JsonSerializer.SerializeAsync(s, manifest, Json.Options, ct).ConfigureAwait(false);
    }

    public static Task<T> ReadManifestAsync<T>(ZipArchive zip, CancellationToken ct)
        where T : ISchemaVersioned => ReadManifestAsync<T>(zip, ct, new ArchiveInputBudget("archive"));

    internal static async Task<T> ReadManifestAsync<T>(ZipArchive zip, CancellationToken ct, ArchiveInputBudget scope,
        bool inspectRich = false) where T : ISchemaVersioned
    {
        scope.Inspect(zip, ct);
        var entry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException($"{scope.Source}: archive is missing manifest.json.");
        using var input = entry.Open();
        using var data = await ArchiveInputBudget.ExtractAsync(input, entry.Length, ct).ConfigureAwait(false);
        return Bind<T>(data, scope, scope.Source + "!manifest.json", inspectRich, ct);
    }

    public static async Task WriteImageAsync(ZipArchive zip, string name, Image<Rgba32> img, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name);
        var s = entry.Open();
        await using var sScope = s.ConfigureAwait(false);
        await img.SaveAsync(s, new PngEncoder(), ct).ConfigureAwait(false);
    }

    /// <summary>Extracts one entry's bytes without decoding them.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="name">The entry to read.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The entry's bytes.</returns>
    /// <inheritdoc cref="ReadImageBytes" path="/remarks"/>
    public static async Task<byte[]> ReadImageBytesAsync(ZipArchive zip, string name, CancellationToken ct)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Archive is missing {name}.");
        var s = entry.Open();
        await using var sScope = s.ConfigureAwait(false);
        using var ms = await ArchiveInputBudget.ExtractAsync(s, entry.Length, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>Writes one entry's raw bytes, unencoded.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="name">The entry to write.</param>
    /// <param name="bytes">The bytes to write verbatim.</param>
    /// <param name="ct">Cancels the write.</param>
    public static async Task WriteBytesAsync(ZipArchive zip, string name, byte[] bytes, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name);
        var s = entry.Open();
        await using var sScope = s.ConfigureAwait(false);
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    /// <summary>Reads one entry's raw bytes, unencoded, when the entry exists.</summary>
    /// <param name="zip">The open archive.</param>
    /// <param name="name">The entry to read.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <param name="expectedLength">See the sync overload: checked against the entry's stored length
    /// before anything is read.</param>
    /// <param name="wrongLength">See the sync overload: builds the exception for a mismatch, so the
    /// early refusal matches a caller's own post-read check word for word.</param>
    /// <returns>The entry's bytes, or <c>null</c> when no such entry is in the archive.</returns>
    public static async Task<byte[]?> TryReadBytesAsync(ZipArchive zip, string name, CancellationToken ct,
        long? expectedLength = null, Func<long, Exception>? wrongLength = null)
    {
        var entry = zip.GetEntry(name);
        if (entry is null) return null;
        if (expectedLength is { } expected && entry.Length != expected)
            throw wrongLength?.Invoke(entry.Length)
                ?? new InvalidDataException(
                    $"Entry '{name}' is {entry.Length} bytes; expected {expected}.");
        var s = entry.Open();
        await using var sScope = s.ConfigureAwait(false);
        using var ms = await ArchiveInputBudget.ExtractAsync(s, entry.Length, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public static async Task WriteNestedAsync(
        ZipArchive zip, string entryName, Func<ZipArchive, Task> build, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        using (var inner = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            await build(inner).ConfigureAwait(false);
        ms.Position = 0;
        var entry = zip.CreateEntry(entryName);
        var s = entry.Open();
        await using var sScope = s.ConfigureAwait(false);
        await ms.CopyToAsync(s, ct).ConfigureAwait(false);
    }

    public static Task<T> ReadNestedAsync<T>(ZipArchive zip, string entryName,
        Func<ZipArchive, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        var scope = new ArchiveInputBudget("archive");
        scope.Inspect(zip, ct);
        return ReadNestedAsync(zip, entryName, scope.Child(entryName), (inner, _, token) => read(inner, token), ct);
    }

    public static async Task<T> ReadNestedAsync<T>(
        ZipArchive zip, string entryName, ArchiveInputBudget child, Func<ZipArchive, ArchiveInputBudget, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        var entry = zip.GetEntry(entryName)
            ?? throw new InvalidDataException($"Archive is missing {entryName}.");
        var s = entry.Open();
        await using var sScope = s.ConfigureAwait(false);
        using var ms = await ArchiveInputBudget.ExtractAsync(s, entry.Length, ct).ConfigureAwait(false);
        ms.Position = 0;
        // Same reframing as the sync twin; see OpenInner for why "Central Directory corrupt" is the
        // wrong thing to tell someone who dropped a README into the archive.
        using var inner = OpenInner(ms, entryName, child, ct);
        return await read(inner, child, ct).ConfigureAwait(false);
    }

    public static IEnumerable<string> EntryNamesUnder(ZipArchive zip, string prefix) =>
        zip.Entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.Ordinal)
                            && e.FullName.Length > prefix.Length)
                   .Select(e => e.FullName);
}
