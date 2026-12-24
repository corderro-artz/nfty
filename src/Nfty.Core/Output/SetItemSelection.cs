using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;

namespace Nfty.Core.Output;

/// <summary>Recovers which variant of which layer an asset in a Set was made from.</summary>
public static class SetItemSelection
{
    // Trusted current native selection. No label matching, visual-name backfill or
    // guessed omissions. Preparing the immutable lookup once keeps extend linear.
    internal static Action<NftyMetadata> Bind(LoadedCookBook book,string digest,bool forced,CancellationToken ct,PreparedItemResolver? prepared=null)
    {
        try { SelectionValidator.Pin(book,digest); }
        catch (ItemFault) { throw new InvalidDataException("Native operation requires the matching verified saved archive snapshot."); }
        var plan=prepared ?? ItemResolver.Prepare(PeekedCookBook.Of(book),ct).Result ?? throw new InvalidDataException("Invalid source item definitions.");
        var resolve=plan.PrepareAccepted(forced,ct);
        var recipes=book.Recipes.ToDictionary(r=>r.Manifest.Id,r=>(Recipe:r,Layers:r.Ingredients.ToDictionary(i=>i.Manifest.Id)),StringComparer.Ordinal);
        return m=>
        {
            ct.ThrowIfCancellationRequested();
            NativeItemCodec.Check(m.BookDigest==digest && recipes.ContainsKey(m.Recipe));
            var (recipe,ingredients)=recipes[m.Recipe];
            var (rows,facts)=resolve(NativeItemCodec.TicketOf(m),ct);
            NativeItemCodec.Check(rows.SequenceEqual(m.Selection!) && NativeItemCodec.SameFacts(m,facts));
            NativeItemCodec.Check(m.Canvas==CookBookCanvas.Of(book.Manifest,recipe.Manifest) &&
                m.DisplayPrefix==book.Manifest.Collection.Name && m.Description==book.Manifest.Collection.Description &&
                m.VisualTraits![0].Value==recipe.Manifest.Name);
            int trait=1, omitted=0;
            foreach (var s in rows)
            {
                var ing=ingredients[s.IngredientId].Manifest;
                if (s.VariantId is null) { NativeItemCodec.Check(m.AbsentLayers![omitted++]==ing.Name); continue; }
                var v=ing.Variants.Single(v=>v.Id==s.VariantId);
                NativeItemCodec.Check(m.VisualTraits![trait]==new MetadataAttribute(ing.Name,v.Name));
                trait+=ing.Kind==Model.LayerKind.Custom ? 1 : 2;
            }
        };
    }

    /// <summary>Return exact selected IDs for a current item only after verifying its saved CookBook and complete selection.</summary>
    /// <param name="book">The decoded, source-bound saved CookBook, not an editor's mutable reconstruction.</param>
    /// <param name="item">A validated current Set item.</param>
    /// <returns>Ordered present ingredient and variant IDs. Returns null on a different source or when no native row is available.</returns>
    public static IReadOnlyList<(string IngredientId,string VariantId)>? Resolve(LoadedCookBook book,SetItem item)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(item);
        if (item.Native is not { } native || native.BookDigest != book.SourceSha256) return null;
        try
        {
            var row=native.VerifiedRow;
            Bind(book,native.BookDigest,row.Policy!.ForcedRecipeId is not null,default)(row);
            return Array.AsReadOnly(native.Selection.Where(s=>s.VariantId is not null)
                .Select(s=>(s.IngredientId,s.VariantId!)).ToArray());
        }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>Maps a historical display Set item back onto its recipe's layers. Use the verified CookBook overload for current native items.</summary>
    /// <param name="recipe">The recipe the Set's book holds for this item.</param>
    /// <param name="item">The asset, as its metadata records it.</param>
    /// <returns>The present layers' ingredient id and variant id, bottom first, or <c>null</c> when
    /// the item is from another recipe or a layer cannot be told apart by name.</returns>
    /// <remarks>
    /// Names, not ids, because names are all a Set records — the same name-based reading
    /// <c>SelectionOdds.Of(SetItem)</c> makes. A layer whose trait matches no variant name, or more than
    /// one, cannot be resolved honestly, so the whole answer is <c>null</c>. A layer named in
    /// <see cref="SetItem.AbsentLayers"/> is skipped.
    /// </remarks>
    public static IReadOnlyList<(string IngredientId, string VariantId)>? Resolve(LoadedRecipe recipe, SetItem item)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(item);
        if (item.Native is not null || !string.Equals(recipe.Manifest.Id, item.Recipe, StringComparison.Ordinal)) return null;

        var absent = new HashSet<string>(item.AbsentLayers ?? Array.Empty<string>(), StringComparer.Ordinal);
        var traits = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in item.Rarity)
        {
            if (string.Equals(r.Trait_type, SetWriter.TypeTrait, StringComparison.Ordinal)) continue;
            if (absent.Contains(r.Trait_type)) continue;
            traits[r.Trait_type] = r.Value;
        }

        var byId = new Dictionary<string, LoadedIngredient>(StringComparer.Ordinal);
        foreach (var ing in recipe.Ingredients) byId[ing.Manifest.Id] = ing;

        var result = new List<(string, string)>();
        foreach (var ingId in recipe.Manifest.LayerOrder)
        {
            if (!byId.TryGetValue(ingId, out var ing)) return null;
            if (absent.Contains(ing.Manifest.Name)) continue;
            if (!traits.TryGetValue(ing.Manifest.Name, out var variantName)) return null;
            var matches = ing.Manifest.Variants
                .Where(v => string.Equals(v.Name, variantName, StringComparison.Ordinal)).ToList();
            if (matches.Count != 1) return null;
            result.Add((ingId, matches[0].Id));
        }
        return result;
    }
}
