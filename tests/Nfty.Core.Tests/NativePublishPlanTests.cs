using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

internal sealed class NativePublishFixture : IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("nfty-publish-test-");
    internal string PathOf(string name)=>Path.Combine(root.FullName,name);
    internal string Source=>PathOf("cook");
    internal string Book=>PathOf("source.cbk");
    internal static string Frozen(string name)
    {
        var dir=new DirectoryInfo(AppContext.BaseDirectory);
        while(dir is not null&&!File.Exists(Path.Combine(dir.FullName,"nfty.sln")))dir=dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName,"tests/contracts/rich-items-v1",name));
    }
    internal NativePublishFixture(IAssetModeler? modeler=null,int size=4,bool checkerboard=false)
    {
        using var doc=JsonDocument.Parse(Frozen("hardware.authored.json"));
        ItemMetadataBlock B(string k)=>doc.RootElement.GetProperty(k).Deserialize<ItemMetadataBlock>(Json.Options)!;
        Image<Rgba32> Pixels()
        {
            var image=new Image<Rgba32>(size,size,new Rgba32(18,222,99,255));
            if(checkerboard)for(int y=0;y<size;y++)for(int x=0;x<size;x++)
                if((x+y)%2!=0)image[x,y]=new Rgba32(0,0,0,0);
            return image;
        }
        LoadedIngredient Layer(string id,string name,Variant[] variants)=>new()
        {
            Manifest=new IngredientManifest(id,name,LayerKind.Custom,null,variants){ItemMetadata=B(id)},
            VariantImages=variants.ToDictionary(v=>v.Id,_=>Pixels())
        };
        using var original=new LoadedCookBook{
            Manifest=new CookBookManifest("pc","PC",new(size,size),new("Clockout","Modular PC parts","PC"),new Dictionary<string,double>{{"gpu",1}}){ItemMetadata=B("book")},
            Recipes=[new LoadedRecipe{Manifest=new RecipeManifest("gpu","GPU",["cooler","badge"],[],
                AbsentPercent:new Dictionary<string,double>{{"badge",100}}){ItemMetadata=B("gpu")},
                Ingredients=[Layer("cooler","Cooler",[new Variant("long","Long",1){ItemMetadata=B("long")}]),Layer("badge","Badge",[new("on","On",1)])]}]};
        CookBookArchive.WriteForNativeItems(Book,original);
        using var real=CookBookArchive.ReadForNativeItems(Book);
        SetWriter.CookNative(real,new GenerateOptions(2,"public-fixture",EnforceUniqueDna:false),Source,"exports-A",models:modeler);
    }
    internal NativePublishRequest R(string dest,PublicTarget target=PublicTarget.OpenSea)=>
        new(NativePackage.Marketplace,new(target),PathOf(dest));
    public void Dispose()=>root.Delete(true);
}

public class NativePublishPlanTests
{
    [Fact]
    public async Task Approval_is_stable_for_equivalent_trait_filters_in_different_orders()
    {
        using var fixture = new NativePublishFixture();
        var request = fixture.R("filtered");
        Task<NativePublishPlan> Plan(params string[] names) => SetExporter.PlanNativeAsync(fixture.Source,
            request with { Profile = request.Profile with { IncludeTraits = names.ToHashSet(StringComparer.Ordinal) } });
        var a = await Plan("Type", "Tier", "VRAM (GB)");
        var b = await Plan("VRAM (GB)", "Tier", "Type");
        Assert.Equal(a.DisclosureDigest, b.DisclosureDigest);
        var narrower = await Plan("Type", "Tier");
        Assert.NotEqual(a.DisclosureDigest, narrower.DisclosureDigest);
    }

