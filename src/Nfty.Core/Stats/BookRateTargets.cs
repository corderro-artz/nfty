using Nfty.Core.Formats;
using Nfty.Core.Items;

namespace Nfty.Core.Stats;

// Resolve definitions from authoring data, never from a consumer-supplied list of claims.
// The book binding is also needed at export: a short cook can miss valid definitions.
internal static class BookRateTargets
{
    internal static BoundGameRates Read(LoadedCookBook book, string path, CancellationToken ct = default) =>
        Read(book, path, ct, null);

    internal static BoundGameRates Read(LoadedCookBook book, string path, CancellationToken ct, string? forcedRecipeId) =>
        Read(Resolve(book, forcedRecipeId, ct), path, ct).ForBook(book.SourceSha256);

    internal static BoundGameRates Read(IEnumerable<DefinitionKey> targets, string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        if (input.Length > GameRateManifest.MaxBytes)
            throw new InvalidDataException("Game rate manifest exceeds its byte limit.");
        var data = new byte[(int)input.Length];
        input.ReadExactly(data);
        if (input.ReadByte() != -1) throw new InvalidDataException("Game rate manifest changed during reading.");
        ct.ThrowIfCancellationRequested();
        return GameRateManifest.Read(data, targets);
    }

    private static IEnumerable<DefinitionKey> Resolve(LoadedCookBook book, string? forcedRecipeId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = PeekedCookBook.Of(book);
        var prepared = ItemResolver.Prepare(source, ct);
        var resolver = prepared.Result ?? throw new InvalidDataException(string.Join(Environment.NewLine, prepared.Diagnostics));
        long remaining = 65_536, visits = 4_194_304;
        foreach (var recipe in source.Recipes)
        {
            ct.ThrowIfCancellationRequested();
            var r = recipe.Manifest;
            bool forced = r.Id == forcedRecipeId;
            if (r.ItemMetadata?.Family is null || (!forced && !(source.Manifest.RecipeWeights.GetValueOrDefault(r.Id) > 0)))
                continue;

            var layers = recipe.Ingredients.ToDictionary(i => i.Id, StringComparer.Ordinal);
            var choices = new List<ExactLayerSelection[]>();
            long count = 1, cost = source.Recipes.Count + r.Rules.Count;
            foreach (var id in r.LayerOrder)
            {
                ct.ThrowIfCancellationRequested();
                double absent = r.AbsentPercentOf(id);
                var options = new List<ExactLayerSelection>();
                if (absent > 0) options.Add(new(id, null));
                var variants = layers[id].Variants;
                cost += 1 + variants.Count;
                if (absent < 100)
                    foreach (var variant in variants)
                        if (variant.Weight > 0) options.Add(new(id, variant.Id));
                if (options.Count == 0) throw new InvalidDataException("A game definition layer has no available choices.");
                count = Math.Min(remaining + 1, count * options.Count);
                choices.Add(options.ToArray());
            }

            // Limit both the Cartesian product and the repeated validation of wide recipes.
            if (count > remaining || count * cost > visits)
                throw new InvalidDataException("Game rate target enumeration exceeds the book budget. Bind the rates to a cooked Set instead.");
            remaining -= count;
            visits -= count * cost;
            var selection = new ExactLayerSelection[choices.Count];
            for (long n = 0; n < count; n++)
            {
                ct.ThrowIfCancellationRequested();
                long cursor = n;
                for (int i = 0; i < choices.Count; i++)
                {
                    selection[i] = choices[i][cursor % choices[i].Length];
                    cursor /= choices[i].Length;
                }
                var resolved = resolver.Resolve(r.Id, selection, forced, requireExactColors: false, cancellation: ct);
                if (resolved.Result?.Item.Key is { } key) yield return key;
                else if (resolved.Diagnostics is not [{ Code: "selection.rule" }])
                    throw new InvalidDataException(string.Join(Environment.NewLine, resolved.Diagnostics));
            }
        }
    }
}
