using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Community;
using Nfty.Core.Publish.Ipfs;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class Wave4NativeLifecycleTests(ITestOutputHelper log)
{
    private const string SecondSeed = "clockout-extend-independent-3";
    private static GenerateOptions Additional(int count) => Options(count) with { Seed = SecondSeed };

    private static string Event(string recipe, IEnumerable<(string Layer, string? Variant)> selections) =>
        JsonSerializer.Serialize(new { recipe, choices = selections.OrderBy(x => x.Layer, StringComparer.Ordinal)
            .Select(x => new { x.Layer, x.Variant }) });

    private static string Event(GeneratedAsset asset) => Event(asset.RecipeId,
        asset.Traits.Select(t => (t.IngredientId, (string?)t.VariantId))
        .Concat(asset.AbsentLayers.Select(a => (a.IngredientId, (string?)null))));

    private static string Event(JsonElement row) => Event(row.GetProperty("recipe").GetString()!,
        Selection(row).Select(s => (s.IngredientId, s.VariantId)));

    private static string LongAbsent => Event("gpu", [("cooler", "long"), ("badge", null)]);

    [Fact]
    public void Ordinary_generator_is_an_independent_reference_for_both_batches()
    {
        using var h = new Wave3SliceHarness();
        using var art = Hardware(rich: false);
        string path = h.PathTo("ordinary.cbk");
        CookBookArchive.Write(path, art.Manifest, art.Recipes);
        using var source = CookBookArchive.Read(path);
        using var first = Generator.Generate(source, Options(512));
        using var next = Generator.Generate(source, Additional(32), startNumber: 513);
        Assert.Equal(31, first.Assets.Count(a => Event(a) == LongAbsent));
        Assert.Equal(Enumerable.Range(513, 32), next.Assets.Select(a => a.SetNumber));
        int k = next.Assets.Count(a => Event(a) == LongAbsent);
        log.WriteLine($"Independent ordinary generator: initial=31/512; additional={k}/32; final={31+k}/544.");
        Assert.Equal(2, k);
        var groups = first.Assets.Concat(next.Assets).GroupBy(Event, StringComparer.Ordinal).ToArray();
        Assert.Equal(544, groups.Sum(g => g.Count()));
        Assert.Equal(31+k, groups.Single(g => g.Key == LongAbsent).Count());
    }

    private static async Task<string> Cook(Wave3SliceHarness h, string sourcePath, string directory, int count)
    {
        using var authored = Hardware();
        CookBookArchive.WriteForNativeItems(sourcePath, authored);
        using var book = await CookBookArchive.ReadForNativeItemsAsync(sourcePath);
        await SetWriter.CookNativeAsync(book, Options(count), directory, SetId, Pool());
        return directory;
    }

    private static async Task AssertCommunityRefusal(string source, string stage, string reason)
    {
        using var handler = new Community.FakeGitHub();
        using var http = handler.Client();
        var ends = CommunityEndpoints.Default;
        var client = new GitHubShareClient(http, "in-process-only", ends);
        var user = new GitHubUser(1, "local-check", DateTimeOffset.UnixEpoch);
        var request = new ShareRequest(source, false, null, false, "Hardware", "Local regression", [], null, false);
        var error=await Assert.ThrowsAsync<CommunityException>(async () =>
            await CommunityShare.RunAsync(client, user, request, ends, stage, null, default, []));
        Assert.Equal(reason,error.Message);
        Assert.Empty(handler.Requests);
        Assert.False(Directory.Exists(stage));
    }

    [Fact]
    public async Task Community_cannot_treat_real_native_records_as_an_ordinary_set_via_an_outer_kind_label()
    {
        using var h = new Wave3SliceHarness();
        string source = h.PathTo("private.cbk"), dir = h.PathTo("private");
        await Cook(h, source, dir, 3); // same count as the frozen ordinary envelope below
        string[] originals = Tree(dir);
        await AssertCommunityRefusal(dir, h.PathTo("no-stage"), ShareRules.RichNative);
        Assert.Equal(originals, Tree(dir));
        // Copy an ordinary marker, not its contents, onto a new fixture with real native records.
        // Neither request is sent to a service; FakeGitHub records even its first call.
        string ordinary = CurrentSetFixture.ExtractPreCutoverCommunity(h.PathTo("historical-artist"));
        await AssertOrdinaryShareControl(ordinary,h.PathTo("ordinary-stage"));
        File.Copy(Path.Combine(ordinary, "set.json"), Path.Combine(dir, "set.json"), overwrite: true);
        string[] forged = Tree(dir);
        await AssertCommunityRefusal(dir, h.PathTo("no-stage-either"), ShareRules.NotASet);
        Assert.Equal(forged, Tree(dir));
    }

    private static async Task AssertOrdinaryShareControl(string ordinary,string stage)
    {
        using var handler=new Community.FakeGitHub();
        using var http=handler.Client();
        using var stop=new CancellationTokenSource();
        var ends=Community.FakeGitHub.Staging;
        var client=new GitHubShareClient(http,"in-process-only",ends);
        var user=new GitHubUser(1,"local-check",DateTimeOffset.UnixEpoch);
        var request=new ShareRequest(ordinary,false,null,false,"Hardware","Local regression",[],null,false);
        handler.On(HttpMethod.Get,"/repos/local-check/nfty-public",_=>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>
            await CommunityShare.RunAsync(client,user,request,ends,stage,null,stop.Token,[]));
        var first=Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get,first.Method);
        Assert.Equal("/repos/local-check/nfty-public",first.Path);
        handler.AssertAllConsumed();
    }

    [Fact]
    public async Task Extend_then_pack_preserves_each_batch_identity_and_recounts_every_event()
    {
        using var h = new Wave3SliceHarness();
        string src=h.PathTo("source.cbk"), dir=h.PathTo("initial"), final=h.PathTo("extended");
        await Cook(h, src, dir, 512);
        string[] sourceInventory=Tree(dir);
        string sourceDigest=Digest(src);
        var before=NativeRows(dir).Select(r=>r.Json).ToArray();
        var target=NativeRows(dir).First(r=>LongBare(r.Json));
        string detached=h.PathTo("detached.json");
        File.Copy(target.Path,detached);
        string detachedDigest=Digest(detached);
        AssertObserved(ReadJson(detached),31,512);

        using var stripped=Hardware(rich:false);
        string artPath=h.PathTo("artist.cbk");
        CookBookArchive.Write(artPath,stripped.Manifest,stripped.Recipes);
        using var art=CookBookArchive.Read(artPath);
        using var a=Generator.Generate(art,Options(512));
        using var b=Generator.Generate(art,Additional(32),startNumber:513);
        var reference=a.Assets.Concat(b.Assets).ToArray();
        var counts=reference.GroupBy(Event,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.Ordinal);
        Assert.Equal(33,counts[LongAbsent]);
        await SetWriter.ExtendNativeAsync(src,dir,final,Additional(32),Pool());
        Assert.Equal(sourceDigest,Digest(src));
        Assert.Equal(sourceInventory,Tree(dir));
        Assert.Equal(detachedDigest,Digest(detached));
        Assert.Equal(31,SetReader.ReadNativeItem(detached).DropRates!.Observed.Count);
        AssertObserved(ReadJson(detached),31,512);
        Assert.False(Directory.Exists(Path.Combine(final,"metadata")));
        var after=NativeRows(final).Select(r=>r.Json).ToArray();
        Assert.Equal(544,after.Length);
        var lineage=ReadJson(Path.Combine(final,"set.json")).GetProperty("lineage");
        var runs=lineage.GetProperty("runs").EnumerateArray().ToArray();
        Assert.Equal(new[]{1,513},runs.Select(r=>r.GetProperty("start").GetInt32()));
        Assert.Equal(new[]{512,32},runs.Select(r=>r.GetProperty("count").GetInt32()));
        Assert.Equal(new[]{Seed,SecondSeed},runs.Select(r=>r.GetProperty("seed").GetString()));
        Assert.Equal(1,lineage.GetProperty("format").GetInt32());
        Assert.Equal(1,lineage.GetProperty("selectionVersion").GetInt32());
        // Pin the whole-table receipt, not only the row used by one chosen item.
        var expectedReceipt=Pool().SnapshotDigest;
        Assert.NotNull(expectedReceipt);
        Assert.All(runs,run=>
        {
            Assert.Equal(GenerateOptions.DefaultMaxRerolls,run.GetProperty("maxRerollsPerAsset").GetInt32());
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(before[0].GetProperty("policy").GetRawText()),
                JsonNode.Parse(run.GetProperty("policy").GetRawText())));
            Assert.Equal(expectedReceipt,run.GetProperty("gameRatesDigest").GetString());
        });
        for(int i=0;i<after.Length;i++)
        {
            var row=after[i];
            Assert.Equal(i+1,row.GetProperty("setNumber").GetInt32());
            Assert.Equal(i<512?Seed:SecondSeed,row.GetProperty("seed").GetString());
            Assert.Equal(sourceDigest,row.GetProperty("bookDigest").GetString());
            Assert.Equal(Event(reference[i]),Event(row));
            AssertActualAppearance(reference[i],row,final);
            AssertObserved(row,counts[Event(reference[i])],544);
            if(i<512)
            {
                // Only sample-dependent observed and visual frequencies may change.
                Assert.True(JsonNode.DeepEquals(Identity(before[i]),Identity(row)), $"batch 1 changed at item {i+1}");
                foreach(var resource in row.GetProperty("resources").EnumerateArray())
                {
                    string rel=resource.GetProperty("path").GetString()!;
                    Assert.Equal(File.ReadAllBytes(Path.Combine(dir,rel)),File.ReadAllBytes(Path.Combine(final,rel)));
                    Assert.Equal(resource.GetProperty("sha256").GetString(),Digest(Path.Combine(final,rel)));
                }
            }
            if(LongBare(row))
            {
                Assert.Equal(Target,row.GetProperty("item").GetProperty("key").Deserialize<DefinitionKey>(Json.Options));
                var rates=row.GetProperty("dropRates");
                Assert.Equal(1d/16,rates.GetProperty("generation").GetProperty("probability").GetDouble());
                var game=Assert.Single(rates.GetProperty("game").EnumerateArray());
                Assert.Equal(0.05m,game.GetProperty("probability").GetDecimal());
                Assert.Equal("fixture:parts",game.GetProperty("poolId").GetString());
            }
        }

        string pack=h.PathTo("native.set");
        await SetWriter.PackNativeAsync(final,pack);
        string packDigest=Digest(pack);
        await Assert.ThrowsAnyAsync<IOException>(()=>SetWriter.PackNativeAsync(final,pack));
        Assert.Equal(packDigest,Digest(pack));
        string cancelledPack=h.PathTo("never-packed.set");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetWriter.PackNativeAsync(final,cancelledPack,new(true)));
        Assert.False(File.Exists(cancelledPack));
        using(var zip=ZipFile.OpenRead(pack))
        {
            Assert.DoesNotContain(zip.Entries,e=>e.FullName=="set-index.txt" || e.FullName.EndsWith(".cbk",StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(zip.Entries,e=>e.FullName.StartsWith("metadata/",StringComparison.Ordinal));
        }
        File.Delete(src);
        Directory.Delete(dir,true);
        Directory.Delete(final,true);
        var reopened=await SetReader.ReadNativeAsync(pack);
        Assert.Equal(544,reopened.Count);
        for(int i=0;i<reopened.Count;i++)
        {
            Assert.Equal(after[i].GetProperty("dna").GetString(),reopened[i].Dna);
            Assert.Equal(after[i].GetProperty("seed").GetString(),reopened[i].Seed);
            Assert.Equal(counts[Event(after[i])],reopened[i].DropRates!.Observed.Count);
        }

        // This is the owner's private native pack placed in the existing sealed envelope.
        // It is not the public-only SealedCritique package or permission to export from it.
        const string passphrase="private-lifecycle-test-passphrase";
        string tin=h.PathTo("private.tin"), extracted=h.PathTo("authorized-copy.set");
        using(var native=File.OpenRead(pack))
            Seal.Write(tin,native,"Native private roundtrip",544,null,SealPolicy.ViewOnly,passphrase);
        using(var output=File.Create(extracted)) Seal.ExtractTo(tin,passphrase,output);
        Assert.Equal(Digest(pack),Digest(extracted));
        var authorized=await SetReader.ReadNativeAsync(extracted);
        var rate=authorized[target.Json.GetProperty("setNumber").GetInt32()-1].DropRates!;
        Assert.Equal(33,rate.Observed.Count); Assert.Equal(544,rate.Observed.SetSize);
        Assert.Equal(1d/16,rate.Generation.Probability);
        Assert.Equal(0.05m,Assert.Single(rate.Game).Probability);
    }

    private static JsonObject Identity(JsonElement row)
    {
        var node=JsonNode.Parse(row.GetRawText())!.AsObject();
        node.Remove("rarity");
        node["dropRates"]!.AsObject().Remove("observed");
        return node;
    }

    private static void AssertObserved(JsonElement row,int count,int total)
    {
        var observed=row.GetProperty("dropRates").GetProperty("observed");
        Assert.Equal(count,observed.GetProperty("count").GetInt32());
        Assert.Equal(total,observed.GetProperty("setSize").GetInt32());
    }

    [Fact]
    public async Task Cache_is_optional_and_a_failed_or_cancelled_extension_never_changes_its_input_or_existing_destination()
    {
        using var h=new Wave3SliceHarness();
        string src=h.PathTo("book.cbk"),dir=h.PathTo("original");
        await Cook(h,src,dir,24);
        string index=Path.Combine(dir,"set-index.txt");
        Assert.True(File.Exists(index));
        string clean=h.PathTo("clean"),missing=h.PathTo("missing"),stale=h.PathTo("stale");
        await SetWriter.ExtendNativeAsync(src,dir,clean,Additional(8),Pool());
        File.Delete(index);
        await SetWriter.ExtendNativeAsync(src,dir,missing,Additional(8),Pool());
        // A genuine index from a different, longer native Set. Do not prescribe its wire shape.
        File.Copy(Path.Combine(clean,"set-index.txt"),index);
        var unchanged=Tree(dir);
        await SetWriter.ExtendNativeAsync(src,dir,stale,Additional(8),Pool());
        Assert.Equal(unchanged,Tree(dir));
        foreach(var targetDir in new[]{missing,stale})
        {
            Assert.Equal(Tree(Path.Combine(clean,"nfty")),Tree(Path.Combine(targetDir,"nfty")));
            Assert.Equal(Tree(Path.Combine(clean,"images")),Tree(Path.Combine(targetDir,"images")));
        }
        string occupied=h.PathTo("already-present");
        Directory.CreateDirectory(occupied); File.WriteAllText(Path.Combine(occupied,"owner.txt"),"keep exactly");
        var owner=Tree(occupied); var entries=Contents(h.Dir);
        // Same scoped definition but an altered whole-table probability, which must refuse
        // rather than silently relabel old odds as if they came from another input table.
        var changedRate=new GameDropRate("fixture:parts",1,"standard",1,true,"none","pinnedDefinition","exact",0.04m);
        var changed=new GameRateManifest(1,"fraction",[Target],[new(Target,changedRate)],[]).Bind([Target]);
        Assert.NotEqual(Pool().SnapshotDigest,changed.SnapshotDigest);
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.ExtendNativeAsync(src,dir,h.PathTo("wrong-rates"),Additional(8),changed));
        Assert.Equal(entries,Contents(h.Dir)); Assert.Equal(unchanged,Tree(dir));
        await Assert.ThrowsAnyAsync<IOException>(()=>SetWriter.ExtendNativeAsync(src,dir,occupied,Additional(8),Pool()));
        Assert.Equal(entries,Contents(h.Dir)); Assert.Equal(owner,Tree(occupied));
        using var stop=new CancellationTokenSource();
        // Observe a real new image after the worker has staged it, before the final publish.
        // Decode and find both painted and transparent pixels; just receiving a progress
        // notification (or seeing a folder) would not establish this.
        bool Witness(string destination, WriteProgress p)
        {
            if(p.Completed<1) return false;
            Assert.False(Directory.Exists(destination)); Assert.False(File.Exists(destination));
            var stage=Assert.Single(Directory.GetDirectories(h.Dir,".nfty-stage-*"));
            string png=Path.Combine(stage,"images","0025.png");
            Assert.True(File.Exists(png));
            using var decoded=SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(png);
            var pixels=new SixLabors.ImageSharp.PixelFormats.Rgba32[decoded.Width*decoded.Height];
            decoded.CopyPixelDataTo(pixels);
            Assert.Equal(64,decoded.Width); Assert.Contains(decoded.Height,new[]{32,64});
            Assert.Contains(pixels,x=>x.A>0); Assert.Contains(pixels,x=>x.A==0);
            string pending=Path.Combine(stage,".pending","0025.json");
            Assert.True(File.Exists(pending));
            Assert.False(File.Exists(Path.Combine(stage,"nfty","0025.json")));
            var draft=NativeItemCodec.Decode(File.ReadAllBytes(pending),provisional:true);
            Assert.Equal(25,draft.SetNumber);
            Assert.Equal(SecondSeed,draft.Seed);
            var resource=Assert.Single(draft.Resources!,r=>r.Path=="images/0025.png");
            Assert.Equal(Digest(png),resource.Sha256);
            return true;
        }
        string cancelled=h.PathTo("cancelled");
        bool cancellationWitness=false;
        var progress=new Callback(p=>
        {
            cancellationWitness=Witness(cancelled,p);
            if(cancellationWitness) stop.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetWriter.ExtendNativeAsync(src,dir,cancelled,Additional(32),Pool(),progress:progress,ct:stop.Token));
        Assert.True(cancellationWitness);
        Assert.Equal(entries,Contents(h.Dir)); Assert.Equal(unchanged,Tree(dir));
        string failed=h.PathTo("failed-io"); bool ioWitness=false;
        var ioProgress=new Callback(p=>
        {
            ioWitness=Witness(failed,p);
            if(ioWitness) throw new IOException("Independent witnessed staged-output failure");
        });
        var failure=await Assert.ThrowsAsync<IOException>(()=>SetWriter.ExtendNativeAsync(src,dir,failed,Additional(32),Pool(),progress:ioProgress));
        Assert.Equal("Independent witnessed staged-output failure",failure.Message);
        Assert.True(ioWitness);
        Assert.Equal(entries,Contents(h.Dir)); Assert.Equal(unchanged,Tree(dir)); Assert.Equal(owner,Tree(occupied));
    }

    [Fact]
    public async Task Native_artist_path_preserves_real_mixed_pixels_while_legacy_generator_refuses_rich()
    {
        using var h=new Wave3SliceHarness();
        using var ordinary=Hardware(false); using var rich=Hardware();
        string path=h.PathTo("artist.cbk"),dest=h.PathTo("native-art");
        CookBookArchive.Write(path,ordinary.Manifest,ordinary.Recipes);
        using var opened=CookBookArchive.ReadForNativeItems(path);
        await SetWriter.CookNativeAsync(opened,Options(24),dest,"test:artist");
        using var regular=CookBookArchive.Read(path);
        using var expected=Generator.Generate(regular,Options(24));
        var actual=NativeRows(dest).ToArray();
        Assert.Equal(expected.Assets.Count,actual.Length);
        foreach(var (row,index) in actual.Select((r,i)=>(r.Json,i))) AssertActualAppearance(expected.Assets[index],row,dest);
        Assert.Equal(2,actual.Select(r=>r.Json.GetProperty("canvas").GetProperty("height").GetInt32()).Distinct().Count());
        string richPath=h.PathTo("rich.cbk");
        CookBookArchive.WriteForNativeItems(richPath,rich);
        using var openedRich=CookBookArchive.ReadForNativeItems(richPath);
        Assert.Throws<InvalidOperationException>(()=>Generator.Generate(openedRich,Options(1)));
    }

    private static Dictionary<string,byte[]> FolderEntries(string folder) =>
        Directory.GetFiles(folder,"*",SearchOption.AllDirectories).ToDictionary(
            p=>Path.GetRelativePath(folder,p).Replace('\\','/'), File.ReadAllBytes, StringComparer.Ordinal);

    private static Dictionary<string,byte[]> ZipEntries(string path)
    {
        var result=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        using var zip=ZipFile.OpenRead(path);
        foreach(var entry in zip.Entries.Where(e=>e.Name.Length>0))
        {
            using var input=entry.Open();
            using var bytes=new MemoryStream();
            input.CopyTo(bytes);
            result.Add(entry.FullName,bytes.ToArray());
        }
        return result;
    }

    private static void EqualInventory(IReadOnlyDictionary<string,byte[]> expected,IReadOnlyDictionary<string,byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal),actual.Keys.Order(StringComparer.Ordinal));
        foreach(var (name,bytes) in expected) Assert.Equal(bytes,actual[name]);
    }

    private static void PublicOnly(IReadOnlyDictionary<string,byte[]> files)
    {
        Assert.NotEmpty(files);
        foreach(var (name,bytes) in files)
        {
            Assert.DoesNotContain("nfty/",name,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("set-index",name,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("set.json",name,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".cbk",name,StringComparison.OrdinalIgnoreCase);
            string text=Encoding.UTF8.GetString(bytes);
            foreach(string secret in new[]{Canary,"fixture:parts","game:item","pc:gpu",SetId,
                Seed,"bookDigest","dropRates","exactH","generationPolicy","gameRatesDigest","lineage","private-source.cbk"})
                Assert.DoesNotContain(secret,text,StringComparison.Ordinal);
        }
    }


    private static string Stem(int number) => number.ToString("D4",System.Globalization.CultureInfo.InvariantCulture);

    private static JsonObject ApprovedToken(GeneratedAsset asset, string baseUri)
    {
        // This literal allowlist is intentionally derived from the published frozen example and
        // the independent artist roll, not from a native DTO/projector or the reviewed plan.
        var rows=new JsonArray();
        void Row(string name,JsonNode value)=>rows.Add(new JsonObject { ["trait_type"]=name,["value"]=value });
        bool gpu=asset.RecipeId=="gpu";
        Row("Type",JsonValue.Create(gpu?"GPU":"Case")!);
        if(gpu)
        {
            Row("Cooler",JsonValue.Create(asset.Traits.Single(x=>x.IngredientId=="cooler").VariantId=="long"?"Long":"Short")!);
            Row("Badge",JsonValue.Create(asset.Traits.Any(x=>x.IngredientId=="badge")?"Present":"None")!);
        }
        else Row("Plate",JsonValue.Create("Black")!);
        Row("Tier",JsonValue.Create("Common")!);
        if(gpu) Row("VRAM (GB)",JsonValue.Create(8)!);
        return new JsonObject {
            ["name"]="Clockout #"+asset.SetNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["description"]="Modular PC parts",
            ["image"]=baseUri+Stem(asset.SetNumber)+".png",
            ["attributes"]=rows
        };
    }

    private static GeneratedSet PublicOracle(int count)
    {
        using var stripped=Hardware(false);
        return Generator.Generate(stripped,Options(count));
    }

    private static void AssertExactToken(GeneratedAsset asset, string imageBase, byte[] bytes)
    {
        var actual=JsonNode.Parse(bytes);
        Assert.True(JsonNode.DeepEquals(ApprovedToken(asset,imageBase),actual),
            $"Unapproved token shape or value at logical item {asset.SetNumber}.");
    }

    private static Dictionary<string,byte[]> HeldImages(Func<string,byte[]> readEntry, GeneratedSet oracle)
    {
        var result=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        foreach(var asset in oracle.Assets)
        {
            string leaf=Stem(asset.SetNumber)+".png";
            byte[] bytes=readEntry("images/"+leaf);
            // Public admission may canonicalize the encoding. Assert independently that the
            // held result depicts the real selected art, then compare EVERY held byte at output.
            using var decoded=SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Rgba32>(bytes);
            Assert.Equal(asset.Image.Size,decoded.Size);
            var expected=new SixLabors.ImageSharp.PixelFormats.Rgba32[decoded.Width*decoded.Height];
            var actual=new SixLabors.ImageSharp.PixelFormats.Rgba32[expected.Length];
            asset.Image.CopyPixelDataTo(expected); decoded.CopyPixelDataTo(actual);
            Assert.Equal(expected,actual);
            result.Add(leaf,bytes);
        }
        return result;
    }

    private static void ExactPublicInventory(IReadOnlyDictionary<string,byte[]> files,GeneratedSet oracle,
        IReadOnlyDictionary<string,byte[]> images,string imageBase,bool tokenPinOnly=false)
    {
        // No unexpected entry may hide behind an approved JSON field or non-JSON file name.
        var expected=new HashSet<string>(StringComparer.Ordinal) {"collection.json"};
        Assert.Equal(oracle.Assets.Count,images.Count);
        Assert.Contains(oracle.Assets,a=>a.RecipeId=="gpu");
        Assert.Contains(oracle.Assets,a=>a.RecipeId=="case");
        foreach(var asset in oracle.Assets)
        {
            string stem=Stem(asset.SetNumber);
            string tok=(tokenPinOnly?"":"metadata/")+stem+".json";
            expected.Add(tok);
            AssertExactToken(asset,imageBase,files[tok]);
            if(!tokenPinOnly)
            {
                string art="images/"+stem+".png";
                expected.Add(art);
                Assert.Equal(images[stem+".png"],files[art]);
            }
        }
        var collection=new JsonObject {
            ["name"]="Clockout",["description"]="Modular PC parts",
            ["image"]=imageBase+Stem(oracle.Assets[0].SetNumber)+".png",["symbol"]="CLK"
        };
        Assert.True(JsonNode.DeepEquals(collection,JsonNode.Parse(files["collection.json"])),
            "Collection includes unexpected data or changed visual identity.");
        Assert.Equal(expected.Order(StringComparer.Ordinal),files.Keys.Order(StringComparer.Ordinal));
        PublicOnly(files);
    }

    [Fact]
    public void Exact_token_allowlist_rejects_valid_json_with_an_extra_private_alias_even_if_numeric_trait_remains()
    {
        using var oracle=PublicOracle(48);
        var asset=oracle.Assets.First(a=>a.RecipeId=="gpu");
        const string imageBase="https://example.com/images/";
        var approved=ApprovedToken(asset,imageBase);
        byte[] good=Encoding.UTF8.GetBytes(approved.ToJsonString());
        AssertExactToken(asset,imageBase,good);
        foreach(string unexpected in new[]{"boardW","lengthMm","componentDigest","observed","count","setSize","frequency","rarityPct","report","rate"})
        {
            var modified=approved.DeepClone().AsObject();
            modified[unexpected]=42;
            Assert.Throws<Xunit.Sdk.TrueException>(()=>AssertExactToken(asset,imageBase,Encoding.UTF8.GetBytes(modified.ToJsonString())));
        }
        var extra=approved.DeepClone().AsObject();
        extra["attributes"]!.AsArray().Add(new JsonObject { ["trait_type"]="Private rate",["value"]=5 });
        Assert.Throws<Xunit.Sdk.TrueException>(()=>AssertExactToken(asset,imageBase,Encoding.UTF8.GetBytes(extra.ToJsonString())));
        var stringNumber=approved.DeepClone().AsObject();
        stringNumber["attributes"]!.AsArray()[^1]!["value"]="8";
        Assert.Throws<Xunit.Sdk.TrueException>(()=>AssertExactToken(asset,imageBase,Encoding.UTF8.GetBytes(stringNumber.ToJsonString())));
    }

    [Fact]
    public async Task Literal_public_oracle_agrees_with_real_reviewed_baseline_token_projection_for_all_editions()
    {
        using var h=new Wave3SliceHarness();
        string source=h.PathTo("private-source.cbk"),dir=h.PathTo("private");
        await Cook(h,source,dir,48);
        using var oracle=PublicOracle(48);
        var rows=NativeRows(dir).ToArray();
        for(int i=0;i<rows.Length;i++)
        {
            var item=SetReader.ReadNativeItem(rows[i].Path);
            AssertExactToken(oracle.Assets[i],"https://example.com/images/",SetReader.ProjectNative(item,Public).Token.ToUtf8());
        }
    }

    [Fact]
    public async Task Reviewed_local_and_zip_packages_have_exact_public_bytes_and_are_not_native_inputs()
    {
        using var h=new Wave3SliceHarness();
        string src=h.PathTo("private-source.cbk"), dir=h.PathTo("private"), folder=h.PathTo("local-public"), zip=h.PathTo("public.zip");
        await Cook(h,src,dir,48);
        Assert.Contains(NativeRows(dir),r=>r.Json.GetRawText().Contains(Canary,StringComparison.Ordinal));
        using var oracle=PublicOracle(48);
        const string imageBase="https://example.com/images/";
        var localReq=new NativePublishRequest(NativePackage.Marketplace,Public,folder);
        var zipReq=new NativePublishRequest(NativePackage.Marketplace,Public,zip) { Packed=true };
        var local=await SetExporter.PlanNativeAsync(dir,localReq);
        var archived=await SetExporter.PlanNativeAsync(dir,zipReq);
        var publicView=await SetExporter.PlanNativeAsync(dir,new NativePublishRequest(NativePackage.SealedCritique,Public,h.PathTo("public.tin")));
        var held=HeldImages(local.ReadEntry,oracle);
        EqualInventory(held,HeldImages(archived.ReadEntry,oracle)); EqualInventory(held,HeldImages(publicView.ReadEntry,oracle));
        var receipt=local.Approve(local.DisclosureDigest);
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.WriteNativeAsync(archived,receipt));
        Assert.False(Directory.Exists(folder)); Assert.False(File.Exists(zip));
        Dictionary<string,byte[]> expected=local.Entries.ToDictionary(e=>e.Name,e=>local.ReadEntry(e.Name),StringComparer.Ordinal);
        ExactPublicInventory(expected,oracle,held,imageBase);
        // Change the file AFTER both inventories were held. Publication must use the exact bytes
        // the reviewer saw, not the new bytes at the same source path.
        var media=Directory.GetFiles(Path.Combine(dir,"images"),"*.png").Order(StringComparer.Ordinal).First();
        File.WriteAllBytes(media,[1,7,4]);
        await SetExporter.WriteNativeAsync(local,receipt);
        await SetExporter.WriteNativeAsync(archived,archived.Approve(archived.DisclosureDigest));
        var actual=FolderEntries(folder); var zipped=ZipEntries(zip);
        EqualInventory(expected,actual); EqualInventory(expected,zipped);
        ExactPublicInventory(actual,oracle,held,imageBase);
        ExactPublicInventory(zipped,oracle,held,imageBase);
        foreach(string publicSource in new[]{folder,zip})
        {
            var error=await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadNativeAsync(publicSource));
            Assert.Equal("A working native Set requires set.json.",error.Message);
            var planError=await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(publicSource,localReq with {Destination=h.PathTo("never-created")}));
            Assert.Equal("A working native Set requires set.json.",planError.Message);
        }

        const string pass="local-authorized-critique-example";
        await SetExporter.WriteNativeAsync(publicView,publicView.Approve(publicView.DisclosureDigest),pass);
        string sealedPath=h.PathTo("public.tin");
        var view=SealedSetReader.OpenNativePublic(sealedPath,pass,PublicTarget.OpenSea);
        Assert.Equal(48,view.Tokens.Count);
        Assert.Equal(SealPolicy.ViewOnly,view.Header.Policy);
        var tokenByName=view.Tokens.ToDictionary(t=>t.Name,StringComparer.Ordinal);
        foreach(var asset in oracle.Assets)
        {
            var token=tokenByName["Clockout #"+asset.SetNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)];
            AssertExactToken(asset,imageBase,token.ToUtf8());
        }
        // The authorized test can inspect the exact sealed public payload, not merely a view
        // that happens to leave a private field hidden. Admission still refuses this envelope.
        string plaintext=h.PathTo("public-review.zip");
        using(var stream=File.Create(plaintext)) Seal.ExtractTo(sealedPath,pass,stream);
        ExactPublicInventory(ZipEntries(plaintext),oracle,held,imageBase);
        var nativeError=await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.ReadNativeAsync(sealedPath));
        Assert.Equal("A sealed .tin is view-only, not a working native Set.",nativeError.Message);
        var exportError=await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(sealedPath,localReq with {Destination=h.PathTo("sealed-reexport-refused")}));
        Assert.Equal("View-only seals cannot be re-exported.",exportError.Message);
    }

    private sealed class Recorder : IPinningService
    {
        public string Provider => "in-process-test";
        internal readonly List<(string Cid,Dictionary<string,byte[]> Files)> Sent=[];
        public Task<PinningStatus> StatusAsync(CancellationToken cancellationToken=default) =>
            Task.FromResult(new PinningStatus(true,Provider,"ready","local recorder"));
        public Task<string> AddFolderAsync(string folder,string label,IProgress<PinProgress>? progress=null,
            CancellationToken cancellationToken=default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var files=FolderEntries(folder);
            // A syntactically valid deterministic CIDv0 for this in-process fixture. No resolver.
            var cid="QmYwAPJzv5CZsnAzt8auVZRnGi2C3W1Ppt9sPbjqvi7Z"+(char)('A'+Sent.Count)+"B";
            Sent.Add((cid,files)); return Task.FromResult(cid);
        }
        public Task<bool> RemoveAsync(string cid,CancellationToken cancellationToken=default) => Task.FromResult(true);
    }

    [Fact]
    public async Task In_process_pins_capture_every_byte_and_link_exactly_the_approved_media()
    {
        using var h=new Wave3SliceHarness();
        string source=h.PathTo("private-source.cbk"),dir=h.PathTo("private"),outDir=h.PathTo("ipfs-local");
        await Cook(h,source,dir,48);
        using var oracle=PublicOracle(48);
        var recorder=new Recorder();
        var request=new NativePublishRequest(NativePackage.Marketplace,new PublicProfile(PublicTarget.OpenSea),outDir);
        var plan=await MarketplaceUpload.PlanNativeAsync(dir,request,recorder);
        Assert.Empty(recorder.Sent); Assert.False(Directory.Exists(outDir));
        var approved=plan.Approve(plan.DisclosureDigest);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>MarketplaceUpload.UploadNativeAsync(plan,approved,recorder,new(true)));
        Assert.Empty(recorder.Sent); Assert.False(Directory.Exists(outDir));
        var images=HeldImages(plan.ReadEntry,oracle);
        string changed=Directory.GetFiles(Path.Combine(dir,"images"),"*.png").First();
        File.WriteAllBytes(changed,[2,6,3]); // the package already holds the reviewed originals
        var result=await MarketplaceUpload.UploadNativeAsync(plan,approved,recorder);
        Assert.Equal(2,recorder.Sent.Count); // image folder and metadata folder; no fabricated models
        var pinnedArt=Assert.Single(recorder.Sent,x=>x.Cid==result.ImageCid);
        var pinnedMetadata=Assert.Single(recorder.Sent,x=>x.Cid==result.MetadataCid);
        foreach(var pin in recorder.Sent) PublicOnly(pin.Files);
        EqualInventory(images,pinnedArt.Files);
        string imageBase=$"ipfs://{result.ImageCid}/";
        ExactPublicInventory(pinnedMetadata.Files,oracle,images,imageBase,tokenPinOnly:true);
        var local=FolderEntries(outDir);
        ExactPublicInventory(local,oracle,images,imageBase);
        int tokenCount=0;
        foreach(var (name,bytes) in pinnedMetadata.Files)
        {
            using var doc=JsonDocument.Parse(bytes);
            if(!doc.RootElement.TryGetProperty("attributes",out _))
            {
                Assert.Equal("collection.json",name);
                Assert.Equal(bytes,local[name]); continue;
            }
            tokenCount++;
            string stem=Path.GetFileNameWithoutExtension(name);
            Assert.Equal($"ipfs://{result.ImageCid}/{stem}.png",doc.RootElement.GetProperty("image").GetString());
            Assert.Contains(local,p=>p.Key.EndsWith("/"+name,StringComparison.Ordinal) && p.Value.AsSpan().SequenceEqual(bytes));
        }
        Assert.Equal(48,tokenCount);
    }

    [Fact]
    public async Task Private_rate_reports_keep_generation_sample_and_game_scope_distinct()
    {
        using var h=new Wave3SliceHarness();
        string src=h.PathTo("source.cbk"),dir=h.PathTo("first"),final=h.PathTo("next");
        await Cook(h,src,dir,512);
        await SetWriter.ExtendNativeAsync(src,dir,final,Additional(32),Pool());
        var chosen=NativeRows(final).First(r=>LongBare(r.Json));
        int edition=chosen.Json.GetProperty("setNumber").GetInt32();
        File.Delete(src);
        string single=NativeRateReport.RenderItem(chosen.Path);
        string assembled=await NativeRateReport.RenderSetItemAsync(final,edition);
        foreach(string report in new[]{single,assembled})
        {
            Assert.Contains("Generation |",report,StringComparison.Ordinal);
            Assert.Contains("  rate=exact 0.0625",report,StringComparison.Ordinal);
            Assert.Contains("Observed |",report,StringComparison.Ordinal);
            Assert.Contains("count/size=33/544",report,StringComparison.Ordinal);
            Assert.Contains("Game |",report,StringComparison.Ordinal);
            Assert.Contains("pool=\"fixture:parts\"; revision=1;",report,StringComparison.Ordinal);
            Assert.Contains("rate=exact 0.05",report,StringComparison.Ordinal);
        }
        using var artist=Hardware(false);
        string artistPath=h.PathTo("artist.cbk"),art=h.PathTo("art");
        CookBookArchive.Write(artistPath,artist.Manifest,artist.Recipes);
        using var book=CookBookArchive.ReadForNativeItems(artistPath);
        await SetWriter.CookNativeAsync(book,Options(1),art,"test:art");
        var plain=NativeRateReport.RenderItem(Assert.Single(NativeRows(art)).Path);
        Assert.Contains("unavailable; reason=\"noDefinitionKey\"",plain,StringComparison.Ordinal);
        Assert.DoesNotContain("rate=", plain[plain.IndexOf("Game |",StringComparison.Ordinal)..],StringComparison.Ordinal);
    }
}
