using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;

namespace Nfty.Core.Editing;

/// <summary>Atomic whole-block replacement by stable owner path. Results borrow pixels and immutable depth maps;
/// the original resource owner remains responsible for them. No source archive is written.</summary>
public static class MetadataEdits
{
    /// <summary>Apply a complete batch, throwing a redacted error without changing the source on failure.</summary>
    /// <param name="book">Original graph.</param>
    /// <param name="request">Versioned edits, using / for the root and escaped ordinal IDs for descendants.</param>
    /// <returns>A new unsaved graph with the original archive digest as provenance only.</returns>
    public static LoadedCookBook Apply(LoadedCookBook book, ItemEditRequest request)
    {
        var outcome = TryApply(book, request);
        Check(outcome.Diagnostics);
        return outcome.Result!;
    }

    /// <summary>Prepare edits without writing; includes shared semantic errors and coverage warnings.</summary>
    /// <param name="book">Original graph.</param>
    /// <param name="request">Set or clear entire blocks; order is immaterial.</param>
    /// <returns>A validated candidate, or diagnostics and no result.</returns>
    public static ItemOperationResponse<LoadedCookBook> TryApply(LoadedCookBook book, ItemEditRequest request)
    {
        ArgumentNullException.ThrowIfNull(book);
        try
        {
            EnsureVersion(book.Manifest, "/");
            var edit = new Batch(request);
            var manifest = book.Manifest with { ItemMetadata = edit.At("/", book.Manifest.ItemMetadata) };
            var recipes = book.Recipes.Select(r => ChangeRecipe(r, ItemSchemaValidator.RecipeOwner(r.Manifest.Id), edit)).ToArray();
            edit.Finish();
            var result = Book(book, manifest, recipes);
            var diagnostics = ItemSchemaValidator.ValidateBook(PeekedCookBook.Of(result));
            if (!diagnostics.Any(Error))
                ProtectSchemas(book.Manifest.ItemMetadata, manifest.ItemMetadata);
            return new(ItemOperations.Format, diagnostics.Any(Error) ? null : result, diagnostics);
        }
        catch (ItemFault fault) { return new(ItemOperations.Format, null, [fault.Diagnostic]); }
    }

    /// <summary>Edit a portable recipe root or its ingredient/variant descendants.</summary>
    /// <param name="recipe">Original standalone recipe with portable declarations.</param>
    /// <param name="request">Owner paths relative to this archive, starting at /.</param>
    /// <returns>A validated recipe sharing artwork with its source.</returns>
    public static LoadedRecipe Apply(LoadedRecipe recipe, ItemEditRequest request)
    {
        try
        {
            var edit = new Batch(request);
            var result = ChangeRecipe(recipe, "/", edit);
            edit.Finish();
            Check(ItemSchemaValidator.ValidateStandalone(PeekedRecipe.Of(result)));
            ProtectSchemas(recipe.Manifest.ItemMetadata, result.Manifest.ItemMetadata);
            return result;
        }
        catch (ItemFault f) { throw Invalid(f.Diagnostic); }
    }

    /// <summary>Edit a portable ingredient root and/or its variant blocks.</summary>
    /// <param name="ingredient">Original standalone ingredient with portable declarations.</param>
    /// <param name="request">Whole blocks addressed by / or /variants/ID.</param>
    /// <returns>A validated ingredient borrowing its original pixels and depths.</returns>
    public static LoadedIngredient Apply(LoadedIngredient ingredient, ItemEditRequest request)
    {
        try
        {
            var edit = new Batch(request);
            var result = ChangeIngredient(ingredient, "/", edit);
            edit.Finish();
            Check(ItemSchemaValidator.ValidateStandalone(result.Manifest));
            ProtectSchemas(ingredient.Manifest.ItemMetadata, result.Manifest.ItemMetadata);
            return result;
        }
        catch (ItemFault f) { throw Invalid(f.Diagnostic); }
    }

    private sealed class Batch
    {
        private readonly Dictionary<string, ItemMetadataBlock?> _edits = new(StringComparer.Ordinal);
        private readonly HashSet<string> _matched = new(StringComparer.Ordinal);
        internal Batch(ItemEditRequest request)
        {
            if (request is null || request.Format != ItemOperations.Format)
                throw new ItemFault("request.format", "/", "", "Unsupported metadata edit request.");
            if (request.Edits.Count is 0 or > 1024)
                throw new ItemFault("edit.count", "/", "", "Supply between one and 1024 whole-block edits.");
            foreach (var e in request.Edits)
                if (e is null || string.IsNullOrEmpty(e.Owner) || !_edits.TryAdd(e.Owner, e.Block))
                    throw new ItemFault("edit.owner", "/", "", "Missing or repeated owner path.");
        }
        internal ItemMetadataBlock? At(string owner, ItemMetadataBlock? before)
        {
            if (before?.Format is not (null or 1))
                throw new ItemFault("block.format", owner, "/format", "Cannot modify an unsupported metadata grammar.");
            if (!_edits.TryGetValue(owner, out var after)) return before;
            if (!_matched.Add(owner)) throw new ItemFault("edit.ambiguous", owner, "", "Owner ID is ambiguous.");
            return after;
        }
        internal void Finish()
        {
            foreach (var key in _edits.Keys)
                if (!_matched.Contains(key)) throw new ItemFault("edit.unknown", key, "", "No such owner in this archive.");
        }
    }

