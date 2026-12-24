using System.Security.Cryptography;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using Nfty.Core.Output;

namespace Nfty.Core.Editing;

/// <summary>Validated, owned snapshots for a portable import into a NEW archive. A preview is not consent.</summary>
internal sealed class PortableImportReview : IDisposable
{
    private readonly LoadedCookBook book;
    private readonly IDisposable part;
    private readonly LoadedCookBook candidate; // borrows images from the owners above
    private readonly string bookPath, partPath, destination, partDigest;
    private bool disposed;

    internal IReadOnlyList<string> MissingSchemas { get; }
    internal IReadOnlyDictionary<string,ComponentSchema> Declarations { get; }
    internal string ApprovalDigest { get; }
    internal string SourceBookDigest => book.SourceSha256!;

    private PortableImportReview(LoadedCookBook book, IDisposable part, string bookPath, string partPath,
        string destination, string partDigest, string? recipeId, double weight, CancellationToken ct)
    {
        this.book = book; this.part = part; this.bookPath = bookPath; this.partPath = partPath;
        this.destination = destination; this.partDigest = partDigest;
        var (missing, registry) = part switch
        {
            LoadedRecipe r when recipeId is null => (PortableAssetEdits.MissingSchemas(book, r), r.Manifest.ItemMetadata?.Schemas),
            LoadedIngredient i when recipeId is not null => (PortableAssetEdits.MissingSchemas(book, i), i.Manifest.ItemMetadata?.Schemas),
            _ => throw new ArgumentException("Choose a recipe, or an ingredient and its target recipe.")
        };
        MissingSchemas = Array.AsReadOnly(missing.ToArray());
        Declarations = missing.ToDictionary(id => id, id => registry![id], StringComparer.Ordinal).AsReadOnly();
        candidate = part is LoadedRecipe recipe ? PortableAssetEdits.ImportRecipe(book, recipe, weight, missing)
            : PortableAssetEdits.ImportIngredient(book, recipeId!, (LoadedIngredient)part, missing);
        AuthoringContract.PrepareNative(candidate, ct);
        var input = JsonSerializer.SerializeToElement(new { format = 1, operation = "portableImport", bookPath, partPath,
            destination, digest = book.SourceSha256, partDigest, recipeId, weight = part is LoadedRecipe ? (double?)weight : null,
            declarations = Declarations }, Json.Options);
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) Canonical(writer, input);
        ApprovalDigest = Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }

    // Object key order is immaterial; array order and scalar types are not.
    private static void Canonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            { writer.WritePropertyName(p.Name); Canonical(writer, p.Value); }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray(); foreach (var child in value.EnumerateArray()) Canonical(writer, child); writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }

    internal static PortableImportReview Open(string bookPath, string partPath, string destination,
        string? recipeId = null, double weight = 1, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bookPath = Path.GetFullPath(bookPath); partPath = Path.GetFullPath(partPath); destination = Path.GetFullPath(destination);
        if (Archives.KindOf(bookPath) != ArchiveKind.CookBook || Archives.KindOf(destination) != ArchiveKind.CookBook ||
            Archives.KindOf(partPath) != (recipeId is null ? ArchiveKind.Recipe : ArchiveKind.Ingredient))
            throw new ArgumentException("Portable import requires the matching archive and a new .cbk destination.");
        SetLayout.NoLinks(bookPath); SetLayout.NoLinks(partPath); SetLayout.NoLinks(Path.GetDirectoryName(destination)!);
        if (Path.Exists(destination)) throw new IOException("Choose a new destination. The original archive is never replaced.");
        var book = CookBookArchive.ReadForNativeItemsAsync(bookPath, ct).GetAwaiter().GetResult();
        IDisposable? part = null;
        try
        {
            var budget = new ArchiveInputBudget(partPath);
            using var stream = budget.OpenBookSource(false, ct).GetAwaiter().GetResult();
            string digest = ArchiveIo.HashSnapshot(stream); stream.Position = 0;
            using var zip = budget.Open(stream, ct, leaveOpen:true);
            if (recipeId is null)
            {
                ArchivePeek.BindNativeAsync<RecipeManifest>(zip, budget, ct).GetAwaiter().GetResult();
                part = RecipeArchive.ReadAsync(zip, ct, null, new ArchiveInputBudget(partPath), nativeItems:true).GetAwaiter().GetResult();
            }
            else
            {
                ArchivePeek.BindNativeAsync<IngredientManifest>(zip, budget, ct).GetAwaiter().GetResult();
                part = IngredientArchive.ReadAsync(zip, ct, null, new ArchiveInputBudget(partPath), nativeItems:true).GetAwaiter().GetResult();
            }
            return new(book, part, bookPath, partPath, destination, digest, recipeId, weight, ct);
        }
        catch { part?.Dispose(); book.Dispose(); throw; }
    }

    internal void Write(IReadOnlyCollection<string> approvedMissing, string? reviewedDigest, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();
        if (approvedMissing.Count != MissingSchemas.Count || !MissingSchemas.ToHashSet(StringComparer.Ordinal).SetEquals(approvedMissing))
            throw new InvalidDataException("Approve exactly the missing schema IDs reported by the dry run.");
        if ((MissingSchemas.Count != 0 || reviewedDigest is not null) && reviewedDigest != ApprovalDigest)
            throw new InvalidDataException("Review and approve this exact import. Its source, target, destination or declarations have changed.");
        void Unchanged(string path, string digest)
        {
            SetLayout.NoLinks(path);
            using var stream = new ArchiveInputBudget(path).OpenBookSource(false, ct).GetAwaiter().GetResult();
            if (ArchiveIo.HashSnapshot(stream) != digest) throw new IOException("An input changed. Review the import again.");
        }
        string stage = AtomicFile.TempBeside(destination);
        try
        {
            CookBookArchive.WriteForNativeItemsAsync(stage, candidate, ct).GetAwaiter().GetResult();
            Unchanged(bookPath, book.SourceSha256!); Unchanged(partPath, partDigest);
            ct.ThrowIfCancellationRequested();
            File.Move(stage, destination); // never replaces an existing file, even if it appeared during review
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    public void Dispose()
    {
        if (!disposed) { disposed = true; part.Dispose(); book.Dispose(); }
    }
}
