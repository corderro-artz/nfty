using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using Nfty.Ticket;
using static Nfty.Core.Items.ItemSchemaValidator;
using Map = System.Collections.Generic.Dictionary<string, Nfty.Core.Model.MetadataValue>;

namespace Nfty.Core.Items;

/// <summary>Resolves accepted selections without using RNG, decoding media, consulting public JSON, or changing the book.</summary>
public static class ItemResolver
{
    /// <summary>Pin a preview to the opened source, validate legality, and return facts and a redacted trace. This is not a generated drop.</summary>
    /// <param name="book">The loaded source, including its archive digest.</param>
    /// <param name="request">Versioned pinned source and complete list of selections.</param>
    /// <param name="requireExactColors">Require exact appearance for media reproduction; false permits metadata-only previews.</param>
    /// <param name="localInspection">Opt into private old/new values in the returned local trace.</param>
    /// <param name="cancellation">Cooperative cancellation for validation and composition.</param>
    /// <param name="forcedRecipe">True only when previewing an explicitly forced recipe, including a shelved one.</param>
    /// <returns>Resolved data and trace, or blocking diagnostics.</returns>
    public static ItemOperationResponse<ItemResolution> Preview(LoadedCookBook book, ItemSelectionRequest request,
        bool requireExactColors = true, bool localInspection = false, CancellationToken cancellation = default, bool forcedRecipe = false)
    {
        try
        {
            Require(request.Format == ItemOperations.Format, "request.format", "/", "", "Unsupported selection request format.");
            SelectionValidator.Pin(book, request.BookDigest);
            var prepared = Prepare(PeekedCookBook.Of(book), cancellation);
            if (prepared.Result is null) return new(1, null, prepared.Diagnostics);
            var result = prepared.Result.Resolve(request.RecipeId, request.Layers, forcedRecipe, requireExactColors: requireExactColors,
                localInspection: localInspection, cancellation: cancellation);
            return new(1, result.Result, [.. prepared.Diagnostics, .. result.Diagnostics]);
        }
        catch (ItemFault problem) { return new(1, null, [problem.Diagnostic]); }
    }

    /// <summary>Resolve a genuine source-bound ticket via the same ID/merge path as an explicit selection.</summary>
    /// <param name="book">The loaded book and its source identity.</param>
    /// <param name="verifiedBookDigest">The independent book binding supplied with the accepted ticket.</param>
    /// <param name="ticket">Accepted roll; its contents alone do not prove issuance or ownership.</param>
    /// <param name="forcedRecipe">True when the cook explicitly forced this recipe.</param>
    /// <param name="localInspection">Opt into actual values in this local trace only.</param>
    /// <param name="cancellation">Cooperative cancellation token.</param>
    /// <returns>The same resolved record shape used by preview and generation.</returns>
    public static ItemOperationResponse<ItemResolution> ResolveTicket(LoadedCookBook book, string verifiedBookDigest,
        AssetTicket ticket, bool forcedRecipe = false, bool localInspection = false, CancellationToken cancellation = default)
    {
        var verified = SelectionValidator.FromTicket(book, verifiedBookDigest, ticket, forcedRecipe);
        if (verified.Result is null) return new(1, null, verified.Diagnostics);
        var prepared = Prepare(PeekedCookBook.Of(book), cancellation);
        if (prepared.Result is null) return new(1, null, prepared.Diagnostics);
        var resolved = prepared.Result.Resolve(ticket.RecipeId, verified.Result, forcedRecipe, true, localInspection, cancellation);
        return new(1, resolved.Result, [.. prepared.Diagnostics, .. resolved.Diagnostics]);
    }

    /// <summary>Freeze the manifest-only roll graph and validate global declarations once per book; an error returns no usable plan.</summary>
    /// <param name="source">Authoring manifests; no artwork is needed.</param>
    /// <param name="cancellation">Cancels bounded graph validation.</param>
    /// <returns>A prepared read-only plan plus any coverage warnings, or errors without a plan.</returns>
    public static ItemOperationResponse<PreparedItemResolver> Prepare(PeekedCookBook source, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var book = Snapshot(source);
        var diagnostics = ValidateBook(book, cancellation);
        if (diagnostics.Any(d => !d.Code.StartsWith("warning.", StringComparison.Ordinal))) return new(1, null, diagnostics);
        return new(1, new PreparedItemResolver(book), diagnostics);
    }