    [Fact]
    public async Task Native_folder_zip_and_single_reopened_item_use_typed_values_never_a_public_sibling()
    {
        using var e=new NativePublishFixture();Directory.CreateDirectory(Path.Combine(e.Source,"metadata"));
        File.WriteAllText(Path.Combine(e.Source,"metadata/0001.json"),"STALE_PRIVATE");
        var p=await SetExporter.PlanNativeAsync(e.Source,e.R("public"));
        Assert.Equal(["collection.json","images/0001.png","images/0002.png","metadata/0001.json","metadata/0002.json"],p.Entries.Select(x=>x.Name));
        var token=JsonDocument.Parse(p.ReadEntry("metadata/0001.json")).RootElement;
        using var golden=JsonDocument.Parse(NativePublishFixture.Frozen("opensea.expected.json"));
        Assert.True(JsonElement.DeepEquals(golden.RootElement.GetProperty("attributes"),token.GetProperty("attributes")));
        Assert.Equal(8,token.GetProperty("attributes")[4].GetProperty("value").GetInt32());
        Assert.False(token.TryGetProperty("animation_url",out _));
        var data=token.GetRawText();
        foreach(var forbidden in new[]{"setId","dna","lengthMm","dropRates","PRIVATE","generation","observed","componentDigest","seed","rarityPct"})Assert.DoesNotContain(forbidden,data);
        File.WriteAllText(Path.Combine(e.Source,"source.cbk"),"STALE invalid book bytes. Never decode or attach.");
        ZipFile.CreateFromDirectory(e.Source,e.PathOf("packed.set"));
        var z=await SetExporter.PlanNativeAsync(e.PathOf("packed.set"),e.R("packed-output") with {Packed=true});
        Assert.Equal(p.Entries,z.Entries);Assert.Contains("never opened",z.RecoveryPolicy);
        File.Delete(e.Book);
        var one=await SetExporter.PlanNativeAsync(Path.Combine(e.Source,"nfty","0001.json"),e.R("single"));
        Assert.Equal(p.ReadEntry("metadata/0001.json"),one.ReadEntry("metadata/0001.json"));Assert.Equal(p.ReadEntry("metadata/0001.json"),z.ReadEntry("metadata/0001.json"));
        await Assert.ThrowsAsync<InvalidDataException>(async()=>await SetExporter.WriteNativeAsync(p,z.Approve(z.DisclosureDigest)));
        var modified=p.ReadEntry("metadata/0001.json");modified[0]=0;
        var output=await SetExporter.WriteNativeAsync(p,p.Approve(p.DisclosureDigest));
        Assert.Equal(p.ReadEntry("metadata/0001.json"),File.ReadAllBytes(Path.Combine(output,"metadata/0001.json")));
        using var open=MarketplaceBundle.Read(output);
        Assert.Equal(8,open.Items[0].TypedToken!.GetTraits()[4].Value.Number);
        var zip=await SetExporter.WriteNativeAsync(z,z.Approve(z.DisclosureDigest));
        using var archive=ZipFile.OpenRead(zip);Assert.Equal(z.Entries.Count,archive.Entries.Count);
        Assert.DoesNotContain(archive.Entries,x=>x.FullName.StartsWith("nfty/",StringComparison.Ordinal));
    }

    [Fact]
    public async Task Windows_case_alias_of_manifest_dispatches_as_a_working_set()
    {
        if(!OperatingSystem.IsWindows())return;
        using var e=new NativePublishFixture();
        var standard=await SetExporter.PlanNativeAsync(e.Source,e.R("normal"));
        var uppercase=await SetExporter.PlanNativeAsync(Path.Combine(e.Source,"SET.JSON"),e.R("uppercase"));
        Assert.Equal(standard.Entries,uppercase.Entries);
        Assert.Equal(standard.Count,uppercase.Count);
    }

    [Fact]
    public void Bad_UTF8_bundle_detection_returns_false_for_folder_and_zip()
    {
        using var e=new NativePublishFixture();
        string folder=e.PathOf("bad");Directory.CreateDirectory(Path.Combine(folder,"metadata"));
        File.WriteAllBytes(Path.Combine(folder,"metadata/0001.json"),[0xff,0xfe,0x80]);
        string zip=e.PathOf("bad.zip");ZipFile.CreateFromDirectory(folder,zip);
        Assert.False(MarketplaceBundle.IsBundle(folder));
        Assert.False(MarketplaceBundle.IsBundle(zip));
        Assert.Throws<CorruptSetException>(()=>MarketplaceBundle.Read(zip));
    }

