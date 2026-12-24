using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public sealed class PortableImportReviewTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("nfty-portable-review-");
    private string At(string name) => Path.Combine(temp.FullName, name);
    public void Dispose() => temp.Delete(true);

    private void Book(string description)
    {
        using var ing = Layer("base");
        var rec = new LoadedRecipe { Manifest = new("base","Base",["base"],[]), Ingredients = [ing] };
        CookBookArchive.WriteForNativeItems(At("book.cbk"),new LoadedCookBook
        {
            Manifest = new("book","Book",new(2,2),new("Parts",description,"P"),new Dictionary<string,double>{["base"]=1}),
            Recipes = [rec]
        });
    }

    private static LoadedIngredient Layer(string id, ItemMetadataBlock? block = null) => new()
    {
        Manifest = new IngredientManifest(id, id, LayerKind.Custom, null, [new("v","V",1)]) { ItemMetadata = block },
        VariantImages = new Dictionary<string,Image<Rgba32>> { ["v"] = new(2,2,new Rgba32(40,60,80,255)) }
    };

    private void Part(string unit)
    {
        var block = new ItemMetadataBlock { Format = 1,
            Schemas = new Dictionary<string,ComponentSchema> { ["test:measure"] = new(1, new Dictionary<string,ComponentField>{
                ["length"] = new("int") { Unit = unit } }) },
            Values = new Dictionary<string,MetadataValue> { ["test:measure"] = new MetadataValue.Object(
                new Dictionary<string,MetadataValue> { ["length"] = new MetadataValue.Integer(7) }) } };
        using var ing = Layer("extra", block);
        IngredientArchive.WriteForNativeItems(At("extra.igt"), ing);
    }

    private PortableImportReview Open(string output = "new.cbk") => PortableImportReview.Open(At("book.cbk"),
        At("extra.igt"), At(output), "base");

    [Fact]
    public void Same_id_with_changed_definition_source_or_destination_requires_new_review_before_write()
    {
        Book("initial"); Part("mm");
        using var initial = Open();
        Assert.Equal("mm", initial.Declarations["test:measure"].Fields["length"].Unit);
        string digest = initial.ApprovalDigest;
        using (var same = Open()) Assert.Equal(digest, same.ApprovalDigest);
        using (var other = Open("different.cbk")) Assert.Throws<InvalidDataException>(() => other.Write(["test:measure"], digest));
        Part("cm");
        using (var altered = Open()) Assert.Throws<InvalidDataException>(() => altered.Write(["test:measure"], digest));
        Assert.Throws<IOException>(() => initial.Write(["test:measure"], digest)); // held plan's source path changed
        using var newPlan = Open();
        Book("edited book");
        using var final = Open();
        Assert.Throws<InvalidDataException>(() => final.Write(["test:measure"],newPlan.ApprovalDigest));
        Assert.Throws<IOException>(() => newPlan.Write(["test:measure"],newPlan.ApprovalDigest));
        Assert.Throws<InvalidDataException>(() => final.Write(["test:measure"],null));
        Assert.Throws<InvalidDataException>(() => final.Write([],final.ApprovalDigest));
        Assert.False(File.Exists(At("new.cbk")));
        Assert.False(File.Exists(At("different.cbk")));
        final.Write(["test:measure"],final.ApprovalDigest);
        using var result = CookBookArchive.ReadForNativeItems(At("new.cbk"));
        Assert.Equal("cm",result.Manifest.ItemMetadata!.Schemas!["test:measure"].Fields["length"].Unit);
        Assert.Throws<IOException>(() => Open("book.cbk")); // never writes back over either input
    }
}
