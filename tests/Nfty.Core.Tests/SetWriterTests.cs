using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public class SetWriterTests
{
    private sealed class Rig:IDisposable
    {
        internal readonly Wave3SliceHarness H=new();
        internal string Source=>Wave3SliceHarness.RepoFile("tests","fixtures","v4","VaporPets.cbk");
        internal string Dir=>H.PathTo("working");
        internal string Grown=>H.PathTo("extended");
        internal string Archive=>H.PathTo("chosen.set");
        internal static GenerateOptions Options(int n,string seed)=>new(n,seed,EnforceUniqueDna:false);
        internal SetManifest Cook(int n=1)=>SetWriter.CookCurrent(Source,Options(n,"seed-1"),Dir);
        internal SetManifest Extend(int n=1)=>SetWriter.ExtendCurrent(Source,Dir,Grown,Options(n,"seed-2"));
        internal void Pack()=>SetWriter.PackCurrent(Dir,Archive);
        public void Dispose()=>H.Dispose();
    }

    [Fact]
    public void Set_json_records_the_exact_source_cookbook_hash()
    {
        using var r=new Rig();
        var m=r.Cook();
        Assert.Equal(Wave3SliceHarness.Digest(r.Source),m.CookbookSha256);
        using var json=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(r.Dir,"set.json")));
        Assert.Equal(m.CookbookSha256,json.RootElement.GetProperty("cookbookSha256").GetString());
    }
    [Fact]
    public void No_working_record_or_invented_pin_for_an_unsaved_cookbook()
    {
        using var r=new Rig();
        Assert.Throws<FileNotFoundException>(()=>SetWriter.CookCurrent(r.H.PathTo("never-saved.cbk"),Rig.Options(1,"seed"),r.Dir));
        Assert.False(Directory.Exists(r.Dir));
        using var book=CultureBook();
        Assert.Throws<InvalidDataException>(()=>SetWriter.CookNative(book,Rig.Options(1,"seed"),r.Dir,"culture"));
        Assert.False(Directory.Exists(r.Dir));
    }

    private static LoadedCookBook CultureBook()
    {
        LoadedRecipe Recipe(string id,string name)
        {
            LoadedIngredient Layer(string key,string label)=>new(){
                Manifest=new IngredientManifest(key,label,LayerKind.Custom,null,[new Variant("v",label,1)]),
                VariantImages=new Dictionary<string,Image<Rgba32>>{["v"]=new(2,2,new Rgba32(32,64,97,255))}};
            return new(){Manifest=new RecipeManifest(id,name,["z","a"],[]),
                Ingredients=[Layer("z","zebra"),Layer("a","änd")]};
        }
        return new(){Manifest=new CookBookManifest("cb","Mixed",new(2,2),new("Mixed","d","MX"),
            new Dictionary<string,double>{["zebra"]=1,["other"]=1}),Recipes=[Recipe("zebra","Zebra"),Recipe("other","Änd")]};
    }
    [Fact]
    public void Set_json_is_byte_identical_across_cultures_with_collation_sensitive_trait_names()
    {
        using var r=new Rig(); using var book=CultureBook();
        string path=CurrentSetFixture.Save(book,r.H.PathTo("mixed.cbk"));
        byte[] Under(string culture)
        {
            var original=CultureInfo.CurrentCulture;
            try { CultureInfo.CurrentCulture=new(culture);
                string dir=r.H.PathTo(culture);
                var m=SetWriter.CookCurrent(path,Rig.Options(12,"both"),dir);
                Assert.Contains(m.Rarity,row=>row.Trait_type=="zebra"); Assert.Contains(m.Rarity,row=>row.Trait_type=="änd");
                return File.ReadAllBytes(Path.Combine(dir,"set.json"));
            } finally { CultureInfo.CurrentCulture=original; }
        }
        Assert.Equal(Under("en-US"),Under("sv-SE"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extending_needs_no_public_sibling_and_never_consults_a_stale_one(bool asynchronous)
    {
        using var r=new Rig(); r.Cook();
        Assert.False(Directory.Exists(Path.Combine(r.Dir,"metadata")));
        if(asynchronous) { Directory.CreateDirectory(Path.Combine(r.Dir,"metadata")); File.WriteAllText(Path.Combine(r.Dir,"metadata","0001.json"),"not a public input"); }
        var m=asynchronous ? await SetWriter.ExtendCurrentAsync(r.Source,r.Dir,r.Grown,Rig.Options(1,"seed-2")) : r.Extend();
        Assert.Equal(2,m.Count); Assert.False(Directory.Exists(Path.Combine(r.Grown,"metadata")));
    }

    [Fact]
    public void Writes_images_and_one_native_record_per_asset()
    {
        using var r=new Rig(); r.Cook(2);
        foreach(string group in new[]{"images","nfty"}) Assert.Equal(2,Directory.GetFiles(Path.Combine(r.Dir,group)).Length);
        Assert.True(File.Exists(Path.Combine(r.Dir,"set.json")));
        Assert.False(Directory.Exists(Path.Combine(r.Dir,"metadata")));
    }
    [Fact]
    public void Explicit_OpenSea_projection_is_standard_only_and_preserves_visual_traits()
    {
        using var r=new Rig(); r.Cook();
        using var b=CookBookArchive.ReadForNativeItems(r.Source);
        using var oracle=Generator.Generate(b,Rig.Options(1,"seed-1")); var expected=oracle.Assets[0];
        using var doc=JsonDocument.Parse(CurrentSetFixture.PublicToken(r.Dir,1)); var root=doc.RootElement;
        Assert.Equal(b.Manifest.Collection.Name+" #1",root.GetProperty("name").GetString());
        Assert.Equal(b.Manifest.Collection.Description,root.GetProperty("description").GetString());
        Assert.Equal("images/0001.png",root.GetProperty("image").GetString());
        var attrs=root.GetProperty("attributes"); Assert.Equal("Type",attrs[0].GetProperty("trait_type").GetString());
        Assert.Equal(expected.RecipeName,attrs[0].GetProperty("value").GetString());
        Assert.All(expected.Traits,t=>Assert.Contains(attrs.EnumerateArray(),a=>a.GetProperty("trait_type").GetString()==t.IngredientName && a.GetProperty("value").GetString()==t.VariantName));
        foreach(var extra in new[]{"setNumber","recipe","dna","seed","rarity","colorRolls","layers","selection","item","dropRates"})
            Assert.False(root.TryGetProperty(extra,out _));
    }

    [Fact]
    public void Native_private_record_retains_actual_DNA_recipe_seed_rarity_and_exact_rolled_colors_across_extension()
    {
        using var r=new Rig(); r.Cook(6); r.Extend(6);
        using var b=CookBookArchive.ReadForNativeItems(r.Source);
        using var first=Generator.Generate(b,Rig.Options(6,"seed-1"));
        using var next=Generator.Generate(b,Rig.Options(6,"seed-2"),startNumber:7);
        bool exactHue=false,exactSat=false,custom=false;
        foreach(var a in first.Assets.Concat(next.Assets))
        {
            using var doc=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(r.Grown,"nfty",SetLayout.Stem(a.SetNumber)+".json")));
            var row=doc.RootElement;
            Assert.Equal(a.SetNumber,row.GetProperty("setNumber").GetInt32()); Assert.Equal(a.Dna,row.GetProperty("dna").GetString());
            Assert.Equal(a.RecipeId,row.GetProperty("recipe").GetString()); Assert.Equal(a.SetNumber<=6?"seed-1":"seed-2",row.GetProperty("seed").GetString());
            Assert.NotEmpty(row.GetProperty("rarity").EnumerateArray());
            var layers=row.GetProperty("layers").EnumerateArray().ToList(); Assert.Equal(a.ColorRolls.Count,layers.Count);
            foreach(var c in a.ColorRolls)
            {
                var l=layers.Single(x=>x.GetProperty("layer").GetString()==c.LayerId);
                Assert.Equal(c.Kind.ToString().ToLowerInvariant(),l.GetProperty("kind").GetString());
                if(c.H is double h && c.S is double s)
                {
                    Assert.Equal(c.Model!.Value.ToString().ToLowerInvariant(),l.GetProperty("model").GetString());
                    Assert.Equal(h,l.GetProperty("exactH").GetDouble()); Assert.Equal(s,l.GetProperty("exactS").GetDouble());
                    Assert.Equal(Math.Round(h,1),l.GetProperty("h").GetDouble()); Assert.Equal(Math.Round(s,3),l.GetProperty("s").GetDouble());
                    exactHue|=h!=Math.Round(h,1); exactSat|=s!=Math.Round(s,3);
                } else { custom=true; Assert.False(l.TryGetProperty("exactH",out _)); Assert.False(l.TryGetProperty("exactS",out _)); }
            }
            Assert.DoesNotContain("exact",System.Text.Encoding.UTF8.GetString(CurrentSetFixture.PublicToken(r.Grown,a.SetNumber)),StringComparison.Ordinal);
        }
        Assert.True(custom && exactHue && exactSat);
    }

    [Fact]
    public void Summary_recovers_issued_DNAs_and_next_number()
    {
        using var r=new Rig(); r.Cook(); using var s=SetReader.ReadCurrent(r.Dir);
        var inventory=SetReader.SummarizeCurrent(r.Dir); Assert.Equal([s.Items[0].Dna],inventory.Dnas); Assert.Equal(2,inventory.NextNumber);
    }

    [Fact]
    public void Pack_writes_only_the_explicit_fresh_archive_and_does_not_clobber_or_nest()
    {
        using var r=new Rig(); r.Cook(); r.Pack();
        Assert.True(File.Exists(r.Archive)); Assert.False(File.Exists(Path.Combine(r.Dir,"working.set")));
        var digest=Wave3SliceHarness.Digest(r.Archive);
        Assert.ThrowsAny<Exception>(()=>r.Pack()); Assert.Equal(digest,Wave3SliceHarness.Digest(r.Archive));
        File.Copy(r.Archive,Path.Combine(r.Dir,"previous.set"));
        string second=r.H.PathTo("next.set"); SetWriter.PackCurrent(r.Dir,second); Assert.Equal(digest,Wave3SliceHarness.Digest(second));
        using var zip=ZipFile.OpenRead(second);
        Assert.DoesNotContain(zip.Entries,e=>e.FullName.EndsWith(".set",StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public void Packed_archive_has_only_the_manifest_and_verified_referenced_members_at_its_root()
    {
        using var r=new Rig(); r.Cook();
        File.Copy(r.Source,Path.Combine(r.Dir,"authors.cbk")); File.WriteAllText(Path.Combine(r.Dir,"notes.txt"),"private");
        var art=Directory.CreateDirectory(Path.Combine(r.Dir,"art")); File.WriteAllText(Path.Combine(art.FullName,"body.png"),"source only");
        r.Pack();
        using var zip=ZipFile.OpenRead(r.Archive);
        Assert.Equal(new[]{"images/0001.png","nfty/0001.json","set.json"},zip.Entries.Select(e=>e.FullName).Order(StringComparer.Ordinal));
        using var set=SetReader.ReadCurrent(r.Archive); Assert.Single(set.Items);
    }

    [Fact]
    public void Extend_preserves_prior_media_and_even_first_batch_rarity_uses_whole_collection()
    {
        using var r=new Rig();
        var i=new LoadedIngredient{Manifest=new IngredientManifest("bg","BG",LayerKind.Custom,null,
            new[]{"a","b","c","d"}.Select(v=>new Variant(v,v,1)).ToArray()),
            VariantImages=new[]{"a","b","c","d"}.ToDictionary(v=>v,v=>new Image<Rgba32>(2,2,new Rgba32((byte)v[0],12,21,255)))};
        using var book=new LoadedCookBook{Manifest=new CookBookManifest("cb","VP",new(2,2),new("VP","d","VP"),
            new Dictionary<string,double>{["cat"]=1}),Recipes=[new(){Manifest=new("cat","Cat",["bg"],[]),Ingredients=[i]}]};
        string path=CurrentSetFixture.Save(book,r.H.PathTo("four.cbk"));
        SetWriter.CookCurrent(path,new(2,"s1"),r.Dir);
        var before=Wave3SliceHarness.Tree(r.Dir); var started=SetReader.SummarizeCurrent(r.Dir);
        var grown=SetWriter.ExtendCurrent(path,r.Dir,r.Grown,new(2,"s2"));
        Assert.Equal(before,Wave3SliceHarness.Tree(r.Dir));
        Assert.Equal(4,grown.Count); Assert.Equal(4,grown.Distribution.Sum(x=>x.Count));
        var now=SetReader.SummarizeCurrent(r.Grown);
        Assert.Equal(4,now.Dnas.Distinct().Count()); Assert.Equal(started.Dnas,now.Dnas.Take(2));
        using var set=SetReader.ReadCurrent(r.Grown);
        Assert.Equal(Enumerable.Range(1,4),set.Items.Select(x=>x.Number));
        foreach(var asset in set.Items) Assert.Equal(25,asset.Rarity.Single(x=>x.Trait_type=="BG").RarityPct);
        for(int n=1;n<=2;n++) Assert.Equal(Wave3SliceHarness.Digest(Path.Combine(r.Dir,"images",SetLayout.Stem(n)+".png")),Wave3SliceHarness.Digest(set.Items[n-1].ImagePath));
    }

    private sealed class Stop(CancellationTokenSource cts):IProgress<WriteProgress>{ public void Report(WriteProgress p){if(p.Completed==1)cts.Cancel();} }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_after_real_first_asset_rolls_back_every_new_file_leaving_authors_files_and_parent_unchanged(bool extend)
    {
        using var r=new Rig(); var kitchen=Directory.CreateDirectory(r.H.PathTo("my-kitchen"));
        File.WriteAllText(Path.Combine(kitchen.FullName,"mine.txt"),"the author's own file");
        if(extend) r.Cook(2);
        var before=Wave3SliceHarness.Tree(r.H.Dir);
        using var cts=new CancellationTokenSource();
        string dest=Path.Combine(kitchen.FullName,"new-working");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>extend ?
            SetWriter.ExtendCurrentAsync(r.Source,r.Dir,dest,Rig.Options(3,"seed-2"),progress:new Stop(cts),ct:cts.Token) :
            SetWriter.CookCurrentAsync(r.Source,Rig.Options(3,"seed-1"),dest,progress:new Stop(cts),ct:cts.Token));
        Assert.False(Directory.Exists(dest));
        Assert.Equal(before,Wave3SliceHarness.Tree(r.H.Dir));
    }
    private sealed class Collect:IProgress<SetReadProgress>{internal readonly List<SetReadProgress> Seen=[]; public void Report(SetReadProgress p)=>Seen.Add(p);}
    [Fact]
    public async Task Reading_a_set_reports_each_asset_in_order()
    {
        using var r=new Rig(); r.Cook(4); var progress=new Collect();
        using var loaded=await SetReader.ReadCurrentAsync(r.Dir,progress:progress);
        Assert.Equal(Enumerable.Range(0,5).Select(n=>new SetReadProgress(n,4)),progress.Seen);
    }
}