    private static void EnsureVersion(ISchemaVersioned manifest, string owner)
    {
        if (!Schema.IsSupported(manifest.SchemaVersion, Schema.Current))
            throw new ItemFault("archive.version", owner, "", "Cannot edit an unsupported authoring archive version.");
    }

    private static LoadedRecipe ChangeRecipe(LoadedRecipe r, string at, Batch batch)
    {
        EnsureVersion(r.Manifest, at);
        var block = batch.At(at, r.Manifest.ItemMetadata);
        var layers = r.Ingredients.Select(i => ChangeIngredient(i,
            ItemSchemaValidator.LayerOwner(at == "/" ? "" : at, i.Manifest.Id), batch)).ToArray();
        return ReferenceEquals(block, r.Manifest.ItemMetadata) && layers.SequenceEqual(r.Ingredients) ? r :
            new LoadedRecipe { Manifest = r.Manifest with { ItemMetadata = block }, Ingredients = layers };
    }

    private static LoadedIngredient ChangeIngredient(LoadedIngredient i, string at, Batch batch)
    {
        EnsureVersion(i.Manifest, at);
        var metadata = batch.At(at, i.Manifest.ItemMetadata);
        bool changed = !ReferenceEquals(metadata, i.Manifest.ItemMetadata);
        var variants = i.Manifest.Variants.Select(v =>
        {
            var block = batch.At(MetadataOwners.VariantOwner(at, v.Id), v.ItemMetadata);
            if (ReferenceEquals(block, v.ItemMetadata)) return v;
            changed = true;
            return v with { ItemMetadata = block };
        }).ToArray();
        return changed ? Layer(i, i.Manifest with { ItemMetadata = metadata, Variants = variants }) : i;
    }

    // A changed schema version is a deliberate owner edit. Redefining the SAME pin is never one.
    private static void ProtectSchemas(ItemMetadataBlock? before, ItemMetadataBlock? after)
    {
        if (before?.Schemas is not { } old || after?.Schemas is not { } next) return;
        var pinned = old.Where(p => next.TryGetValue(p.Key, out var schema) && schema.Version == p.Value.Version)
            .ToDictionary(StringComparer.Ordinal);
        var error = ItemSchemaValidator.ValidateImport(pinned, next, "/").FirstOrDefault(Error);
        if (error is not null) throw new ItemFault(error.Code, error.Owner, error.Path, error.Message);
    }

    internal static LoadedIngredient Layer(LoadedIngredient source, IngredientManifest manifest) =>
        new() { Manifest = manifest, VariantImages = source.VariantImages, Depths = source.Depths };
    internal static LoadedCookBook Book(LoadedCookBook source, CookBookManifest manifest, IReadOnlyList<LoadedRecipe> recipes) =>
        new() { Manifest = manifest, Recipes = recipes, SourceSha256 = source.SourceSha256 };
    internal static bool Error(ItemDiagnostic d) => !d.Code.StartsWith("warning.", StringComparison.Ordinal);
    internal static void Check(IEnumerable<ItemDiagnostic> diagnostics)
    {
        if (diagnostics.FirstOrDefault(Error) is { } error) throw Invalid(error);
    }
    private static InvalidDataException Invalid(ItemDiagnostic e) => new($"{e.Code} at {e.Owner} {e.Path}: {e.Message}");
    internal static LoadedCookBook Validated(LoadedCookBook candidate)
    {
        Check(ItemSchemaValidator.ValidateBook(PeekedCookBook.Of(candidate)));
        return candidate;
    }
}

/// <summary>Local metadata-only undo/redo. Graphs borrow the original artwork; retain that owner for
/// the life of the history. A failed edit never changes either stack.</summary>
public sealed class MetadataEditHistory
{
    private readonly Stack<LoadedCookBook> _undo = new(), _redo = new();

    /// <summary>Start an edit session with a caller-owned book.</summary>
    /// <param name="book">Initial graph and artwork owner.</param>
    public MetadataEditHistory(LoadedCookBook book) => Current = book ?? throw new ArgumentNullException(nameof(book));

    /// <summary>Current graph; each effective change yields a new graph.</summary>
    public LoadedCookBook Current { get; private set; }

    /// <summary>Validate a batch and add exactly one undo step.</summary>
    /// <param name="request">Versioned owner edits.</param>
    public void Apply(ItemEditRequest request)
    {
        var next = MetadataEdits.Apply(Current, request);
        _undo.Push(Current);
        _redo.Clear();
        Current = next;
    }

    /// <summary>Restore the previous graph, including all typed blocks.</summary>
    /// <returns>False at the start.</returns>
    public bool Undo() => Move(_undo, _redo);

    /// <summary>Restore the next graph; any successful intervening edit starts another history branch.</summary>
    /// <returns>False if no undone change remains.</returns>
    public bool Redo() => Move(_redo, _undo);

    private bool Move(Stack<LoadedCookBook> from, Stack<LoadedCookBook> to)
    {
        if (!from.TryPop(out var next)) return false;
        to.Push(Current);
        Current = next;
        return true;
    }
}