    // Snapshot every mutable collection, not just those currently read by a particular resolver.
    internal static PeekedCookBook Snapshot(PeekedCookBook source)
    {
        var recipes = source.Recipes.Select(r => new PeekedRecipe(r.Manifest with
        {
            LayerOrder = Array.AsReadOnly(r.Manifest.LayerOrder.ToArray()),
            Rules = Array.AsReadOnly(r.Manifest.Rules.Select(rule => rule with { Targets = Array.AsReadOnly(rule.Targets.ToArray()) }).ToArray()),
            AbsentPercent = r.Manifest.AbsentPercent?.ToDictionary(StringComparer.Ordinal).AsReadOnly()
        }, Array.AsReadOnly(r.Ingredients.Select(i => i with
        {
            Variants = Array.AsReadOnly(i.Variants.ToArray()),
            Colorization = i.Colorization is { } c ? c with { Entries = Array.AsReadOnly(c.Entries.ToArray()) } : null
        }).ToArray()))).ToArray();
        return new(source.Manifest with
        {
            RecipeWeights = source.Manifest.RecipeWeights.ToDictionary(StringComparer.Ordinal).AsReadOnly(),
            RecipeOrder = source.Manifest.RecipeOrder is { } order ? Array.AsReadOnly(order.ToArray()) : null,
            Palette = source.Manifest.Palette is { } palette ? Array.AsReadOnly(palette.ToArray()) : null
        }, Array.AsReadOnly(recipes));
    }

    internal static MetadataValue? At(IReadOnlyDictionary<string, MetadataValue>? map, string path)
    {
        if (map is null) return null;
        MetadataValue? v = null;
        foreach (var key in path.Split('/').Skip(1))
        {
            if (map is null || !map.TryGetValue(key, out v)) return null;
            map = (v as MetadataValue.Object)?.Fields;
        }
        return v;
    }

    private static IEnumerable<string> Leaves(IReadOnlyDictionary<string, MetadataValue>? fields, string prefix = "")
    {
        if (fields is null) yield break;
        foreach (var (key, value) in fields)
        {
            string path = prefix + "/" + key;
            if (value is MetadataValue.Object o)
            {
                foreach (var nested in Leaves(o.Fields, path)) yield return nested;
            }
            else yield return path; // lists are atomic, including empty lists
        }
    }

    private static void Merge(Map to, IReadOnlyDictionary<string, MetadataValue>? from, string owner, string prefix,
        string reason, List<ItemValueTrace>? traces = null, bool local = false)
    {
        if (from is null) return;
        foreach (var (key, v) in from.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            string p = prefix + "/" + key;
            to.TryGetValue(key, out var old);
            if (v is MetadataValue.Object obj)
            {
                Map nested = old is MetadataValue.Object previous ? new(previous.Fields, StringComparer.Ordinal) : new(StringComparer.Ordinal);
                Merge(nested, obj.Fields, owner, p, reason, traces, local);
                to[key] = new MetadataValue.Object(nested);
            }
            else
            {
                to[key] = v;
                traces?.Add(new(owner, p, reason, local ? old : null, local ? v : null));
            }
        }
    }

    private static void CheckPermissions(ItemMetadataBlock? block, Map inherited, string owner, bool unknownBook, IReadOnlyList<string>? layerPermissions = null)
    {
        if (block is null) return;
        foreach (var p in block.Overrides ?? [])
            Require(unknownBook || At(inherited, p) is not null, "override.unused", owner, p, "Override does not correspond to an inherited book/recipe leaf.");
        foreach (var p in Leaves(block.Values))
            Require(At(inherited, p) is null || (block.Overrides?.Contains(p, StringComparer.Ordinal) ?? false)
                || (layerPermissions?.Contains(p, StringComparer.Ordinal) ?? false), "override.missing", owner, p,
                "A contributing layer needs explicit permission to replace this inherited leaf.");
    }

