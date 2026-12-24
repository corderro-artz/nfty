using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class SelectionRenderTests
{
    [Fact]
    public void Explicit_preview_replays_only_the_pinned_selection_at_recipe_size()
    {
        using var h = new Wave3SliceHarness();
        using var source = Hardware();
        var path = h.PathTo("gpu.cbk");
        CookBookArchive.WriteForNativeItems(path, source);
        using var book = CookBookArchive.ReadForNativeItems(path);
        var request = new ItemSelectionRequest(1, book.SourceSha256!, "gpu",
            [new("cooler", "long"), new("badge", null)]);
        using var asset = Generator.RenderSelection(book, request);
        Assert.Equal((64, 32), (asset.Image.Width, asset.Image.Height));
        Assert.Equal("badge", Assert.Single(asset.AbsentLayers).IngredientId);
        Assert.Equal("long", Assert.Single(asset.Traits).VariantId);
        var original = book.Recipes.Single(r => r.Manifest.Id == "gpu").Ingredients.Single(i => i.Manifest.Id == "cooler").VariantImages["long"];
        Assert.Equal(original[1, 1], asset.Image[1, 1]);
        Assert.Throws<InvalidDataException>(() => Generator.RenderSelection(book, request with { BookDigest = new string('0', 64) }));
    }
}
