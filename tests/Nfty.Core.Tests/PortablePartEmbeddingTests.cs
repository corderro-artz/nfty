using Nfty.Core.Editing;
using Nfty.Core.Model;

namespace Nfty.Core.Tests;

public class PortablePartEmbeddingTests
{
    private static ItemMetadataBlock Root(string type = "int") => new()
    {
        Format = 1, Schemas = new Dictionary<string, ComponentSchema>
        {
            ["pc:gpu"] = new(1, new Dictionary<string, ComponentField> { ["lengthMm"] = new(type) })
        }
    };

    [Fact]
    public void Verifies_the_registry_without_changing_or_dropping_local_content()
    {
        var root = Root();
        var manifest = new RecipeManifest("r", "R", [], []) { ItemMetadata = root with { Family = "pc:card", Requires = ["pc:gpu"] } };
        var embedded = PortablePartEmbedding.ForParent(manifest, root);
        Assert.Equal("pc:card", embedded.ItemMetadata!.Family);
        Assert.Equal(["pc:gpu"], embedded.ItemMetadata.Requires);
        Assert.Null(embedded.ItemMetadata.Format);
        Assert.Null(embedded.ItemMetadata.Schemas);
        Assert.NotNull(manifest.ItemMetadata.Schemas);
        Assert.Throws<InvalidDataException>(() => PortablePartEmbedding.ForParent(manifest, Root("string")));
        Assert.Throws<InvalidDataException>(() => PortablePartEmbedding.ForParent(manifest, new() { Format = 1 }));
        Assert.Throws<InvalidDataException>(() => PortablePartEmbedding.ForParent(manifest, null));
    }
}