    internal static void ValidateRecipe(ItemMetadataBlock? book, PeekedRecipe recipe, List<ItemDiagnostic> warnings, ref int remainingVisits, CancellationToken cancellation)
    {
        string owner = RecipeOwner(recipe.Manifest.Id);
        var layerMap = SelectionValidator.LayerMap(recipe);
        var inherited = new Map(StringComparer.Ordinal);
        Merge(inherited, book?.Values, "/", "", "book");
        Merge(inherited, recipe.Manifest.ItemMetadata?.Values, owner, "", "recipe");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Type" };
        foreach (var i in recipe.Ingredients)
        {
            string at = LayerOwner(owner, i.Id);
            Require(names.Add(TraitName(i.Name, at)), "trait.collision", at, "", "Visual trait name conflicts with another published trait.");
            if (i.Kind is LayerKind.Static or LayerKind.Dynamic)
                Require(names.Add(TraitName(i.Name + ColorName.Suffix, at)), "trait.collision", at, "", "Visual color trait name conflicts with another published trait.");
        }
        foreach (var binding in Traits(book, recipe.Manifest.ItemMetadata))
            Require(names.Add(TraitName(binding.Name, owner)), "trait.collision", owner, binding.Path, "Public binding conflicts with a visual or previously declared trait name.");

        var guaranteed = new Dictionary<string, string>(StringComparer.Ordinal);
        var choices = new List<string?[]>();
        long combinations = 1;
        const int max = 128;
        foreach (var id in recipe.Manifest.LayerOrder)
        {
            cancellation.ThrowIfCancellationRequested();
            var i = layerMap[id]; var at = LayerOwner(owner, id);
            CheckPermissions(i.ItemMetadata, inherited, at, book is null);
            var options = new List<string?>();
            var absent = recipe.Manifest.AbsentPercentOf(id);
            if (absent > 0) options.Add(null);
            HashSet<string>? common = null;
            foreach (var v in i.Variants)
            {
                CheckPermissions(v.ItemMetadata, inherited, at + "/variants/" + Segment(v.Id), book is null, i.ItemMetadata?.Overrides);
                if (!(v.Weight > 0) || absent >= 100) continue;
                options.Add(v.Id);
                if (absent > 0) continue;
                var leaves = Leaves(i.ItemMetadata?.Values).Concat(Leaves(v.ItemMetadata?.Values)).ToHashSet(StringComparer.Ordinal);
                if (common is null) common = leaves;
                else common.IntersectWith(leaves);
            }
            if (common is not null)
                foreach (var p in common)
                    if (!guaranteed.TryAdd(p, at)) throw new ItemFault("value.collision", at, p,
                        $"This and mandatory owner '{guaranteed[p]}' always assign the same leaf.");
            combinations = Math.Min(max + 1L, combinations * options.Count);
            choices.Add(options.ToArray());
        }
        long cost = combinations * Math.Max(1, choices.Count);
        if (combinations > max || cost > Math.Min(8192, remainingVisits))
        {
            warnings.Add(new("warning.selectionCoverage", owner, "",
                $"Checked all declared writes and mandatory leaf collisions. Exhaustive selection analysis exceeds the {max}-combination/8192-layer-visit budget; each accepted selection remains checked."));
            return;
        }
        remainingVisits -= (int)cost;
        var indices = new int[choices.Count];
        for (long n = 0; n < combinations; n++)
        {
            cancellation.ThrowIfCancellationRequested();
            var rows = choices.Select((c, j) => new ExactLayerSelection(recipe.Manifest.LayerOrder[j], c[indices[j]])).ToArray();
            if (RulesEngine.IsLegal(rows.Where(s => s.VariantId is not null).ToDictionary(s => s.IngredientId, s => s.VariantId!, StringComparer.Ordinal), recipe.Manifest.Rules))
            {
                // On a portable recipe, only check what its own grammar can prove. A future book
                // can supply required values/override targets but cannot cure two present writers.
                if (book is null)
                    foreach (var _ in SelectedOwners(layerMap, rows, owner, null, cancellation)) { }
                else Compose(book, recipe, layerMap, rows, false, false, cancellation);
            }
            for (int j = indices.Length - 1; j >= 0; j--)
            {
                if (++indices[j] < choices[j].Length) break;
                indices[j] = 0;
            }
        }
    }

    private static IEnumerable<TraitBinding> Traits(ItemMetadataBlock? book, ItemMetadataBlock? recipe) =>
        (book?.Traits ?? []).Concat(recipe?.Traits ?? []);

