using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>
/// Two ways a Set could be written or re-read wrongly, both of which reached the user as either
/// corrupt output or a framework exception with nothing useful in it.
/// </summary>
public class SetOutputRobustnessTests
{
    private static LoadedIngredient Ing(string id, string name, params string[] variantIds) => new()
    {
        Manifest = new IngredientManifest(id, name, LayerKind.Custom, null,
            variantIds.Select(v => new Variant(v, v, 1)).ToList()),
        VariantImages = variantIds.ToDictionary(
            v => v, _ => new Image<Rgba32>(2, 2, new Rgba32(1, 2, 3, 255))),
    };

    private static LoadedCookBook Book(LoadedIngredient ing, string recipeName = "Cat")
    {
        var recipe = new LoadedRecipe
        {
            Manifest = new RecipeManifest("r", recipeName, new[] { ing.Manifest.Id },
                Array.Empty<IncompatibilityRule>()),
            Ingredients = new[] { ing },
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Book", new Dimensions(2, 2),
                new Collection("B", "d", "B"), new Dictionary<string, double> { ["r"] = 1.0 }),
            Recipes = new[] { recipe },
        };
    }

    /// <summary>
    /// An Ingredient named "Type" merged with the pseudo trait-type the Recipe is published under,
    /// because both live in one namespace in the rarity table. The shipped nfty/NNNN.json carried a
    /// duplicated row and a rarityPct of 200 — a percentage above 100, in the file a marketplace
    /// reads. It is refused up front, since after writing the two are indistinguishable: on extend
    /// both read back as the bare string "Type".
    /// </summary>
    [Fact]
    public void An_ingredient_named_Type_is_refused_rather_than_shipped_at_200_percent()
    {
        using var book = Book(Ing("l", SetWriter.TypeTrait, "Cat"));

        var problems = Validator.Validate(book);

        Assert.Contains(problems, p => p.Contains("reserved"));
        // And Generate refuses, because it validates itself.
        Assert.ThrowsAny<Exception>(() => Generator.Generate(book, new GenerateOptions(1, "s")));
    }

    /// <summary>An ordinary ingredient name is of course untouched.</summary>
    [Fact]
    public void An_ingredient_named_anything_else_is_fine()
    {
        using var book = Book(Ing("l", "Background", "Day"));

        Assert.Empty(Validator.Validate(book));
    }

    private static string RealSet(Wave3SliceHarness h)
    {
        string dir=h.PathTo("working");
        using var book=Book(Ing("l","Background","Day","Night"));
        CurrentSetFixture.Cook(book,new GenerateOptions(2,"source",EnforceUniqueDna:false),dir);
        return dir;
    }

    [Theory]
    [InlineData("dna",false)]
    [InlineData("setNumber",false)]
    [InlineData("not-json",false)]
    [InlineData("dna",true)]
    [InlineData("setNumber",true)]
    public async Task The_reader_names_the_member_and_known_missing_field_without_logging_private_content(string defect,bool useAsync)
    {
        using var h=new Wave3SliceHarness(); string dir=RealSet(h);
        string path=Path.Combine(dir,"nfty","0001.json"); const string canary="PRIVATE-CANARY";
        if(defect=="not-json") File.WriteAllText(path,"{"+canary);
        else {
            var row=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.True(row.Remove(defect)); row["description"]=canary;
            File.WriteAllText(path,row.ToJsonString());
        }
        var ex=useAsync ? await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.SummarizeCurrentAsync(dir)) :
            Assert.Throws<InvalidDataException>(()=>SetReader.SummarizeCurrent(dir));
        Assert.Contains("nfty/0001.json",ex.Message);
        if(defect!="not-json") Assert.Contains(defect,ex.Message,StringComparison.Ordinal);
        Assert.DoesNotContain(canary,ex.ToString(),StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renumbering_a_single_input_cannot_expose_a_private_directory_or_be_accepted_as_the_missing_row(bool gallery)
    {
        using var h=new Wave3SliceHarness(); string dir=RealSet(h);
        string local=Path.Combine(dir,"nfty");
        File.Move(Path.Combine(local,"0001.json"),Path.Combine(local,"0007.json"));
        var ex=gallery ? await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadCurrentAsync(dir)) :
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.SummarizeCurrentAsync(dir));
        Assert.Contains("nfty/0001.json",ex.Message,StringComparison.Ordinal);
        Assert.DoesNotContain(h.Dir,ex.ToString(),StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("nfty", false)]
    [InlineData("nfty", true)]
    [InlineData("images", false)]
    [InlineData("images", true)]
    [InlineData("images/0001.png", false)]
    [InlineData("images/0001.png", true)]
    public async Task Missing_required_members_expose_only_the_canonical_logical_path(string member,bool gallery)
    {
        using var h=new Wave3SliceHarness();string dir=RealSet(h),original=Path.Combine(dir,member);
        string moved=h.PathTo("private-previous-location");
        if(Directory.Exists(original)) Directory.Move(original,moved); else File.Move(original,moved);
        var error=gallery ? await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadCurrentAsync(dir)) :
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.SummarizeCurrentAsync(dir));
        Assert.Contains(member,error.Message,StringComparison.Ordinal);
        Assert.DoesNotContain(h.Dir,error.ToString(),StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_well_formed_set_recovers_its_real_ordered_DNAs_and_next_issued_number()
    {
        using var h=new Wave3SliceHarness(); string dir=RealSet(h);
        using var set=SetReader.ReadCurrent(dir);
        var existing=SetReader.SummarizeCurrent(dir);
        Assert.Equal(2,existing.Dnas.Count);
        Assert.Equal(set.Items.Select(i=>i.Dna),existing.Dnas);
        Assert.Equal(3,existing.NextNumber);
    }
}
