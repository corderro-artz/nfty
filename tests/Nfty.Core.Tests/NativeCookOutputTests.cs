using System.Text;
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

public sealed class NativeCookOutputTests(Xunit.ITestOutputHelper output)
{
    private sealed class Scratch : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("nfty-d-cook-").FullName;
        internal string At(string name) => Path.Combine(Root,name);
        public void Dispose() => Directory.Delete(Root,true);
    }
    private sealed class ActionProgress(Action<WriteProgress> act) : IProgress<WriteProgress>
    { public void Report(WriteProgress value) => act(value); }

    private static LoadedCookBook Fixture(string name) => CookBookArchive.Read(Path.Combine(AppContext.BaseDirectory,"fixtures","v4",name+".cbk"));
    private static LoadedCookBook TestHardware()
    {
        var directory=new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName,"nfty.sln"))) directory=directory.Parent;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory!.FullName,"tests/contracts/rich-items-v1/hardware.authored.json")));
        ItemMetadataBlock Block(string key) => doc.RootElement.GetProperty(key).Deserialize<ItemMetadataBlock>(Json.Options)!;
        LoadedIngredient Ing(string id,string name,ItemMetadataBlock? b, params Variant[] vs) => new()
        {
            Manifest = new IngredientManifest(id,name,LayerKind.Custom,null,vs){ItemMetadata=b},
            VariantImages = vs.ToDictionary(v=>v.Id,v=>new Image<Rgba32>(64,32,new Rgba32(131,96,132)),StringComparer.Ordinal)
        };
        var gpu=new LoadedRecipe
        {
            Manifest=new RecipeManifest("gpu","GPU",["cooler","badge"],[],AbsentPercent:new Dictionary<string,double>{{"badge",50}},Canvas:new(64,32)){ItemMetadata=Block("gpu")},
            Ingredients=[Ing("cooler","Cooler",Block("cooler"),new("short","Short",1),new Variant("long","Long",1){ItemMetadata=Block("long")}),
                Ing("badge","Badge",Block("badge"),new Variant("on","On",1))]
        };
        var cs=new LoadedRecipe {Manifest=new RecipeManifest("case","Case",["shell"],[],Canvas:new(64,64)), Ingredients=[
            new LoadedIngredient {Manifest=new IngredientManifest("shell","Shell",LayerKind.Custom,null,[new("base","Base",1)]),
                VariantImages=new Dictionary<string,Image<Rgba32>> {["base"]=new(64,64,new Rgba32(0,128,0))} }] };
        // Isolated fixture substitutes *only* the authenticated archive opener; separate combined
        // E2E uses the real F reader. Product resolver, roll, writer, reader, projection all run.
        return SelectionValidator.RegisterArchive(new LoadedCookBook {
            Manifest=new CookBookManifest("fixture","Fixture",new(32,32),new("Clock-Out","Collector parts","CK"),
                new Dictionary<string,double>{{"gpu",1},{"case",3}}) { ItemMetadata=Block("book") },
            Recipes=[gpu,cs],SourceSha256=new string('a',64) });
    }

    [Theory]
    [InlineData("Mixed")]
    [InlineData("VaporPets")]
    public async Task Real_saved_art_uses_same_native_schema_and_keeps_original_seeded_pixels(string fixture)
    {
        using var t=new Scratch(); using var b=Fixture(fixture);
        var options=new GenerateOptions(5,"native-art-parity",EnforceUniqueDna:false);
        using var reference=Generator.Generate(b,options);
        SetWriter.CookNative(b,options,t.At("sync"),"set-A");
        await SetWriter.CookNativeAsync(b,options,t.At("async"),"set-A");
        var records=await SetReader.ReadNativeAsync(t.At("async"));
        Assert.Equal(reference.Assets.Select(a=>a.Dna),records.Select(m=>m.Dna));
        Assert.False(Directory.Exists(t.At("async/metadata")));
        for (int i=0;i<records.Count;i++)
        {
            var m=records[i]; var a=reference.Assets[i];
            var entry=$"nfty/{SetLayout.Stem(i+1)}.json";
            Assert.Equal(File.ReadAllBytes(t.At("sync/"+entry)),File.ReadAllBytes(t.At("async/"+entry)));
            Assert.Empty(m.Item!.Components); Assert.Null(m.Item.Key);
            Assert.Equal(new Dimensions(a.Image.Width,a.Image.Height),m.Canvas);
            using var real=Image.Load<Rgba32>(t.At("async/"+m.Resources![0].Path));
            var p=new Rgba32[a.Image.Width*a.Image.Height]; var actual=new Rgba32[p.Length];
            a.Image.CopyPixelDataTo(p); real.CopyPixelDataTo(actual); Assert.Equal(p,actual);
            Assert.Equal(5,m.DropRates!.Observed.SetSize);
        }
        Assert.Throws<CorruptSetException>(()=>SetReader.Read(t.At("sync")));
        Assert.Equal(reference.Assets.Select(a=>a.Dna),SetReader.SummarizeCurrent(t.At("sync")).Dnas);
        Assert.Throws<IOException>(()=>SetWriter.CookNative(b,options,t.At("sync"),"set-A"));
    }

    [Fact]
    public void Cooked_hardware_stands_alone_without_public_or_book_lookup_and_projects_numeric_eight()
    {
        using var t=new Scratch(); using var b=TestHardware();
        var key=new DefinitionKey("clockout:gpu",1,"e56b6225f6a5e71b9863bdaafe718481d8066798c9108eeaaa661525b8866342");
        var rate=new GameDropRate("demo:parts",1,"standard",1,true,"none","pinnedDefinition","exact",0.05m);
        var external=new GameRateManifest(1,"fraction",[key],[new(key,rate)],[]).Bind([key]);
        SetWriter.CookNative(b,new(64,"d-fixed-seed",EnforceUniqueDna:false),t.At("native"),"source:clock",external);
        var all=SetReader.ReadNative(t.At("native"));
        var gpu=all.First(m=>m.Recipe=="gpu" && m.Selection![0].VariantId=="long" && m.Selection[1].VariantId is null);
        Assert.Equal("e56b6225f6a5e71b9863bdaafe718481d8066798c9108eeaaa661525b8866342",gpu.Item!.Key!.ComponentDigest);
        var outPath=t.At("solo.json"); File.Copy(t.At("native/nfty/"+SetLayout.Stem(gpu.SetNumber)+".json"),outPath);
        var single=SetReader.ReadNativeItem(outPath);
        Assert.Equal(0.0625,single.DropRates!.Generation.Probability);
        Assert.Equal(0.05m,Assert.Single(single.DropRates.Game).Probability);
        output.WriteLine($"logical={single.SetNumber}; generation={single.DropRates.Generation.Probability:R}; observed={single.DropRates.Observed.Count}/{single.DropRates.Observed.SetSize}; game={single.DropRates.Game[0].Probability}; PNG={single.Resources![0].Sha256}");
        Assert.Equal(all.Count(m=>m.Recipe=="gpu" && m.Selection![0].VariantId=="long" && m.Selection[1].VariantId is null),single.DropRates.Observed.Count);
        var publicJson=Encoding.UTF8.GetString(SetReader.ProjectNative(single,new(PublicTarget.OpenSea)).Token.ToUtf8());
        Assert.DoesNotContain("dropRates",publicJson,StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_",publicJson,StringComparison.Ordinal);
        using var parsed=JsonDocument.Parse(publicJson);
        var rows=parsed.RootElement.GetProperty("attributes").EnumerateArray().ToArray();
        Assert.Equal(["Type","Cooler","Badge","Tier","VRAM (GB)"],rows.Select(j=>j.GetProperty("trait_type").GetString()));
        Assert.Equal(8,rows[^1].GetProperty("value").GetInt32());
        Assert.Equal(2,all.Select(m=>m.Canvas).Distinct().Count());
    }

    [Theory]
    [InlineData(false,false)] [InlineData(false,true)] [InlineData(true,false)] [InlineData(true,true)]
    public async Task Check_all_staged_media_before_promotion(bool asynchronous,bool replace)
    {
        using var t=new Scratch(); using var b=Fixture("Mixed"); string dest=t.At("fresh");
        var opts=new GenerateOptions(2,"stage-verify",EnforceUniqueDna:false);
        bool touched=false;
        var probe=new ActionProgress(p=>{
            if(p.Completed!=1) return;
            string f=Path.Combine(Assert.Single(Directory.EnumerateDirectories(t.Root)),"images","0001.png");
            Assert.False(Directory.Exists(dest)); Assert.True(File.Exists(f));
            if(replace) File.WriteAllBytes(f,[42]); else File.Delete(f);
            touched=true;
        });
        var err=await Record.ExceptionAsync(async()=>{
            if(asynchronous) await SetWriter.CookNativeAsync(b,opts,dest,"test",progress:probe);
            else SetWriter.CookNative(b,opts,dest,"test",progress:probe);
        });
        Assert.True(touched); Assert.True(err is IOException or InvalidDataException); Assert.Empty(Directory.EnumerateFileSystemEntries(t.Root));
    }

    [Fact]
    public void Source_gate_precedes_pixel_validation_for_an_unregistered_broken_graph()
    {
        using var t=new Scratch(); using var b=Fixture("Mixed");
        var r=b.Recipes.First(x=>x.Ingredients.Count>0);
        var i=new LoadedIngredient {Manifest=r.Ingredients[0].Manifest, VariantImages=new Dictionary<string,Image<Rgba32>>()};
        var dirty=new LoadedCookBook {Manifest=b.Manifest,SourceSha256=b.SourceSha256,Recipes=[new LoadedRecipe {Manifest=r.Manifest,Ingredients=[i]}]};
        var error=Assert.Throws<InvalidDataException>(()=>SetWriter.CookNative(dirty,new(1,"s"),t.At("out"),"x"));
        Assert.Equal("Native cook requires a verified saved archive snapshot.",error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(t.Root));
    }

    [Fact]
    public void Seed_and_other_wire_labels_roundtrip_or_refuse_without_loss()
    {
        using var t=new Scratch(); using var b=Fixture("Mixed");
        string bad="seed"+(char)0xd800;
        Assert.Throws<InvalidDataException>(()=>SetWriter.CookNative(b,new(1,bad),t.At("out"),"x"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(t.Root));
        string good="seed\U0001F4BE";
        SetWriter.CookNative(b,new(1,good),t.At("out"),"x");
        var m=Assert.Single(SetReader.ReadNative(t.At("out"))); Assert.Equal(good,m.Seed);
        Assert.Throws<InvalidDataException>(()=>NativeItemCodec.Encode(m with {Description=bad}));
        Assert.Throws<InvalidDataException>(()=>NativeItemCodec.Encode(m with {VisualTraits=[new("Layer",bad)]}));
        var facts=new ResolvedItemComponents(new Dictionary<string,ResolvedComponent> { ["x:y"]=new(1,new MetadataValue.Text(bad)) },
            new Dictionary<string,ComponentSchema>(),[],null);
        Assert.Throws<InvalidDataException>(()=>NativeItemCodec.Encode(m with {Item=facts}));
    }

    [Fact]
    public void One_item_keeps_the_original_denominator_and_rejects_impossible_position()
    {
        using var t=new Scratch(); using var b=Fixture("Mixed");
        SetWriter.CookNative(b,new(3,"stat",EnforceUniqueDna:false),t.At("out"),"test");
        var path=t.At("out/nfty/0003.json"); var m=SetReader.ReadNativeItem(path);
        Assert.Equal(3,m.DropRates!.Observed.SetSize);
        var altered=m with {DropRates=m.DropRates with {Observed=new(m.SetId!,1,1)}};
        File.WriteAllBytes(t.At("bad.json"),NativeItemCodec.Encode(altered));
        Assert.Throws<InvalidDataException>(()=>SetReader.ReadNativeItem(t.At("bad.json")));
    }

    [Fact]
    public void Post_prepare_allocation_for_a_forced_recipe_does_not_scale_with_unrelated_shelved_recipes()
    {
        using var src=TestHardware(); var copy=src.Recipe("case"); var opts=new GenerateOptions(18,"allocation",RecipeId:"gpu",EnforceUniqueDna:false);
        long Measure(int n)
        {
            var extra=Enumerable.Range(0,n).Select(j=>new LoadedRecipe {Manifest=copy.Manifest with {Id="shelved"+j},Ingredients=copy.Ingredients}).ToArray();
            var weights=src.Manifest.RecipeWeights.ToDictionary(); foreach(var r in extra) weights.Add(r.Manifest.Id,0);
            var b=SelectionValidator.RegisterArchive(new LoadedCookBook{Manifest=src.Manifest with {RecipeWeights=weights},
                Recipes=[..src.Recipes,..extra],SourceSha256=src.SourceSha256});
            using var en=Generator.GenerateNativeStreaming(b,opts).GetEnumerator();
            Assert.True(en.MoveNext()); en.Current.Dispose(); // preparation/lookup is intentionally outside measurement
            long before=GC.GetAllocatedBytesForCurrentThread();
            for(int j=0;j<16;j++) { if(!en.MoveNext()) throw new InvalidOperationException(); en.Current.Dispose(); }
            return (GC.GetAllocatedBytesForCurrentThread()-before)/16;
        }
        _=Measure(0); long slim=Measure(0), wide=Measure(200);
        output.WriteLine($"post-prepare bytes/asset: base {slim}; +200 recipes {wide}");
        Assert.True(wide<=slim+8192,$"Per-asset growth {wide-slim} bytes");
    }

    [Fact]
    public void Wire_limits_accept_exact_bytes_and_refuse_one_more_before_manifest_creation()
    {
        using var t=new Scratch();
        static T Sized<T>(int limit,int excess,Func<string[],T> make)
        {
            int One(int count)=>JsonSerializer.SerializeToUtf8Bytes(make(Enumerable.Repeat("",count).ToArray()),Json.Options).Length;
            int first=One(1), extra=One(2)-first, copies=(limit-first)/(3000+extra);
            var rows=Enumerable.Repeat(new string('x',3000),copies).Append(new string('x',limit-first-copies*(3000+extra)+excess)).ToArray();
            return make(rows);
        }
        NftyMetadata Record(string[] text)=>new(1,"r","d","s",[],[],text);
        SetManifest Header(string[] text)=>new("s",1,"s",null,"v",[],text.Select(s=>new RarityAttribute("T",s,1)).ToArray());
        Assert.Equal(NativeItemCodec.MaxBytes,NativeItemCodec.Encode(Sized(NativeItemCodec.MaxBytes,0,Record)).Length);
        Assert.Throws<InvalidDataException>(()=>NativeItemCodec.Encode(Sized(NativeItemCodec.MaxBytes,1,Record)));
        NativeItemCodec.WriteManifest(Sized(NativeSetContract.MaxManifestBytes,0,Header),t.At("exact.json"),default);
        Assert.Equal(NativeSetContract.MaxManifestBytes,new FileInfo(t.At("exact.json")).Length);
        Assert.Throws<InvalidDataException>(()=>NativeItemCodec.WriteManifest(Sized(NativeSetContract.MaxManifestBytes,1,Header),t.At("over.json"),default));
        Assert.False(File.Exists(t.At("over.json")));
    }

    [Fact]
    public void Restricted_header_reader_preserves_ownership_and_uses_the_callers_position()
    {
        using var image=new Image<Rgba32>(4,7);
        using var stream=new MemoryStream();
        stream.WriteByte(99);
        image.SaveAsPng(stream);
        stream.Position=1;
        var info=Imaging.ImageFormats.Identify(stream);
        Assert.Equal((4,7),(info.Width,info.Height));
        Assert.True(stream.CanRead);
        stream.Position=0;
        Assert.Throws<SixLabors.ImageSharp.UnknownImageFormatException>(()=>Imaging.ImageFormats.Identify(stream));
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void Cancel_between_assets_or_throw_before_publication_leaves_no_partial_output()
    {
        using var t=new Scratch(); using var b=Fixture("Mixed"); using var cts=new CancellationTokenSource();
        var opts=new GenerateOptions(4,"cancel",EnforceUniqueDna:false);
        Assert.ThrowsAny<OperationCanceledException>(()=>SetWriter.CookNative(b,opts,t.At("fresh"),"A",progress:new ActionProgress(_=>cts.Cancel()),ct:cts.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(t.Root));
        Assert.Throws<IOException>(()=>SetWriter.CookNative(b,opts,t.At("fresh"),"A",progress:new ActionProgress(_=>throw new IOException("Injected failure"))));
        Assert.Empty(Directory.EnumerateFileSystemEntries(t.Root));
    }

    [Fact]
    public void Refuse_changed_record_media_and_dirty_book_before_surfacing_success()
    {
        using var t=new Scratch(); using var b=Fixture("Mixed");
        var opts=new GenerateOptions(2,"tamper",EnforceUniqueDna:false);
        var dirty=Editing.CookBookEdits.EditIdentity(b,"dirty",b.Manifest.Collection,null);
        Assert.Equal("Native cook requires a verified saved archive snapshot.",
            Assert.Throws<InvalidDataException>(()=>SetWriter.CookNative(dirty,opts,t.At("new"),"A")).Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(t.Root));
        SetWriter.CookNative(b,opts,t.At("new"),"A");
        var path=t.At("new/nfty/0001.json"); var json=JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        json["unexpected"]="value"; File.WriteAllText(t.At("bad.json"),json.ToJsonString());
        Assert.Throws<InvalidDataException>(()=>SetReader.ReadNativeItem(t.At("bad.json")));
        File.WriteAllBytes(t.At("new/images/0001.png"),[0]);
        Assert.Throws<InvalidDataException>(()=>SetReader.ReadNative(t.At("new")));
    }
}
