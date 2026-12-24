using System.IO.Compression;
using System.Text.Json;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Reflection;
using Nfty.Core.Formats;

namespace Nfty.Core.Output;

/// <summary>Validates the working Set envelope before inspecting item records or cached indexes.</summary>
public static partial class NativeSetContract
{
    /// <summary>The sole supported working Set format.</summary>
    public const int Format = 1;

    /// <summary>Native editable payload kind. A community or marketplace bundle is not a working Set.</summary>
    public const string Kind = "native";

    /// <summary>Maximum UTF-8 bytes for the Set's bookkeeping manifest, not its item records.</summary>
    public const int MaxManifestBytes = 64 * 1024 * 1024;

    // All folder, archive, viewer, extend and export gates use these same envelope rules.
    internal static SetManifest Read(string path, bool nativeItems = false)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxManifestBytes) throw TooLarge(path);
        return Read(stream, path, nativeItems);
    }

    internal static async Task<SetManifest> ReadAsync(string path, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxManifestBytes) throw TooLarge(path);
        try { return Require(await NativeItemCodec.ParseManifestAsync(stream,ct).ConfigureAwait(false), path); }
        catch (JsonException ex) { throw Unreadable(path, ex); }
    }

    internal static ZipArchive OpenArchive(string path)
    {
        ZipArchive zip;
        try { zip = ZipFile.OpenRead(path); }
        catch (InvalidDataException) { throw new CorruptSetException(path, $"'{Path.GetFileName(path)}' is not a cooked Set. Choose a .set file, or a Set folder's set.json."); }
        try { CheckArchive(zip, path); return zip; }
        catch { zip.Dispose(); throw; }
    }

    private static CorruptSetException TooLarge(string path) => new(path, $"Set manifest in '{path}' exceeds 64 MiB.");

    private static void CheckArchive(ZipArchive zip, string path)
    {
        var headers = zip.Entries.Where(e => e.FullName == SetLayout.ManifestFile).Take(2).ToArray();
        if (headers.Length != 1)
            throw new CorruptSetException(path, $"'{path}' requires exactly one root set.json to be a cooked Set.");
        if (headers[0].Length > MaxManifestBytes) throw TooLarge(path);
        using var stream = headers[0].Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        for (int n; (n = stream.Read(chunk,0,chunk.Length)) != 0;)
        {
            if (buffer.Length + n > MaxManifestBytes) throw TooLarge(path);
            buffer.Write(chunk,0,n);
        }
        buffer.Position = 0;
        _ = Read(buffer, path);
    }

    internal static SetManifest Read(Stream stream, string path, bool nativeItems = false)
    {
        try { return Require(NativeItemCodec.ParseManifest(stream), path, nativeItems); }
        catch (JsonException ex) { throw Unreadable(path, ex); }
    }

    /// <summary>Reads one native manifest, refusing absent, ambiguous and unsupported discriminators.</summary>
    /// <param name="json">Manifest JSON.</param>
    /// <param name="path">Source path used only for diagnostics.</param>
    /// <returns>The validated native manifest.</returns>
    public static SetManifest Parse(string json, string path)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxManifestBytes) throw TooLarge(path);
        try { return Require(NativeItemCodec.ParseManifest(json), path); }
        catch (JsonException ex) { throw Unreadable(path, ex); }
    }

    // Community accepts only the declared ordinary wire members (including the established
    // nested DTOs), not arbitrary input that happens to say kind=native. Private additions to
    // the same CLR type are never implicitly made part of the legacy disclosure contract.
    private static readonly JsonSerializerOptions CommunityWire = new(Json.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        TypeInfoResolver = Json.Options.TypeInfoResolver!.WithAddedModifier(info =>
        {
            if (info.Kind != JsonTypeInfoKind.Object) return;
            for (int i = info.Properties.Count - 1; i >= 0; i--)
                if (info.Properties[i].Set is null || info.Properties[i].AttributeProvider is PropertyInfo p && p.GetMethod?.IsPublic != true)
                    info.Properties.RemoveAt(i);
        }),
    };

    // The native-item lane implements this hook using its single opt-in validator. Before
    // the lanes are combined, unrecognized bytes still fail the closed ordinary wire check.
    static partial void ConfirmNativeItems(SetManifest manifest, string path, ref bool confirmed);
    static partial void ConfirmNativeItems(SetManifest manifest, string path, ref bool confirmed)
    {
        try { _ = Require(manifest, path, nativeItems: true); confirmed = true; }
        catch (CorruptSetException) { }
    }

    internal static bool VerifiedNativeItems(SetManifest manifest, string path)
    {
        bool confirmed = false;
        ConfirmNativeItems(manifest, path, ref confirmed);
        return confirmed;
    }

    internal static void RequirePresented(SetManifest manifest, string path)
    {
        if (VerifiedNativeItems(manifest, path)) throw new PrivateItemFormat(path);
        _ = RequireOrdinary(manifest, path);
    }

    private static SetManifest RequireOrdinary(SetManifest? candidate, string path)
    {
        var manifest = Require(candidate, path);
        if (!manifest.FileNaming.IsKnown)
            throw new CorruptSetException(path, "The Set uses an unsupported file naming scheme.");
        return manifest;
    }

    internal sealed class PrivateItemFormat(string path) : CorruptSetException(path, "Native item payload.");

    internal static SetManifest AdmitCommunitySource(string path, int maxEntries, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Directory.Exists(path))
        {
            string header = Path.Combine(path, SetLayout.ManifestFile);
            using var file = File.OpenRead(header);
            return AdmitCommunityHeader(file, file.Length, header, ct);
        }
        // Bound the physical directory before asking ZipArchive to materialize entry names.
        using var archive = File.OpenRead(path);
        return AdmitCommunityArchive(archive, path, maxEntries, ct);
    }

    internal static SetManifest AdmitCommunityArchive(Stream archive, string path, int maxEntries, CancellationToken ct)
    {
        var scope = new ArchiveInputBudget(path, new ArchiveReadLimits(Entries: maxEntries));
        using var zip = scope.Open(archive, ct, leaveOpen: true);
        return AdmitCommunityArchive(zip, path, ct);
    }

    internal static SetManifest AdmitCommunityArchive(ZipArchive zip, string path, CancellationToken ct)
    {
        var entries = zip.Entries.Where(e => string.Equals(e.FullName, SetLayout.ManifestFile, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (entries.Length != 1 || entries[0].FullName != SetLayout.ManifestFile)
            throw new CorruptSetException(path, "Expected exactly one canonical root set.json.");
        using var entry = entries[0].Open();
        return AdmitCommunityHeader(entry, entries[0].Length, path, ct);
    }

    private static SetManifest AdmitCommunityHeader(Stream stream, long length, string path, CancellationToken ct)
    {
        if (length > MaxManifestBytes) throw TooLarge(path);
        using var header = ArchiveInputBudget.Extract(stream, length, ct);
        try
        {
            return RequireOrdinary(JsonSerializer.Deserialize<SetManifest>(header, CommunityWire), path);
        }
        catch (JsonException)
        {
            // Try the native reader's recognition policy against precisely the same header.
            // A malformed/unknown marker is not evidence that this is a supported item Set.
            header.Position = 0;
            var manifest = NativeItemCodec.ParseManifest(header);
            if (manifest is not null && VerifiedNativeItems(manifest, path)) throw new PrivateItemFormat(path);
            throw;
        }
    }

    private static CorruptSetException Unreadable(string path, JsonException ex) =>
        new(path, $"'{path}' is not a readable native Set manifest (format {Format}): {ex.Message}");

    private static SetManifest Require(SetManifest? manifest, string path, bool nativeItems = false)
    {
        if (manifest is null || manifest.Format != Format || manifest.Kind != Kind)
            throw new CorruptSetException(path, $"'{path}' requires kind '{Kind}' and format {Format}; found "
                + $"kind '{manifest?.Kind ?? "(none)"}', format {manifest?.Format.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}.");
        if (manifest.Lineage is not null)
        {
            if (manifest.ItemFormat != 1 || !NativeItemCodec.ValidSetId(manifest.SetId)) throw new CorruptSetException(path,"Invalid native Set lineage.");
            try { NativeItemCodec.CheckLineage(manifest); }
            catch (InvalidDataException) { throw new CorruptSetException(path,"Invalid native Set lineage."); }
        }
        if (nativeItems ? manifest.ItemFormat != 1 || !NativeItemCodec.ValidSetId(manifest.SetId)
            : manifest.ItemFormat is not null || manifest.SetId is not null)
            throw new CorruptSetException(path, "This operation does not support the native item payload format.");
        return manifest;
    }
}
