using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Model;

namespace Nfty.Core.Tests;

public class RichContractModelTests
{
    [Fact]
    public void New_declarations_do_not_change_legacy_positional_deconstruction()
    {
        var v = new Variant("blue", "Blue", 1);
        var (id, name, weight) = v;
        Assert.Equal(("blue", "Blue", 1d), (id,name,weight));
        Assert.DoesNotContain("itemMetadata", JsonSerializer.Serialize(v,Json.Options),StringComparison.Ordinal);
        var edited = v with { ItemMetadata = new ItemMetadataBlock { Format = 1 } };
        Assert.NotEqual(v,edited);
        Assert.Contains("itemMetadata", JsonSerializer.Serialize(edited,Json.Options),StringComparison.Ordinal);
        Assert.Equal(1,JsonSerializer.Deserialize<Variant>(JsonSerializer.Serialize(edited,Json.Options),Json.Options)!.ItemMetadata!.Format);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1e-50")]
    [InlineData("0.12345678901234567890123456789")]
    [InlineData("100000000000000000000000000000")]
    [InlineData("{\"n\":1,\"n\":2}")]
    public void Lossy_or_ambiguous_values_are_refused(string input) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MetadataValue>(input,Json.Options));

    [Theory]
    [InlineData("0", typeof(MetadataValue.Integer))]
    [InlineData("false", typeof(MetadataValue.Boolean))]
    [InlineData("\"8\"", typeof(MetadataValue.Text))]
    [InlineData("0.125", typeof(MetadataValue.Number))]
    [InlineData("[]", typeof(MetadataValue.Sequence))]
    [InlineData("{}", typeof(MetadataValue.Object))]
    public void Json_scalar_kinds_are_retained(string input, Type expected) =>
        Assert.IsType(expected,JsonSerializer.Deserialize<MetadataValue>(input,Json.Options));

    [Fact]
    public void Peeked_menu_rebuilds_variants_without_private_data()
    {
        var v = new Variant("v","Visible",1) { ItemMetadata=new ItemMetadataBlock { Family="never-in-menu" } };
        var ing=new IngredientManifest("i","I",LayerKind.Custom,null,[v]);
        var rec=new RecipeManifest("r","R",["i"],[]);
        var book=new CookBookManifest("b","B",new(32,32),new("B","D","B"),new Dictionary<string,double>{{"r",1}});
        var menu=MenuProjection.From(new PeekedCookBook(book,[new(rec,[ing])]));
        string json=JsonSerializer.Serialize(menu,Json.Options);
        Assert.DoesNotContain("never-in-menu",json,StringComparison.Ordinal);
        Assert.DoesNotContain("itemMetadata",json,StringComparison.Ordinal);
        Assert.Contains("Visible",json,StringComparison.Ordinal);
    }
}
