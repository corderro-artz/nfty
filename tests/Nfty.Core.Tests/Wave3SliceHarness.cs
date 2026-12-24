using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

// Owns only a newly created temporary folder. All fixtures are read-only.
internal sealed class Wave3SliceHarness : IDisposable
{
    internal readonly string Dir = Directory.CreateTempSubdirectory("nfty-wave3-t-").FullName;
    internal const string Seed = "native-event-v1";
    internal const string SetId = "test:clockout";
    internal const string Canary = "PRIVATE_OPTIONAL_BADGE";
    internal string PathTo(string name) => Path.Combine(Dir, name);
    public void Dispose() => Directory.Delete(Dir, recursive: true);

    internal static string RepoFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, Path.Combine(parts));
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }

    internal static JsonElement Fixture(string name) => ReadJson(RepoFile("tests", "contracts", "rich-items-v1", name));
    internal static JsonElement ReadJson(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone();
    }

    internal static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static LoadedIngredient Layer(string id, string name, Dimensions canvas, ItemMetadataBlock? block,
        params (string Id, string Label, ItemMetadataBlock? Block)[] choices)
    {
        var images = new Dictionary<string, Image<Rgba32>>(StringComparer.Ordinal);
        for (int n = 0; n < choices.Length; n++)
        {
            var image = new Image<Rgba32>(canvas.Width, canvas.Height);
            // Distinct asymmetric marks expose mirroring, unintended resize and wrong selection.
            image[1 + n, 1] = new Rgba32((byte)(90 + 50*n), (byte)id[0], (byte)choices[n].Id[0], 255);
            image[canvas.Width - 2, canvas.Height - 3] = new Rgba32((byte)id[0], 28, (byte)(33 + n), 255);
            images.Add(choices[n].Id, image);
        }
        return new LoadedIngredient
        {
            Manifest = new(id, name, LayerKind.Custom, null,
                choices.Select(v => new Variant(v.Id, v.Label, 1) { ItemMetadata = v.Block }).ToArray()) { ItemMetadata = block },
            VariantImages = images
        };
    }

    internal static LoadedCookBook Hardware(bool rich = true)
    {
        var fixture = Fixture("hardware.authored.json");
        ItemMetadataBlock? B(string id) => rich ? fixture.GetProperty(id).Deserialize<ItemMetadataBlock>(Json.Options)! : null;
        Dimensions gpu = new(64,32), tower = new(64,64);
        var cooler = Layer("cooler","Cooler",gpu,B("cooler"),("long","Long",B("long")),("short","Short",null));
        var badge = Layer("badge","Badge",gpu,B("badge"),("on","Present",null));
        var plate = Layer("plate","Plate",tower,null,("black","Black",null));
        return new()
        {
            Manifest = new("book","Bench",new(32,32),new("Clockout","Modular PC parts","CLK"),
                new Dictionary<string,double> { ["gpu"] = 1, ["case"] = 3 }, RecipeOrder: ["gpu","case"]) { ItemMetadata = B("book") },
            Recipes = [new() { Manifest = new("gpu","GPU",["cooler","badge"],[], Canvas:gpu,
                    AbsentPercent: new Dictionary<string,double> { ["badge"] = 50 }) { ItemMetadata = B("gpu") },
                    Ingredients = [cooler,badge] },
                new() { Manifest = new("case","Case",["plate"],[],Canvas:tower), Ingredients = [plate] }]
        };
    }

    internal static LoadedCookBook Medical()
    {
        var f=Fixture("medical.expected.json");
        var components=f.GetProperty("components");
        var schemas = new Dictionary<string,ComponentSchema>();
        var values = new Dictionary<string,MetadataValue>();
        foreach (var c in components.EnumerateObject())
        {
            var fields = new Dictionary<string,ComponentField>();
            var v = c.Value.GetProperty("value");
            foreach (var p in v.EnumerateObject())
                fields[p.Name] = new(p.Value.ValueKind switch {
                    JsonValueKind.True or JsonValueKind.False => "bool", JsonValueKind.String => "string",
                    JsonValueKind.Number when p.Value.TryGetInt64(out _) => "int", _ => "decimal"
                });
            schemas.Add(c.Name,new(1,fields));
            values.Add(c.Name,v.Deserialize<MetadataValue>(Json.Options)!);
        }
        var closure = values["loot:pouch"];
        values.Remove("loot:pouch");
        var pouch = Layer("pouch","Closure",new(32,32),null,("zip","Zip pulls",
            new() { Values = new Dictionary<string,MetadataValue> { ["loot:pouch"] = closure } }));
        return new()
        {
            Manifest = new("med","Medic",new(32,32),new("Field","Synthetic medical example","MED"),
                new Dictionary<string,double> { ["afak"] = 1 }) { ItemMetadata = new() { Format = 1, Schemas = schemas }},
            Recipes = [new() { Manifest = new("afak","Field kit",["pouch"],[]) { ItemMetadata = new() {
                Family=f.GetProperty("family").GetString(), Revision=1, Values=values }}, Ingredients=[pouch] }]
        };
    }

    internal static GenerateOptions Options(int count) => new(count,Seed,EnforceUniqueDna:false);
    internal static DefinitionKey Target => new("clockout:gpu",1,Fixture("canonical.vectors.json")
        .EnumerateArray().Single(v => v.GetProperty("id").GetString()=="gpu").GetProperty("sha256").GetString()!);

    internal static BoundGameRates Pool()
    {
        var rate = new GameDropRate("fixture:parts",1,"standard",1,true,"none","pinnedDefinition","exact",0.05m);
        return new GameRateManifest(1,"fraction",[Target],[new(Target,rate)],[]).Bind([Target]);
    }

    internal static PublicProfile Public => new(PublicTarget.OpenSea) {
        ForRelease=true, ImageBaseUri="https://example.com/images/", ModelBaseUri="https://example.com/models/",
        TokenBaseUri="https://example.com/metadata/" };

    internal static string[] Tree(string dir) => Directory.EnumerateFiles(dir,"*",SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(dir,p).Replace('\\','/')+":"+Digest(p)).Order(StringComparer.Ordinal).ToArray();
    internal static string[] Contents(string dir) => Directory.EnumerateFileSystemEntries(dir,"*",SearchOption.AllDirectories)
        .Select(p=>Path.GetRelativePath(dir,p)).Order(StringComparer.Ordinal).ToArray();
    internal static IEnumerable<(string Path, JsonElement Json)> NativeRows(string dir) =>
        Directory.EnumerateFiles(Path.Combine(dir,"nfty"),"*.json").Order(StringComparer.Ordinal).Select(p => (p,ReadJson(p)));

    internal static ExactLayerSelection[] Selection(JsonElement row) =>
        row.GetProperty("selection").Deserialize<ExactLayerSelection[]>(Json.Options)!;
    internal static bool LongBare(JsonElement row) => row.GetProperty("recipe").GetString()=="gpu"
        && Selection(row).Select(x => (x.IngredientId,x.VariantId)).SequenceEqual(
        new (string,string?)[] { ("cooler","long"),("badge",null) });

    // Compare emitted bytes after independent PNG decode to the established, art-only generator.
    // Manifest digests and comparing one native writer to another are not reference renders.
    internal static void AssertActualAppearance(GeneratedAsset ordinary, JsonElement native, string nativeDir)
    {
        Assert.Equal(ordinary.SetNumber,native.GetProperty("setNumber").GetInt32());
        Assert.Equal(ordinary.RecipeId,native.GetProperty("recipe").GetString());
        Assert.Equal(ordinary.Dna,native.GetProperty("dna").GetString());
        var recorded=Selection(native);
        Assert.Equal(ordinary.Traits.Count + ordinary.AbsentLayers.Count,recorded.Length);
        foreach(var picked in ordinary.Traits)
            Assert.Single(recorded,l=>l.IngredientId==picked.IngredientId && l.VariantId==picked.VariantId);
        foreach(var absent in ordinary.AbsentLayers)
            Assert.Single(recorded,l=>l.IngredientId==absent.IngredientId && l.VariantId is null);
        var png=Assert.Single(native.GetProperty("resources").EnumerateArray(),
            r=>r.GetProperty("path").GetString()!.EndsWith(".png",StringComparison.OrdinalIgnoreCase));
        string path=Path.Combine(nativeDir,png.GetProperty("path").GetString()!);
        Assert.Equal(Digest(path),png.GetProperty("sha256").GetString());
        AssertPixels(ordinary.Image,path);
    }

    internal static void AssertPixels(Image<Rgba32> expectedImage,string path)
    {
        using var decoded=Image.Load<Rgba32>(path);
        Assert.Equal(expectedImage.Size,decoded.Size);
        var expected=new Rgba32[decoded.Width*decoded.Height];
        var actual=new Rgba32[expected.Length];
        expectedImage.CopyPixelDataTo(expected);
        decoded.CopyPixelDataTo(actual);
        Assert.Equal(expected,actual);
    }

    internal static string WriteOrdinaryWorkingSet(Wave3SliceHarness h,string name)
    {
        using var stripped=Hardware(rich:false);
        string archive=h.PathTo(name+".cbk");
        CookBookArchive.Write(archive,stripped.Manifest,stripped.Recipes);
        string dir=h.PathTo(name);
        SetWriter.CookCurrent(archive,Options(4),dir);
        return dir;
    }

    internal sealed class Callback(Action<WriteProgress> run) : IProgress<WriteProgress>
    { public void Report(WriteProgress p) => run(p); }
}
