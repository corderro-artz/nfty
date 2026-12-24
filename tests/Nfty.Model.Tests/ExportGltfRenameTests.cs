using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Model.Tests;

/// <summary>A .gltf with a separate .bin keeps working after an export renames the pair to token ids.</summary>
public class ExportGltfRenameTests
{
    [Fact]
    public async Task A_renamed_gltf_still_parses_and_its_buffer_resolves()
    {
        using var root=new TestDirectory();
        string setDir=Path.Combine(root.Path,"Box");
        string source=Path.Combine(root.Path,"box.cbk");
        using(var book=ModelBook()) CookBookArchive.Write(source,book.Manifest,book.Recipes);
        SetWriter.CookCurrent(source,new GenerateOptions(2,"g",EnforceUniqueDna:false),setDir,
            modelerFactory:(book,_)=>new SetModeler(book,new RiseOptions { Format=ModelFormat.GltfWithBin }));
        var profile=new PublicProfile(PublicTarget.OpenSea){Files=new("token-id",0)};
        var plan=await SetExporter.PlanCurrentAsync(setDir,new NativePublishRequest(NativePackage.PublicAssetPack,profile,Path.Combine(root.Path,"public")));
        Assert.Contains(plan.Entries,e=>e.Name=="models/1.gltf");
        Assert.Contains(plan.Entries,e=>e.Name=="models/1.bin");
        string result=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest));

        string gltf = Path.Combine(result, "models", "1.gltf");
        Assert.True(File.Exists(Path.Combine(result, "models", "1.bin")));
        Assert.False(File.Exists(Path.Combine(result, "models", "0002.bin")));
        var read = GltfReader.Read(gltf);   // resolves buffers[0].uri beside the file
        Assert.True(read.Mesh.TriangleCount > 0);

        // Renaming keeps the entire visual model, not arbitrary editor fields from the source document.
        string originalPath=Path.Combine(setDir,"models","0002.gltf");
        var original=JsonNode.Parse(File.ReadAllText(originalPath))!;
        var renamed=JsonNode.Parse(File.ReadAllText(gltf))!;
        Assert.Equal("0002.bin",original["buffers"]![0]!["uri"]!.GetValue<string>());
        Assert.Equal("1.bin",renamed["buffers"]![0]!["uri"]!.GetValue<string>());
        var model=GltfReader.Read(originalPath);
        Assert.Equal(model.Mesh.Positions,read.Mesh.Positions);
        Assert.Equal(model.Mesh.Normals,read.Mesh.Normals);
        Assert.Equal(model.Mesh.TexCoords,read.Mesh.TexCoords);
        Assert.Equal(model.Mesh.Indices,read.Mesh.Indices);
        using var a=Image.Load<Rgba32>(model.TexturePng); using var b=Image.Load<Rgba32>(read.TexturePng);
        Assert.Equal(a.Size,b.Size); for(int y=0;y<a.Height;y++) for(int x=0;x<a.Width;x++) Assert.Equal(a[x,y],b[x,y]);
        Assert.False(Directory.Exists(Path.Combine(result,"nfty")));
        Assert.Throws<InvalidDataException>(()=>SetReader.ReadCurrent(result));
        using var reopened=SetReader.ReadCurrent(setDir);
        Assert.Equal(2,reopened.Items.Count);
        Assert.Equal(2,Directory.GetFiles(Path.Combine(result,"models"),"*.gltf").Length);
    }

    private sealed class TestDirectory:IDisposable
    {
        private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("nfty-gltf-");
        public string Path=>root.FullName;
        public void Dispose()=>root.Delete(true);
    }

    private static LoadedCookBook ModelBook()
    {
        Image<Rgba32> Solid() => new(8, 8, new Rgba32(30, 120, 200, 255));
        var ing = new LoadedIngredient
        {
            Manifest = new IngredientManifest("body", "Body", LayerKind.Custom, null,
                [new Variant("v", "Blue", 1), new Variant("w", "Blue2", 1)]),
            VariantImages = new Dictionary<string, Image<Rgba32>> { ["v"] = Solid(), ["w"] = Solid() },
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Box", new Dimensions(8, 8),
                new Collection("Box", "d", "BX"), new Dictionary<string, double> { ["r"] = 100 }),
            Recipes = [new LoadedRecipe { Manifest = new RecipeManifest("r", "R", ["body"], []), Ingredients = [ing] }],
        };
    }
}
