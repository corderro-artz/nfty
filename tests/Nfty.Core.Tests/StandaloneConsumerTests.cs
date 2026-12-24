using Nfty.Core.Output;

namespace Nfty.Core.Tests;

public sealed class StandaloneConsumerTests
{
    [Fact]
    public void Consumer_can_use_a_detached_record_and_rejects_an_incomplete_copy()
    {
        using var h = new Wave3SliceHarness();
        string detached = h.PathTo("item.json");
        using (var data = new NativePublishFixture())
            File.Copy(Path.Combine(data.Source, "nfty", "0001.json"), detached);
        var row = NativeItem.Read(detached);
        Assert.Equal(1, row.Format);
        Assert.Equal(("exports-A", 1, "gpu"), (row.SetId, row.SetNumber, row.RecipeId));
        Assert.Equal(Wave3SliceHarness.Target, row.Item.Key);
        Assert.Equal(2, row.DropRates.Observed.Count);
        Assert.Equal("noGameRateManifest", row.DropRates.GameUnavailableReason);
        Assert.Equal("long", row.Selection.Single(x => x.IngredientId == "cooler").VariantId);
        Assert.Equal(64, row.ResourceHashes["images/0001.png"].Length);
        File.WriteAllText(detached, "{}");
        Assert.Throws<InvalidDataException>(() => NativeItem.Read(detached));
    }
}
