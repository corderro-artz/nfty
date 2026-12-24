using Nfty.Core.Formats;
using Nfty.Core.Editing;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Stats;
using Nfty.Model;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class NativeSampleCapture
{
    [Fact]
    public async Task Generate_mixed_example()
    {
        using var h = new Wave3SliceHarness();
        var output = Environment.GetEnvironmentVariable("NFTY_ITEM_SAMPLE") ?? h.Dir;
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new IOException("Choose an empty sample directory.");
        string P(string name) => Path.Combine(output, name);
        Directory.CreateDirectory(output);
        using var hardware = Hardware();
        using var art = Hardware(false);
        using var medical = Medical();
        CookBookArchive.WriteForNativeItems(P("hardware.cbk"), hardware);
        CookBookArchive.WriteForNativeItems(P("art.cbk"), art);
        CookBookArchive.WriteForNativeItems(P("medical.cbk"), medical);
        using var book = CookBookArchive.ReadForNativeItems(P("hardware.cbk"));
        using var cooler = PortableAssetEdits.ExtractIngredient(book, "gpu", "cooler");
        IngredientArchive.WriteForNativeItems(P("cooler.igt"), cooler);
        var game = new GameRateManifest(1, "fraction", [Target],
            [new(Target, Assert.Single(Pool().For(Target)))], []);
        using (var stream = File.Create(P("rates.json"))) game.Write(stream, [Target]);
        await SetWriter.CookNativeAsync(book, Options(20), P("native"), SetId, Pool(), new RealPublisherModel(ModelFormat.Glb));
        var chosen = Directory.EnumerateFiles(P("native/nfty"), "*.json").Order(StringComparer.Ordinal)
            .First(file => LongBare(ReadJson(file)));
        var item = NativeItem.Read(chosen);
        Assert.Equal(Target, item.Item.Key);
        File.Copy(chosen, P("gpu.json"));
        foreach (var package in new[] { NativePackage.GamePack, NativePackage.Marketplace })
        {
            var request = new NativePublishRequest(package, Public, P(package.ToString())) { LogicalNumber = item.SetNumber };
            var plan = await SetExporter.PlanNativeAsync(P("native"), request);
            await SetExporter.WriteNativeAsync(plan, plan.Approve(plan.DisclosureDigest));
        }
    }
}