    [Theory]
    [InlineData("metadata/garbage.txt")]
    [InlineData("metadata/nested/0001.json")]
    [InlineData("stats.json")]
    [InlineData("set-index.txt")]
    public async Task Unknown_packed_members_are_not_native_recovery_siblings(string member)
    {
        using var e=new NativePublishFixture();
        string zip=e.PathOf("bad.set");ZipFile.CreateFromDirectory(e.Source,zip);
        using(var z=ZipFile.Open(zip,ZipArchiveMode.Update)){using var s=z.CreateEntry(member).Open();s.WriteByte(1);}
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(zip,e.R("out")));
        Assert.False(Directory.Exists(e.PathOf("out")));
    }

    [Theory]
    [InlineData(NativePreset.Images)]
    [InlineData(NativePreset.Models)]
    [InlineData(NativePreset.Sheet)]
    public async Task Visual_presets_expose_only_promised_files(NativePreset kind)
    {
        using var e=new NativePublishFixture(new RealPublisherModel(Nfty.Model.ModelFormat.Glb));
        var (preset,entries)=kind switch
        {
            NativePreset.Images=>(NativePackage.ImagesOnly,new[]{"images/0001.png","images/0002.png"}),
            NativePreset.Models=>(NativePackage.ModelsOnly,new[]{"models/0001.glb","models/0002.glb"}),
            _=>(NativePackage.SpriteSheet,new[]{"spritesheet.png"})
        };
        var p=await SetExporter.PlanNativeAsync(e.Source,e.R("visual") with {Package=preset});
        Assert.Equal(entries,p.Entries.Select(x=>x.Name)); Assert.Contains("not a reimportable",p.Summary);
        if(kind!=NativePreset.Models)
        {
            using var decoded=Nfty.Core.Imaging.ImageFormats.Load(p.ReadEntry(entries[0]));
            Assert.True(decoded.Width*decoded.Height >= (kind==NativePreset.Sheet ? 32 : 16));
            Assert.Equal(new Rgba32(18,222,99,255),decoded[0,0]);
        }
    }
    public enum NativePreset {Images, Models, Sheet}
    [Fact]
    public async Task Collection_discloses_only_requested_cover_and_contract_fields()
    {
        using var e=new NativePublishFixture();
        var req=e.R("local") with {CollectionImageNumber=2,CollectionExternalLink="https://example.org/collection",RoyaltyPercent=2.5,
            FeeRecipient="0x1111111111111111111111111111111111111111"};
        var plan=await SetExporter.PlanNativeAsync(e.Source,req);
        using var json=JsonDocument.Parse(plan.ReadEntry("collection.json"));
        Assert.Equal("images/0002.png",json.RootElement.GetProperty("image").GetString());
        Assert.Equal("https://example.org/collection",json.RootElement.GetProperty("external_link").GetString());
        Assert.Equal(250,json.RootElement.GetProperty("seller_fee_basis_points").GetInt32());
        Assert.Equal(req.FeeRecipient,json.RootElement.GetProperty("fee_recipient").GetString());
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(e.Source,req with {CollectionImageNumber=25}));
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(e.Source,req with {IncludeCollection=false}));
        var off=await SetExporter.PlanNativeAsync(e.Source,e.R("without") with {IncludeCollection=false});
        Assert.DoesNotContain(off.Entries,e=>e.Name=="collection.json");
    }

    [Theory]
    [InlineData(PublicTarget.Erc721)]
    [InlineData(PublicTarget.Erc721OpenSea)]
    [InlineData(PublicTarget.Erc1155)]
    public async Task Export_target_names_and_minimality_match_selected_profile(PublicTarget target)
    {
        using var e=new NativePublishFixture();
        var opt=e.R("public",target) with {Profile=new(target){Files=new("token-id",0),Erc1155Properties=target==PublicTarget.Erc1155}};
        var p=await SetExporter.PlanNativeAsync(e.Source,opt);
        string path=target==PublicTarget.Erc1155?"metadata/"+new string('0',64)+".json":opt.Profile.Address(1).MetadataEntry;
        var json=JsonDocument.Parse(p.ReadEntry(path)).RootElement;
        Assert.Equal("Clockout #0",json.GetProperty("name").GetString());
        if(target==PublicTarget.Erc721) Assert.Equal(["name","description","image"],json.EnumerateObject().Select(p=>p.Name));
        if(target==PublicTarget.Erc1155)Assert.Equal(8,json.GetProperty("properties").GetProperty("VRAM (GB)").GetInt32());
    }

    [Fact]
    public async Task Private_presets_require_explicit_matching_source_and_keep_each_media_link_for_one_definition()
    {
        using var e=new NativePublishFixture();
        var game=await SetExporter.PlanNativeAsync(e.Source,e.R("game") with {Package=NativePackage.GamePack});
        using var index=JsonDocument.Parse(game.ReadEntry("game-index.json"));
        Assert.Single(index.RootElement.GetProperty("definitions").EnumerateArray());Assert.Equal(2,index.RootElement.GetProperty("items").GetArrayLength());
        var full=e.R("project") with {Package=NativePackage.FullProject,CookBookPath=e.Book};
        var trusted=await SetExporter.PlanNativeAsync(e.Source,full);
        Assert.Equal(File.ReadAllBytes(e.Book),trusted.ReadEntry("source.cbk"));Assert.Contains(trusted.Entries,e=>e.Name=="set.json");
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(e.Source,e.R("bad") with{CookBookPath=e.Book}));
        File.AppendAllText(e.Book,"changed");await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(e.Source,full));
        Assert.False(File.Exists(full.Destination));Assert.False(Directory.Exists(full.Destination));
    }
}
