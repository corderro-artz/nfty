using System.Diagnostics;
using System.IO.Compression;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;

namespace Nfty.Core.Tests;

// Cache bytes are disposable: a missing, stale or forged cache can neither suppress an
// actual item nor admit an unverified one. The inventory is derived from the native walk.
public class SetIndexTests
{
    private sealed class Rig:IDisposable
    {
        internal readonly Wave3SliceHarness H=new();
        internal string Source=>Wave3SliceHarness.RepoFile("tests","fixtures","v4","VaporPets.cbk");
        internal string Folder=>H.PathTo("working");
        internal string Cache=>Path.Combine(Folder,"set-index.txt");
        internal Rig(int count)=>SetWriter.CookCurrent(Source,Wave3SliceHarness.Options(count),Folder);
        internal Task<SetManifest> Extend(int extra,string path)=>SetWriter.ExtendCurrentAsync(Source,Folder,path,Wave3SliceHarness.Options(extra));
        public void Dispose()=>H.Dispose();
    }

    private static void EqualInventory(CurrentSetSummary expected,CurrentSetSummary actual)
    {
        Assert.Equal(expected.Dnas,actual.Dnas);
        Assert.Equal(expected.NextNumber,actual.NextNumber);
        Assert.Equal(expected.Manifest.CookbookSha256,actual.Manifest.CookbookSha256);
        Assert.Equal(expected.Manifest.SourceSetId,actual.Manifest.SourceSetId);
    }
    [Fact]
    public async Task A_current_cache_matches_the_walk_exactly_and_is_not_needed_for_it()
    {
        using var r=new Rig(25);
        Assert.True(await SetIndex.IsCurrentNativeAsync(r.Folder));
        var summary=SetReader.SummarizeCurrent(r.Folder);
        using(var actual=SetReader.ReadCurrent(r.Folder))
            Assert.Equal(actual.Items.Select(i=>i.Dna),summary.Dnas);
        Assert.Equal(26,summary.NextNumber);
        Assert.Equal(Wave3SliceHarness.Digest(r.Source),summary.Manifest.CookbookSha256);
        File.Delete(r.Cache);
        Assert.False(await SetIndex.IsCurrentNativeAsync(r.Folder));
        EqualInventory(summary,await SetReader.SummarizeCurrentAsync(Path.Combine(r.Folder,"set.json")));
        Assert.Throws<NotSupportedException>(()=>((IList<string>)summary.Dnas)[0]="not-authoritative");
        Assert.Throws<NotSupportedException>(()=>((IList<RecipeCount>)summary.Manifest.Distribution).Clear());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extension_creates_its_own_current_index_even_if_the_parent_cache_is_missing(bool remove)
    {
        using var r=new Rig(10);
        var before=await SetReader.SummarizeCurrentAsync(r.Folder);
        if(remove) File.Delete(r.Cache);
        string grown=r.H.PathTo("grown");
        await r.Extend(5,grown);
        var actual=await SetReader.SummarizeCurrentAsync(grown);
        Assert.Equal(16,actual.NextNumber);
        Assert.Equal(before.Dnas,actual.Dnas.Take(10));
        Assert.Equal(15,actual.Dnas.Count);
        Assert.True(await SetIndex.IsCurrentNativeAsync(grown));
        var lines=File.ReadAllLines(Path.Combine(grown,"set-index.txt"));
        Assert.Equal("nfty-set-index 2 "+Wave3SliceHarness.Digest(Path.Combine(grown,"set.json")),lines[0]);
        Assert.Equal(16,lines.Length);
        EqualInventory(before,SetReader.SummarizeCurrent(r.Folder));
    }

    [Theory]
    [InlineData("add-record")]
    [InlineData("delete-record")]
    [InlineData("edit-record")]
    [InlineData("corrupt-media")]
    public async Task A_current_index_cannot_cover_up_a_damaged_inventory_even_for_count_only(string defect)
    {
        using var r=new Rig(10); Assert.True(await SetIndex.IsCurrentNativeAsync(r.Folder));
        string item=Path.Combine(r.Folder,"nfty","0004.json");
        switch(defect)
        {
            case "add-record": File.Copy(item,Path.Combine(r.Folder,"nfty","0099.json")); break;
            case "delete-record": File.Delete(item); break;
            case "edit-record": File.WriteAllText(item,"null"); break;
            case "corrupt-media": File.AppendAllText(Path.Combine(r.Folder,"images","0004.png"),"trailing"); break;
        }
        foreach(bool include in new[]{true,false})
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.SummarizeCurrentAsync(r.Folder,include));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("partial-last-line")]
    [InlineData("garbage")]
    [InlineData("wrong-header")]
    [InlineData("forged-dna")]
    [InlineData("stale-receipt")]
    [InlineData("empty")]
    [InlineData("missing")]
    public async Task Tampered_or_missing_index_never_controls_the_inventory(string damage)
    {
        using var r=new Rig(10);
        var real=SetReader.SummarizeCurrent(r.Folder);
        var saved=File.ReadAllText(r.Cache);
        var lines=File.ReadAllLines(r.Cache);
        switch(damage)
        {
            case "truncated": File.WriteAllText(r.Cache,saved[..(saved.Length/2)]); break;
            case "partial-last-line": File.WriteAllText(r.Cache,saved.TrimEnd('\n')); break;
            case "garbage": File.WriteAllText(r.Cache,"not an index\n\0\u0001\n"); break;
            case "wrong-header": File.WriteAllText(r.Cache,saved.Replace("index 2 ","index 9 ")); break;
            case "forged-dna":
            case "stale-receipt":
                var cols=lines[2].Split('\t');
                int col=damage=="forged-dna"?1:2;
                cols[col]=(cols[col][0]=='a'?"b":"a")+cols[col][1..];
                lines[2]=string.Join('\t',cols);
                File.WriteAllText(r.Cache,string.Join('\n',lines)+"\n"); break;
            case "empty": File.WriteAllText(r.Cache,""); break;
            case "missing": File.Delete(r.Cache); break;
        }
        Assert.False(await SetIndex.IsCurrentNativeAsync(r.Folder));
        EqualInventory(real,await SetReader.SummarizeCurrentAsync(r.Folder));
    }

