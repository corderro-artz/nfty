using System.Security.Cryptography;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Items;

namespace Nfty.App.Services;

// A detached advanced editor at the landing screen. Never edits a live Explorer graph.
// Keep only the inverse declarations for undo. A stale dialog cannot overwrite a newer archive.
internal sealed class ItemMetadataService : IDisposable
{
    private readonly string _path;
    private IDisposable _archive;
    private string _digest;
    private ItemEditRequest? _inverse;
    internal ItemEditRequest Owners { get; private set; }
    internal LoadedCookBook? Book => _archive as LoadedCookBook;
    internal bool CanUndo => _inverse is not null;

    internal ItemMetadataService(string path)
    {
        _path = path;
        _digest = Digest(path);
        _archive = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cbk" => CookBookArchive.ReadForNativeItems(path),
            ".rcp" => RecipeArchive.ReadForNativeItems(path),
            ".igt" => IngredientArchive.ReadForNativeItems(path),
            _ => throw new InvalidDataException("Choose a CookBook, Recipe or Ingredient.")
        };
        try { CheckCurrent(); Owners = Inspect(_archive); }
        catch { Dispose(); throw; }
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private void CheckCurrent()
    {
        if (Digest(_path) != _digest)
            throw new IOException("This archive changed outside the editor. Reopen it before saving.");
    }

    private static ItemEditRequest Inspect(IDisposable archive) => archive switch
    {
        LoadedCookBook b => MetadataOwners.Inspect(b),
        LoadedRecipe r => MetadataOwners.Inspect(r),
        LoadedIngredient i => MetadataOwners.Inspect(i),
        _ => throw new InvalidOperationException()
    };

    internal void Apply(ItemEditRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // The replacement borrows all the original images. Dispose only the final graph.
        IDisposable candidate = _archive switch
        {
            LoadedCookBook b => MetadataEdits.Apply(b, request),
            LoadedRecipe r => MetadataEdits.Apply(r, request),
            LoadedIngredient i => MetadataEdits.Apply(i, request),
            _ => throw new InvalidOperationException()
        };
        var next = Inspect(candidate);
        var changed = request.Edits.Select(e => e.Owner).ToHashSet(StringComparer.Ordinal);
        var undo = new ItemEditRequest(ItemOperations.Format, Owners.Edits.Where(e => changed.Contains(e.Owner)).ToArray());
        string hash = "";
        LoadedCookBook? reopened = null;
        try
        {
            AtomicFile.Replace(_path, tmp =>
            {
                switch (candidate)
                {
                    case LoadedCookBook b:
                        CookBookArchive.WriteForNativeItems(tmp, b);
                        // Only the reader can supply a source-bound graph. Validate the exact
                        // replacement before committing, including after an undo.
                        reopened = CookBookArchive.ReadForNativeItems(tmp);
                        break;
                    case LoadedRecipe r: RecipeArchive.WriteForNativeItems(tmp, r); break;
                    case LoadedIngredient i: IngredientArchive.WriteForNativeItems(tmp, i); break;
                }
                hash = reopened?.SourceSha256 ?? Digest(tmp);
                CheckCurrent();
                ct.ThrowIfCancellationRequested();
            });
        }
        catch { reopened?.Dispose(); throw; }
        if (reopened is not null) _archive.Dispose();
        _archive = reopened ?? candidate;
        _digest = hash;
        Owners = next;
        _inverse = undo;
    }

    internal void Undo(CancellationToken ct)
    {
        Apply(_inverse ?? throw new InvalidOperationException("There is no edit to undo."), ct);
        _inverse = null;
    }

    internal void Extract(string recipeId, string? ingredientId, string destination, CancellationToken ct = default)
    {
        var book = Book ?? throw new InvalidOperationException("Open a CookBook to extract its parts.");
        if (ingredientId is null)
        {
            using var recipe = PortableAssetEdits.ExtractRecipe(book, recipeId);
            CreateNew(destination, tmp => RecipeArchive.WriteForNativeItems(tmp, recipe), ct);
        }
        else
        {
            using var ingredient = PortableAssetEdits.ExtractIngredient(book, recipeId, ingredientId);
            CreateNew(destination, tmp => IngredientArchive.WriteForNativeItems(tmp, ingredient), ct);
        }
    }

    internal static IReadOnlyList<string> Missing(LoadedCookBook book, IDisposable part) => part switch
    {
        LoadedRecipe r => PortableAssetEdits.MissingSchemas(book, r),
        LoadedIngredient i => PortableAssetEdits.MissingSchemas(book, i),
        _ => throw new InvalidDataException("Choose an Ingredient or Recipe.")
    };

    // Imports always create a new archive. The old book and the borrowed part stay independent.
    internal void Import(string recipeId, IDisposable part, IReadOnlyList<string> approved, string destination, CancellationToken ct = default)
    {
        var book = Book ?? throw new InvalidOperationException("Open a CookBook before importing.");
        var result = part switch
        {
            LoadedRecipe r => PortableAssetEdits.ImportRecipe(book, r, 1, approved),
            LoadedIngredient i => PortableAssetEdits.ImportIngredient(book, recipeId, i, approved),
            _ => throw new InvalidDataException("Choose an Ingredient or Recipe.")
        };
        CreateNew(destination, tmp => CookBookArchive.WriteForNativeItems(tmp, result), ct);
    }

    // A portable copy must never replace the source or another existing archive.
    private static void CreateNew(string destination, Action<string> write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string tmp = AtomicFile.TempBeside(destination);
        try
        {
            write(tmp);
            ct.ThrowIfCancellationRequested();
            File.Move(tmp, destination);
        }
        finally { File.Delete(tmp); }
    }

    public void Dispose() => _archive.Dispose();
}