    private static IEnumerable<(IngredientManifest Layer, Variant Choice, string Owner)> SelectedOwners(
        Dictionary<string, IngredientManifest> layers, IReadOnlyList<ExactLayerSelection> selection, string owner,
        List<ItemValueTrace>? traces, CancellationToken cancellation)
    {
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in selection)
        {
            cancellation.ThrowIfCancellationRequested();
            var layer = layers[row.IngredientId];
            string at = LayerOwner(owner, layer.Id);
            if (row.VariantId is null) { traces?.Add(new(at, "", "omitted", null, null)); continue; }
            var choice = layer.Variants.First(v => v.Id == row.VariantId);
            foreach (var path in Leaves(layer.ItemMetadata?.Values).Concat(Leaves(choice.ItemMetadata?.Values)).Distinct(StringComparer.Ordinal))
                if (!written.TryAdd(path, at)) throw new ItemFault("value.collision", at, path,
                    $"This and present owner '{written[path]}' write the same leaf. Equal values do not resolve the conflict.");
            yield return (layer, choice, at);
        }
    }

    internal static ItemResolution Compose(ItemMetadataBlock? book, PeekedRecipe recipe,
        Dictionary<string, IngredientManifest> layers, IReadOnlyList<ExactLayerSelection> selection,
        bool trace, bool local, CancellationToken cancellation)
    {
        var schema = book?.Schemas ?? EmptySchemas;
        string owner = RecipeOwner(recipe.Manifest.Id);
        var values = new Map(StringComparer.Ordinal);
        var rb = recipe.Manifest.ItemMetadata;
        List<ItemValueTrace>? traces = trace ? [] : null;
        Merge(values, book?.Values, "/", "", "book", traces, local);
        Merge(values, rb?.Values, owner, "", "recipe", traces, local);
        foreach (var (i, v, at) in SelectedOwners(layers, selection, owner, traces, cancellation))
        {
            Merge(values, i.ItemMetadata?.Values, at, "", "ingredient", traces, local);
            Merge(values, v.ItemMetadata?.Values, at + "/variants/" + Segment(v.Id), "", "variant", traces, local);
        }
        foreach (var id in rb?.Requires ?? []) Require(values.ContainsKey(id), "component.required", owner, "/" + id, "Required component is absent.");
        var components = new Dictionary<string, ResolvedComponent>(StringComparer.Ordinal);
        var slice = new Dictionary<string, ComponentSchema>(StringComparer.Ordinal);
        foreach (var (id, v) in values)
        {
            var s = Schema(schema, id, owner);
            ValidateObject(v, s.Fields, owner, "/" + id, complete: true);
            components.Add(id, new(s.Version, TypedObject((MetadataValue.Object)v, s.Fields)));
            slice.Add(id, s);
        }
        var traits = Traits(book, rb).ToArray();
        foreach (var binding in traits)
        {
            Require(!binding.Required || At(values, binding.Path) is not null, "trait.required", owner, binding.Path, "Required public binding has no value.");
            string id = Pointer(binding.Path, owner)[0]; slice.TryAdd(id, schema[id]); // Optional absent target still needs a declaration.
        }
        DefinitionKey? key = null;
        try
        {
            if (rb?.Family is { } family) key = new(family, rb.Revision!.Value, ComponentCanonicalizer.Digest(components));
            else _ = ComponentCanonicalizer.Encode(components); // The same merged byte budget applies to unbound art.
        }
        catch (InvalidDataException) { throw new ItemFault("item.budget", owner, "", "Merged components exceed their canonical limits."); }

        return new(new(components, slice, traits, key), traces ?? []);
    }
}

/// <summary>A detached, fully schema-validated book plan. Every accepted selection is still checked for legality, collisions and required values.</summary>
public sealed class PreparedItemResolver
{
    private readonly PeekedCookBook book;
    internal PreparedItemResolver(PeekedCookBook book) => this.book = book;

    internal Func<AssetTicket,CancellationToken,(IReadOnlyList<ExactLayerSelection> Rows,ResolvedItemComponents Facts)>
        PrepareAccepted(bool forced,CancellationToken preparationToken)
    {
        var lookup = book.Recipes.ToDictionary(r => r.Manifest.Id,
            r => { preparationToken.ThrowIfCancellationRequested(); return (Recipe:r, Lookup:SelectionValidator.LayerMap(r)); },
            StringComparer.Ordinal);
        return (ticket, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!lookup.TryGetValue(ticket.RecipeId,out var found))
                    throw new ItemFault("selection.recipe","/","/recipeId","Unknown accepted recipe.");
                SelectionValidator.RequireRecipeWeight(book.Manifest,ticket.RecipeId,forced);
                var rows = SelectionValidator.ExpandTicket(found.Recipe,found.Lookup,ticket);
                return (rows,ItemResolver.Compose(book.Manifest.ItemMetadata,found.Recipe,found.Lookup,rows,false,false,ct).Item);
            }
            catch (ItemFault problem) { throw new InvalidDataException(problem.Diagnostic.ToString()); }
        };
    }

    /// <summary>Resolve a complete ID-based selection from this validated plan. Only choose forced mode for an explicitly pinned recipe cook.</summary>
    /// <param name="recipeId">The exact source recipe ID.</param>
    /// <param name="selection">Present or omitted selection for each layer in order.</param>
    /// <param name="forcedRecipe">Whether the caller explicitly forced the recipe instead of a weighted book draw.</param>
    /// <param name="requireExactColors">Whether every colorized choice must specify exact hue and saturation.</param>
    /// <param name="localInspection">Whether to reveal actual values in the local diagnostic trace.</param>
    /// <param name="cancellation">Cooperative cancellation token.</param>
    /// <returns>The resolved definition and its trace, or the reason this selection was refused.</returns>
    public ItemOperationResponse<ItemResolution> Resolve(string recipeId, IReadOnlyList<ExactLayerSelection> selection,
        bool forcedRecipe = false, bool requireExactColors = true, bool localInspection = false, CancellationToken cancellation = default)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var recipe = SelectionValidator.Recipe(book, recipeId, forcedRecipe);
            SelectionValidator.Exact(recipe, selection, requireExactColors);
            return new(1, ItemResolver.Compose(book.Manifest.ItemMetadata, recipe, SelectionValidator.LayerMap(recipe), selection,
                true, localInspection, cancellation), []);
        }
        catch (ItemFault problem) { return new(1, null, [problem.Diagnostic]); }
    }
}