    [Fact]
    public async Task Count_only_skips_DNA_storage_not_verification_and_honors_cancellation()
    {
        using var r=new Rig(9);
        var lean=SetReader.SummarizeCurrent(r.Folder,includeDnas:false);
        Assert.Empty(lean.Dnas); Assert.Equal(9,lean.Manifest.Count); Assert.Equal(10,lean.NextNumber);
        using var cancel=new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetReader.SummarizeCurrentAsync(r.Folder,false,cancel.Token));
    }

    [Fact]
    public async Task Readers_packs_and_reviewed_exports_never_include_the_cache()
    {
        using var r=new Rig(6);
        string packed=r.H.PathTo("working.set");
        await SetWriter.PackCurrentAsync(r.Folder,packed);
        using(var archive=ZipFile.OpenRead(packed)) Assert.DoesNotContain(archive.Entries,e=>e.FullName.Contains("index",StringComparison.Ordinal));
        EqualInventory(SetReader.SummarizeCurrent(r.Folder),await SetReader.SummarizeCurrentAsync(packed));
        using(var loaded=SetReader.ReadCurrent(packed)) Assert.Equal(6,loaded.Items.Count);
        var request=new NativePublishRequest(NativePackage.AssetPack,Wave3SliceHarness.Public,r.H.PathTo("export"));
        var plan=await SetExporter.PlanNativeAsync(r.Folder,request);
        Assert.DoesNotContain(plan.Entries,e=>e.Name.Contains("index",StringComparison.Ordinal));
        var output=await SetExporter.WriteNativeAsync(plan,plan.Approve(plan.DisclosureDigest));
        Assert.Empty(Directory.EnumerateFiles(output,"*index*",SearchOption.AllDirectories));
    }

    [Fact]
    public void Five_thousand_real_assets_measure_verified_walk_with_and_without_cache()
    {
        using var r=new Rig(5000);
        (CurrentSetSummary Result,long Ms) Measure() {
            var watch=Stopwatch.StartNew();
            var last=SetReader.SummarizeCurrent(r.Folder);
            for(int i=1;i<5;i++) last=SetReader.SummarizeCurrent(r.Folder);
            return (last,watch.ElapsedMilliseconds);
        }
        var cached=Measure();
        File.Delete(r.Cache);
        var uncached=Measure();
        EqualInventory(cached.Result,uncached.Result);
        Assert.Equal(5000,cached.Result.Dnas.Count);
        TestContext.Current.TestOutputHelper?.WriteLine($"5 authoritative walks × 5,000 assets: index present {cached.Ms} ms; absent {uncached.Ms} ms. Neither is a cache shortcut.");
    }
}
