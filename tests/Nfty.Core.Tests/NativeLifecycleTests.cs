using System.IO.Compression;
using System.Security.Cryptography;
using System.Buffers.Binary;
using Nfty.Core.Imaging;
using SixLabors.ImageSharp;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Stats;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class NativeLifecycleTests(Xunit.ITestOutputHelper output)
{
    private sealed class Fixture(bool rich=true) : IDisposable
    {
        internal readonly Wave3SliceHarness H=new();
        internal string Book => H.PathTo("source.cbk");
        internal string Current => H.PathTo("old");
        internal string New => H.PathTo("new");
        internal void Cook(int count=8,bool unique=false,BoundGameRates? game=null,IAssetModeler? model=null)
        {
            using var authored=Hardware(rich); CookBookArchive.WriteForNativeItems(Book,authored);
            using var saved=CookBookArchive.ReadForNativeItems(Book);
            SetWriter.CookNative(saved,Options(count) with { EnforceUniqueDna=unique },Current,SetId,game,model);
        }
        public void Dispose()=>H.Dispose();
    }

    [Theory]
    [InlineData(false,false)] [InlineData(false,true)] [InlineData(true,false)] [InlineData(true,true)]
    public async Task Extend_preserves_complete_old_record_except_observed_and_visual_percentages(bool rich,bool asynchronous)
    {
        using var f=new Fixture(rich); var game=rich ? Pool() : null; f.Cook(16,game:game);
        var original=Tree(f.Current); var before=SetReader.ReadNative(f.Current);
        var opts=Options(9) with { Seed="new batch 🌲" };
        if(asynchronous) await SetWriter.ExtendNativeAsync(f.Book,f.Current,f.New,opts,game);
        else SetWriter.ExtendNative(f.Book,f.Current,f.New,opts,game);
        var after=await SetReader.ReadNativeAsync(f.New);
        Assert.Equal(25,after.Count); Assert.Equal(original,Tree(f.Current)); Assert.False(Directory.Exists(Path.Combine(f.New,"metadata")));
        var manifest=NativeSetContract.Read(SetLayout.ManifestPath(f.New),true);
        Assert.Equal(1,manifest.Lineage!.Format); Assert.Equal(1,manifest.Lineage.SelectionVersion);
        Assert.Equal([1,17],manifest.Lineage.Runs.Select(r=>r.Start)); Assert.Equal([16,9],manifest.Lineage.Runs.Select(r=>r.Count));
        Assert.Equal([Seed,opts.Seed],manifest.Lineage.Runs.Select(r=>r.Seed));
        Assert.All(manifest.Lineage.Runs,r=>Assert.Equal(game?.SnapshotDigest,r.GameRatesDigest));
        for(int i=0;i<before.Count;i++)
        {
            var m=after[i]; Assert.Equal(before[i].SetNumber,m.SetNumber);
            var oldObserved=before[i].DropRates!.Observed;
            Assert.Equal(NativeItemCodec.Encode(before[i]),NativeItemCodec.Encode(m with {
                Rarity=before[i].Rarity,DropRates=m.DropRates! with { Observed=oldObserved } }));
            foreach(var resource in m.Resources!)
                Assert.Equal(Digest(Path.Combine(f.Current,resource.Path)),Digest(Path.Combine(f.New,resource.Path)));
        }
        foreach(var m in after)
        {
            int count=after.Count(x=>x.Recipe==m.Recipe && x.Selection!.Select(s=>(s.IngredientId,s.VariantId))
                .SequenceEqual(m.Selection!.Select(s=>(s.IngredientId,s.VariantId))));
            Assert.Equal(count,m.DropRates!.Observed.Count); Assert.Equal(25,m.DropRates.Observed.SetSize);
            Assert.Equal(m.SetNumber<=16 ? Seed : opts.Seed,m.Seed);
        }
        Assert.True(await SetIndex.IsCurrentNativeAsync(f.New));
        output.WriteLine($"rich={rich} async={asynchronous} {before.Count}->{after.Count}, group sizes={string.Join(",",after.Select(m=>m.DropRates!.Observed.Count).Distinct().Order())}, media preserved");
    }

    [Fact]
    public void Unique_extension_matches_an_ordinary_real_roll_primed_with_all_old_DNA()
    {
        using var f=new Fixture(false); f.Cook(2,true);
        var old=SetReader.ReadNative(f.Current); var opts=Options(2) with { EnforceUniqueDna=true,Seed="second" };
        SetWriter.ExtendNative(f.Book,f.Current,f.New,opts);
        using var saved=CookBookArchive.Read(f.Book);
        using var independent=Generator.Generate(saved,opts,old.Select(m=>m.Dna).ToArray(),3);
        var rows=SetReader.ReadNative(f.New);
        Assert.Equal(independent.Assets.Select(a=>a.Dna),rows.Skip(2).Select(a=>a.Dna));
        Assert.Equal(4,rows.Select(m=>m.Dna).Distinct().Count());
    }

    [Theory]
    [InlineData("book")][InlineData("retry")][InlineData("forced")][InlineData("unique")][InlineData("pool")]
    public void Mismatched_lineage_or_source_refuses_without_mutation(string reason)
    {
        using var f=new Fixture(); var game=Pool(); f.Cook(game:game);
        string path=f.Book; var opt=Options(2);
        switch(reason)
        {
            case "book": path=f.H.PathTo("other.cbk"); using(var other=Hardware(false)) CookBookArchive.WriteForNativeItems(path,other);break;
            case "retry": opt=opt with { MaxRerollsPerAsset=23 };break;
            case "forced": opt=opt with { RecipeId="gpu" };break;
            case "unique": opt=opt with { EnforceUniqueDna=true };break;
            case "pool": game=null;break;
        }
        var before=Tree(f.H.Dir);
        Assert.ThrowsAny<InvalidDataException>(()=>SetWriter.ExtendNative(path,f.Current,f.New,opt,game));
        Assert.Equal(before,Tree(f.H.Dir)); Assert.False(Directory.Exists(f.New));
    }

    [Theory]
    [InlineData("absent")] [InlineData("digest")] [InlineData("selection")] [InlineData("range")] [InlineData("seed")]
    public void Missing_lineage_is_read_only_and_corrupt_lineage_never_authorizes_extension(string field)
    {
        using var f=new Fixture(); f.Cook();
        string path=SetLayout.ManifestPath(f.Current); var doc=JsonNode.Parse(File.ReadAllText(path))!;
        if(field=="absent") doc.AsObject().Remove("lineage");
        else if(field=="selection") doc["lineage"]!["selectionVersion"]=4;
        else if(field=="range") doc["lineage"]!["runs"]![0]!["start"]=2;
        else if(field=="seed") doc["lineage"]!["runs"]![0]!["seed"]="not mine";
        else doc["lineage"]!["runs"]![0]!["gameRatesDigest"]="x";
        File.WriteAllText(path,doc.ToJsonString());
        if(field=="absent") Assert.Equal(8,SetReader.ReadNative(f.Current).Count);
        else Assert.ThrowsAny<Exception>(()=>SetReader.ReadNative(f.Current));
        var old=Tree(f.H.Dir);
        Assert.ThrowsAny<Exception>(()=>SetWriter.ExtendNative(f.Book,f.Current,f.New,Options(2)));
        Assert.Equal(old,Tree(f.H.Dir));
    }

    [Theory]
    [InlineData("no-cache")] [InlineData("same-length")] [InlineData("partial")]
    public async Task Cache_is_never_authoritative_and_is_rebuilt_only_in_new_snapshot(string bad)
    {
        using var f=new Fixture(); f.Cook(); string index=SetIndex.PathOf(f.Current);
        Assert.True(await SetIndex.IsCurrentNativeAsync(f.Current));
        if(bad=="no-cache") File.Delete(index);
        else { var text=File.ReadAllText(index); int dna=text.IndexOf('\t')+1;
            File.WriteAllText(index,bad=="partial" ? text[..^1] : text[..dna]+(text[dna]=='a' ? "b" : "a")+text[(dna+1)..]); }
        Assert.False(await SetIndex.IsCurrentNativeAsync(f.Current)); var old=Tree(f.Current);
        SetWriter.ExtendNative(f.Book,f.Current,f.New,Options(2));
        Assert.Equal(old,Tree(f.Current)); Assert.True(await SetIndex.IsCurrentNativeAsync(f.New));
    }

    [Fact]
    public async Task Private_pack_is_deterministic_canonical_and_excludes_all_unlisted_entries()
    {
        using var f=new Fixture(); f.Cook(); Directory.CreateDirectory(Path.Combine(f.Current,"metadata"));
        File.WriteAllText(Path.Combine(f.Current,"metadata","stray.json"),"not selected");
        File.WriteAllText(Path.Combine(f.Current,"images","unknown.txt"),"not selected");
        string a=f.H.PathTo("a.set"),b=f.H.PathTo("b.set"); SetWriter.PackNative(f.Current,a);
        await SetWriter.PackNativeAsync(f.Current,b); Assert.Equal(Digest(a),Digest(b));
        using (var z=ZipFile.OpenRead(a))
        {
            var names=z.Entries.Select(e=>e.FullName).ToArray();
            Assert.Equal(17,names.Length); Assert.Equal(names.Order(StringComparer.Ordinal),names);
            Assert.DoesNotContain(names,p=>p.StartsWith("metadata/",StringComparison.Ordinal)||p==SetIndex.FileName||p.EndsWith(".txt",StringComparison.Ordinal));
        }
        var original=Tree(f.Current);
        var unpacked=SetReader.ReadNative(a); Assert.Equal(8,unpacked.Count);
        await SetWriter.ExtendNativeAsync(f.Book,a,f.New,Options(2)); Assert.Equal(original,Tree(f.Current));
        Assert.Equal(10,SetReader.ReadNative(f.New).Count);
        using (var z=ZipFile.Open(b,ZipArchiveMode.Update)) z.CreateEntry("unexpected.txt");
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadNativeAsync(b));
        Assert.Throws<IOException>(()=>SetWriter.PackNative(f.Current,a));
    }

    private sealed class CancelProgress(CancellationTokenSource cts):IProgress<WriteProgress>
    { public void Report(WriteProgress p) { if(p.Completed==1) cts.Cancel(); } }

    [Fact]
    public async Task Cancel_during_extension_preserves_original_and_leaves_no_staging()
    {
        using var f=new Fixture(); f.Cook(); var old=Tree(f.H.Dir); var dirs=Contents(f.H.Dir);
        using var cts=new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetWriter.ExtendNativeAsync(f.Book,f.Current,f.New,Options(4),progress:new CancelProgress(cts),ct:cts.Token));
        Assert.Equal(old,Tree(f.H.Dir)); Assert.Equal(dirs,Contents(f.H.Dir));
        Assert.Throws<IOException>(()=>SetWriter.ExtendNative(f.Book,f.Current,Path.Combine(f.Current,"nested"),Options(1)));
        Assert.Equal(old,Tree(f.H.Dir));
    }

    [Fact]
    public async Task Public_only_folder_archive_and_sealed_extension_have_explicit_native_refusals()
    {
        using var f=new Fixture(); Directory.CreateDirectory(f.Current);
        File.WriteAllText(Path.Combine(f.Current,"collection.json"),"{}");
        string archive=f.H.PathTo("public.zip");
        ZipFile.CreateFromDirectory(f.Current,archive);
        foreach(var source in new[]{f.Current,archive})
            Assert.Equal("A working native Set requires set.json.",(await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadNativeAsync(source))).Message);
        string seal=f.H.PathTo("view.tin"); File.Copy(archive,seal);
        Assert.Equal("A sealed .tin is view-only, not a working native Set.",Assert.Throws<InvalidDataException>(()=>SetReader.ReadNative(seal)).Message);
    }

    private sealed class AlterProvisional(string parent,int number,bool historical):IProgress<WriteProgress>
    {
        public bool Touched { get; private set; }
        public void Report(WriteProgress p)
        {
            if(p.Completed!=1) return;
            string row=Path.Combine(Assert.Single(Directory.EnumerateDirectories(parent,".nfty-stage-*")),".pending",SetLayout.Stem(number)+".json");
            var before=NativeItemCodec.Decode(File.ReadAllBytes(row),provisional:true);
            var after=historical ? before with { DropRates=before.DropRates! with {
                Generation=before.DropRates!.Generation with { Probability=.9125 } } } :
                before with { Description="Modified staged description" };
            // Ensure the changed row is valid in isolation. Aggregate counts and resource paths
            // cannot detect this; the first-written byte receipt must.
            byte[] bytes=NativeItemCodec.Encode(after);
            _=NativeItemCodec.Decode(bytes,provisional:true); File.WriteAllBytes(row,bytes); Touched=true;
        }
    }

    [Theory]
    [InlineData(true,true)][InlineData(true,false)][InlineData(false,true)][InlineData(false,false)]
    public async Task Both_old_and_new_provisional_rows_are_pinned_before_grading(bool old,bool asynchronous)
    {
        using var f=new Fixture(); var game=Pool(); f.Cook(game:game);
        var source=Tree(f.H.Dir); var probe=new AlterProvisional(f.H.Dir,old?1:9,old);
        var ex=await Assert.ThrowsAsync<InvalidDataException>(async()=>{
            if(asynchronous) await SetWriter.ExtendNativeAsync(f.Book,f.Current,f.New,Options(2),game,progress:probe);
            else SetWriter.ExtendNative(f.Book,f.Current,f.New,Options(2),game,progress:probe);
        });
        Assert.True(probe.Touched); Assert.Equal("A staged native item changed after it was written.",ex.Message);
        Assert.False(Directory.Exists(f.New)); Assert.Equal(source,Tree(f.H.Dir));
        Assert.Empty(Directory.EnumerateDirectories(f.H.Dir,".nfty-stage-*"));
    }

    [Fact]
    public async Task Fresh_cook_rejects_provisional_mutation_and_never_promotes_a_directory()
    {
        using var f=new Fixture(); f.Cook(); using var book=CookBookArchive.ReadForNativeItems(f.Book);
        var probe=new AlterProvisional(f.H.Dir,1,false); var original=Tree(f.H.Dir);
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.CookNativeAsync(book,Options(2),f.New,SetId,progress:probe));
        Assert.True(probe.Touched); Assert.Equal(original,Tree(f.H.Dir));
        Assert.Empty(Directory.EnumerateDirectories(f.H.Dir,".nfty-stage-*"));
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task Final_stage_verifier_rejects_self_consistent_post_grading_snapshot_replacements(bool header)
    {
        using var f=new Fixture(); f.Cook(game:Pool());
        string manifest=SetLayout.ManifestPath(f.Current); string manifestHash=Digest(manifest);
        var rows=NativeRows(f.Current).ToArray();
        var receipts=rows.SelectMany(r=>SHA256.HashData(File.ReadAllBytes(r.Path))).ToArray();
        // Native folder validation alone has no claim to authority over these all-valid bytes.
        // Mutate either an independent manifest property or one finalized native item's rate.
        if(header)
        {
            var doc=JsonNode.Parse(File.ReadAllText(manifest))!;
            doc["symbol"]="ALTERED"; File.WriteAllText(manifest,doc.ToJsonString());
        }
        else
        {
            var before=SetReader.ReadNativeItem(rows[0].Path);
            var after=before with { DropRates=before.DropRates! with { Generation=before.DropRates!.Generation with { Probability=.9125 } } };
            File.WriteAllBytes(rows[0].Path,NativeItemCodec.Encode(after));
        }
        Assert.Equal(8,SetReader.ReadNative(f.Current).Count);
        File.Delete(SetIndex.PathOf(f.Current)); // product gate is invoked on a new private stage
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.VerifyNativeStage(f.Current,manifestHash,receipts,default));
    }

    [Fact]
    public async Task Native_reader_pack_and_extension_reject_matching_hash_for_png_without_pixels()
    {
        using var f=new Fixture(); f.Cook();
        var m=SetReader.ReadNative(f.Current)[0];
        string file=Path.Combine(f.Current,m.Resources![0].Path);
        using(var valid=ImageFormats.Load(file)) Assert.Equal(m.Canvas!.Width,valid.Width);
        byte[] png=File.ReadAllBytes(file); using var broken=new MemoryStream();
        broken.Write(png.AsSpan(0,8));
        for(int at=8;at<png.Length;)
        {
            int length=checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at,4))+12);
            if(!png.AsSpan(at+4,4).SequenceEqual("IDAT"u8)) broken.Write(png.AsSpan(at,length));
            at+=length;
        }
        File.WriteAllBytes(file,broken.ToArray());
        Assert.Equal(m.Canvas!.Width,ImageFormats.Identify(file).Width);
        var revised=m with { Resources=m.Resources!.Select(r=>r with { Sha256=Digest(file) }).ToArray() };
        File.WriteAllBytes(Path.Combine(f.Current,"nfty","0001.json"),NativeItemCodec.Encode(revised));
        var before=Tree(f.H.Dir);
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadNativeAsync(f.Current));
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.PackNativeAsync(f.Current,f.H.PathTo("out.set")));
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.ExtendNativeAsync(f.Book,f.Current,f.New,Options(1)));
        Assert.Equal(before,Tree(f.H.Dir));
    }

    [Theory]
    [InlineData("trailing")][InlineData("missing-end")][InlineData("bad-length")][InlineData("animated")][InlineData("valid")]
    public async Task Native_lifecycle_requires_one_complete_still_PNG_not_just_valid_pixels_and_digest(string kind)
    {
        using var f=new Fixture(false); f.Cook(3); var m=SetReader.ReadNative(f.Current)[0];
        string image=Path.Combine(f.Current,m.Resources![0].Path);
        byte[] before=File.ReadAllBytes(image);
        switch(kind)
        {
            case "trailing":
                using(var file=File.Open(image,FileMode.Append,FileAccess.Write)) file.Write("Not native art"u8);
                using(var decoded=ImageFormats.Load(image)) Assert.Equal(m.Canvas!.Width,decoded.Width);
                break;
            case "missing-end":
                Assert.True(before.AsSpan(before.Length-8,4).SequenceEqual("IEND"u8));
                File.WriteAllBytes(image,before[..^12]);
                break;
            case "bad-length":
                BinaryPrimitives.WriteUInt32BigEndian(before.AsSpan(8,4),uint.MaxValue);
                File.WriteAllBytes(image,before);
                break;
            case "animated":
                using(var first=ImageFormats.Load(image))
                using(var second=new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(first.Width,first.Height,
                    new SixLabors.ImageSharp.PixelFormats.Rgba32(4,5,6,255)))
                {
                    first.Frames.AddFrame(second.Frames.RootFrame);
                    first.Save(image,new SixLabors.ImageSharp.Formats.Png.PngEncoder());
                }
                using(var decoded=ImageFormats.Load(image)) Assert.Equal(2,decoded.Frames.Count);
                break;
        }
        // A matching resource digest is deliberately NOT enough to admit invalid native art.
        if(kind!="valid") File.WriteAllBytes(Path.Combine(f.Current,"nfty","0001.json"),
            NativeItemCodec.Encode(m with {Resources=m.Resources!.Select(r=>r with {Sha256=Digest(image)}).ToArray()}));
        var original=Tree(f.Current); string archive=f.H.PathTo("test.set");
        if(kind=="valid")
        {
            Assert.Equal(3,(await SetReader.ReadNativeAsync(f.Current)).Count);
            await SetWriter.PackNativeAsync(f.Current,archive);
            Assert.Equal(3,SetReader.ReadNative(archive).Count);
            await SetWriter.ExtendNativeAsync(f.Book,f.Current,f.New,Options(1));
            Assert.Equal(4,SetReader.ReadNative(f.New).Count);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadNativeAsync(f.Current));
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.PackNativeAsync(f.Current,archive));
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.ExtendNativeAsync(f.Book,f.Current,f.New,Options(1)));
            Assert.False(File.Exists(archive)); Assert.False(Directory.Exists(f.New));
            Assert.Empty(Directory.EnumerateDirectories(f.H.Dir,".nfty-stage-*"));
        }
        Assert.Equal(original,Tree(f.Current));
    }

    [Fact]
    public async Task Existing_manifest_alias_opens_same_native_folder_and_can_extend_without_renaming()
    {
        if(!OperatingSystem.IsWindows())return;
        using var f=new Fixture(); f.Cook(); var before=Tree(f.H.Dir);
        string alias=Path.Combine(f.Current,"SET.JSON"); Assert.True(File.Exists(alias));
        Assert.Equal(8,(await SetReader.ReadNativeAsync(alias)).Count);
        await SetWriter.ExtendNativeAsync(f.Book,alias,f.New,Options(1));
        Assert.Equal(9,SetReader.ReadNative(f.New).Count);
        Assert.Equal(before.Where(p=>p.StartsWith("old/",StringComparison.Ordinal)),Tree(f.H.Dir).Where(p=>p.StartsWith("old/",StringComparison.Ordinal)));
    }

    private sealed class AlterStage(string parent):IProgress<WriteProgress>
    {
        public void Report(WriteProgress p)
        {
            if(p.Completed==1)
            {
                string stage=Assert.Single(Directory.EnumerateDirectories(parent,".nfty-stage-*"));
                // Replace an OLD copied media resource, not the new one in this callback.
                File.WriteAllBytes(Path.Combine(stage,"images","0001.png"),[2,3,5]);
            }
        }
    }

    [Fact]
    public async Task Last_gate_rejects_replaced_staged_old_media_and_original_stays_byte_exact()
    {
        using var f=new Fixture(); f.Cook(); var before=Tree(f.H.Dir);
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.ExtendNativeAsync(f.Book,f.Current,f.New,Options(2),progress:new AlterStage(f.H.Dir)));
        Assert.Equal(before,Tree(f.H.Dir)); Assert.False(Directory.Exists(f.New));
    }

    [Fact]
    public void Model_resolution_requires_actual_source_and_exact_source_visual_labels_not_plausible_public_rows()
    {
        using var f=new Fixture(); f.Cook(16);
        using var source=CookBookArchive.ReadForNativeItems(f.Book);
        var m=SetReader.ReadNative(f.Current).First(x=>x.Recipe=="gpu"); var rows=m.VisualTraits!.ToArray();
        rows[1]=rows[1] with { Value="Other label" };
        var rarity=m.Rarity.ToArray(); rarity[1]=rarity[1] with { Value=rows[1].Value };
        var altered=m with { VisualTraits=rows,Rarity=rarity };
        Assert.Throws<InvalidDataException>(()=>SetReader.ResolveNativeSelection(source,altered));
        using(var other=Hardware(false)) CookBookArchive.WriteForNativeItems(f.H.PathTo("other.cbk"),other);
        using var wrong=CookBookArchive.ReadForNativeItems(f.H.PathTo("other.cbk"));
        Assert.Throws<InvalidDataException>(()=>SetReader.ResolveNativeSelection(wrong,m));
    }

    private sealed class TestModel(bool partial=false):IAssetModeler
    {
        public SetModels Options=>new("gltf","min-corner",1);
        public IReadOnlyList<string> FileNames(string stem)=>[stem+".gltf",stem+".bin"];
        public IReadOnlyList<SetFile> Model(GeneratedAsset asset,string stem)=>partial ? [new(stem+".gltf",[1,2])] : [new(stem+".gltf",[1,2]),new(stem+".bin",[3,4])];
    }

    [Fact]
    public void Native_model_paths_and_selections_are_bound_to_exact_records_not_nearby_candidate_names()
    {
        using var f=new Fixture(); var model=new TestModel(); f.Cook(4,model:model);
        File.WriteAllBytes(Path.Combine(f.Current,"models","9999.gltf"),[0]);
        var rows=SetReader.ReadNative(f.Current); using var book=CookBookArchive.ReadForNativeItems(f.Book);
        foreach(var item in rows) Assert.Equal(item.Selection,SetReader.ResolveNativeSelection(book,item));
        SetWriter.ExtendNative(f.Book,f.Current,f.New,Options(2),models:model);
        Assert.False(File.Exists(Path.Combine(f.New,"models","9999.gltf")));
        foreach(var m in SetReader.ReadNative(f.New)) Assert.Equal(3,m.Resources!.Count);
        using var bad=new Fixture();
        Assert.Throws<InvalidDataException>(()=>bad.Cook(2,model:new TestModel(true))); Assert.False(Directory.Exists(bad.Current));
    }
}
