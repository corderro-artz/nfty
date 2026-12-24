using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Stats;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class BookRateTargetsTests
{
    private static string Table(string path, params DefinitionKey[] extra)
    {
        var rate = new GameDropRate("fixture:parts", 2, "standard", 1, true, "none", "pinnedDefinition", "exact", 0.125m);
        var table = new GameRateManifest(1, "fraction", [Target, ..extra], [new(Target, rate)], []);
        using var output = File.Create(path);
        table.Write(output, table.Targets);
        return path;
    }

    [Fact]
    public void Weighted_and_forced_books_resolve_only_reachable_definitions()
    {
        using var h = new Wave3SliceHarness();
        using var book = Hardware();
        string path = Table(h.PathTo("pool.json"));
        Assert.Equal(0.125m, Assert.Single(BookRateTargets.Read(book, path).For(Target)).Probability);
        var weights = Assert.IsType<Dictionary<string, double>>(book.Manifest.RecipeWeights);
        weights["gpu"] = 0;
        Assert.Throws<InvalidDataException>(() => BookRateTargets.Read(book, path));
        Assert.Single(BookRateTargets.Read(book, path, default, "gpu").For(Target));
        weights["gpu"] = 1;
        var gpu = book.Recipe("gpu");
        var badge = Assert.IsType<Dictionary<string, double>>(gpu.Manifest.AbsentPercent);
        badge["badge"] = 0;
        Assert.Throws<InvalidDataException>(() => BookRateTargets.Read(book, path));
        badge["badge"] = 50;
        var rule = new IncompatibilityRule(RuleType.Require, new("cooler", "long"), [new("badge", "on")]);
        // The original graph owns these images. The borrowed view changes only the legal selections.
        var view = new LoadedCookBook { Manifest = book.Manifest, Recipes = [
            new LoadedRecipe { Manifest = gpu.Manifest with { Rules = [rule] }, Ingredients = gpu.Ingredients },
            book.Recipe("case")] };
        Assert.Throws<InvalidDataException>(() => BookRateTargets.Read(view, path));
        Assert.Throws<OperationCanceledException>(() => BookRateTargets.Read(book, path, new CancellationToken(true)));
        using (var file = File.Create(path)) file.SetLength(GameRateManifest.MaxBytes + 1);
        Assert.Throws<InvalidDataException>(() => BookRateTargets.Read(book, path));
    }

    [Fact]
    public void Wide_books_refuse_an_incomplete_enumeration_instead_of_guessing()
    {
        using var h = new Wave3SliceHarness();
        using var original = Hardware();
        var gpu = original.Recipe("gpu");
        var layers = gpu.Ingredients.ToList();
        try
        {
            for (int i = 0; i < 15; i++)
            {
                var id = FormattableString.Invariant($"extra{i}");
                layers.Add(Layer(id, id, new(64, 32), null, ("a", "A", null), ("b", "B", null)));
            }
            var manifest = gpu.Manifest with { LayerOrder = layers.Select(l => l.Manifest.Id).ToArray() };
            var view = new LoadedCookBook { Manifest = original.Manifest, Recipes = [
                new LoadedRecipe { Manifest = manifest, Ingredients = layers }, original.Recipe("case")] };
            var error = Assert.Throws<InvalidDataException>(() => BookRateTargets.Read(view, Table(h.PathTo("rates.json"))));
            Assert.Contains("budget", error.Message);
        }
        finally
        {
            foreach (var layer in layers.Skip(gpu.Ingredients.Count)) layer.Dispose();
        }
    }

    [Fact]
    public async Task Only_a_new_game_snapshot_can_replace_the_private_table()
    {
        using var fixture = new NativePublishFixture();
        using var source = CookBookArchive.ReadForNativeItems(fixture.Book);
        string path = Table(fixture.PathOf("rates.json"));
        var rates = BookRateTargets.Read(source, path);
        var old = Tree(fixture.Source);
        var request = fixture.R("game") with { Package = NativePackage.GamePack, RevisedRates = rates };
        var prior = await SetExporter.PlanNativeAsync(fixture.Source, request with { RevisedRates = null });
        var plan = await SetExporter.PlanNativeAsync(fixture.Source, request);
        Assert.NotEqual(prior.DisclosureDigest, plan.DisclosureDigest);
        var folder = await SetExporter.WriteNativeAsync(plan, plan.Approve(plan.DisclosureDigest));
        var index = ReadJson(Path.Combine(folder, "game-index.json"));
        Assert.Equal(rates.SnapshotDigest, index.GetProperty("gameRatesDigest").GetString());
        for (int n = 1; n <= 2; n++)
        {
            string file = Path.Combine("nfty", SetLayout.Stem(n) + ".json");
            var original = SetReader.ReadNativeItem(Path.Combine(fixture.Source, file));
            var revised = SetReader.ReadNativeItem(Path.Combine(folder, file));
            Assert.Empty(original.DropRates!.Game);
            Assert.Equal(original.DropRates.Generation, revised.DropRates!.Generation);
            Assert.Equal(original.DropRates.Observed, revised.DropRates.Observed);
            Assert.Equal(original.Item!.Key, revised.Item!.Key);
            Assert.Equal(0.125m, Assert.Single(revised.DropRates.Game).Probability);
            Assert.Null(revised.DropRates.GameUnavailableReason);
        }
        Assert.Equal(old, Tree(fixture.Source));
        var empty = GameRateManifest.Template([Target]).Bind([Target]);
        var blank = await SetExporter.PlanNativeAsync(fixture.Source,
            fixture.R("empty") with { Package = NativePackage.GamePack, RevisedRates = empty });
        var missing = NativeItemCodec.Decode(blank.ReadEntry("nfty/0001.json")).DropRates!;
        Assert.Empty(missing.Game);
        Assert.Equal("noMatchingGameRate", missing.GameUnavailableReason);
        foreach (var package in Enum.GetValues<NativePackage>().Where(p => p != NativePackage.GamePack))
            await Assert.ThrowsAsync<InvalidDataException>(() => SetExporter.PlanNativeAsync(fixture.Source,
                fixture.R("other") with { Package = package, RevisedRates = rates }));
    }

    [Fact]
    public async Task An_unrolled_target_needs_the_original_book_even_if_the_table_omits_its_rate()
    {
        using var h = new Wave3SliceHarness();
        using var authored = Hardware();
        string path = h.PathTo("source.cbk"), folder = h.PathTo("working");
        CookBookArchive.WriteForNativeItems(path, authored);
        using var saved = CookBookArchive.ReadForNativeItems(path);
        var prepared = ItemResolver.Prepare(PeekedCookBook.Of(saved)).Result!;
        var other = prepared.Resolve("gpu", [new("cooler", "short"), new("badge", null)]).Result!.Item.Key!;
        var table = Table(h.PathTo("rates.json"), other);
        SetWriter.CookNative(saved, Options(1) with { RecipeId = "gpu" }, folder, SetId);
        var bound = BookRateTargets.Read(saved, table);
        var request = new NativePublishRequest(NativePackage.GamePack, Public, h.PathTo("game")) { RevisedRates = bound };
        var plan = await SetExporter.PlanNativeAsync(folder, request);
        Assert.Equal(1, plan.Count);
        var unbound = BookRateTargets.Read([Target, other], table);
        await Assert.ThrowsAsync<InvalidDataException>(() => SetExporter.PlanNativeAsync(folder, request with { RevisedRates = unbound }));
        using var different = new NativePublishFixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => SetExporter.PlanNativeAsync(different.Source, request));
    }
}
