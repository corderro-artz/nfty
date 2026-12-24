using System.Text.Json;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Items;

namespace Nfty.Core.Tests;

public sealed class MetadataOwnerTests
{
    [Fact]
    public void Inspection_is_reusable_as_a_batch_and_includes_inherited_owners()
    {
        using var book = Wave3SliceHarness.Hardware();
        var snapshot = MetadataOwners.Inspect(book);
        Assert.Equal(10, snapshot.Edits.Count);
        const string cooler = "/recipes/gpu/ingredients/cooler";
        Assert.Null(snapshot.Edits.Single(e => e.Owner == cooler + "/variants/short").Block);
        Assert.NotNull(snapshot.Edits.Single(e => e.Owner == cooler + "/variants/long").Block);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json.Options);
        var edit = JsonSerializer.Deserialize<ItemEditRequest>(bytes, Json.Options)!;
        var candidate = MetadataEdits.Apply(book, edit);
        Assert.Equal(bytes, JsonSerializer.SerializeToUtf8Bytes(MetadataOwners.Inspect(candidate), Json.Options));
        var recipe = book.Recipes[0];
        Assert.Contains(MetadataOwners.Inspect(recipe).Edits, e => e.Owner == "/ingredients/cooler/variants/long");
        Assert.Equal(["/", "/variants/long", "/variants/short"],
            MetadataOwners.Inspect(recipe.Ingredients[0]).Edits.Select(e => e.Owner));
        Assert.Equal("/variants/a~1b~0c", MetadataOwners.VariantOwner("/", "a/b~c"));
    }
}
