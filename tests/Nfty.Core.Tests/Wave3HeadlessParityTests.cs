using System.Text.Json;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish.Community;
using Nfty.Core.Stats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class Wave3HeadlessParityTests
{
    [Fact]
    public async Task Current_ordinary_archive_and_exact_mixed_canvas_seed_have_a_real_generation_oracle()
    {
        using var control = await CookBookArchive.ReadAsync(RepoFile("tests","fixtures","v4","Mixed.cbk"));
        Assert.Null(control.Manifest.ItemMetadata);
        using var ordinary = Generator.Generate(control,Options(4));
        Assert.Equal(4, ordinary.Assets.Count);

        using var h = new Wave3SliceHarness();
        using var art = Hardware(rich:false);
        string path=h.PathTo("art.cbk");
        CookBookArchive.Write(path,art.Manifest,art.Recipes);
        using var archive=CookBookArchive.Read(path);
        Assert.Equal(Digest(path),archive.SourceSha256);
        using var materialized=await Generator.GenerateAsync(archive,Options(512));
        int longBare=0, i=0;
        foreach(var streamed in Generator.GenerateStreaming(archive,Options(512)))
        {
            using (streamed)
            {
                var a=materialized.Assets[i++];
                Assert.Equal(a.Dna,streamed.Dna);
                Assert.Equal(a.RecipeId,streamed.RecipeId);
                Assert.Equal(64,a.Image.Width);
                Assert.Equal(a.RecipeId=="gpu" ? 32 : 64,a.Image.Height);
                Assert.Equal(a.Image.Size,streamed.Image.Size);
                var left=new Rgba32[a.Image.Width*a.Image.Height];
                var right=new Rgba32[left.Length];
                a.Image.CopyPixelDataTo(left);
                streamed.Image.CopyPixelDataTo(right);
                Assert.Equal(left,right);
                if (a.RecipeId=="gpu" && a.Traits.Any(t=>t.IngredientId=="cooler" && t.VariantId=="long")
                    && a.AbsentLayers.Any(t=>t.IngredientId=="badge")) longBare++;
            }
        }
        // This fixture must distinguish empty, mirrored and transposed renders.
        var sample=materialized.Assets.First(a=>a.RecipeId=="gpu" && a.AbsentLayers.Count>0);
        Assert.Contains(new[]{sample.Image[1,1],sample.Image[2,1]},px=>px.A!=0);
        Assert.Equal((byte)0,sample.Image[sample.Image.Width-2,1].A);
        Assert.NotEqual((byte)0,sample.Image[sample.Image.Width-2,sample.Image.Height-3].A);
        Assert.Equal(512,i);
        Assert.Equal(31,longBare);
    }

    [Fact]
    public void Constructed_twenty_event_fixture_is_not_a_seeded_generation_claim()
    {
        var fixture=Fixture("observed.expected.json");
        Assert.True(fixture.GetProperty("constructedNotSeeded").GetBoolean());
        using var art=Hardware(false);
        var observations=fixture.GetProperty("rows").EnumerateArray().SelectMany(row =>
        {
            string id=row.GetProperty("recipe").GetString()!;
            var layers=id=="case" ? new ExactLayerSelection[] {new("plate","black")}
                : new ExactLayerSelection[] {new("cooler", row.GetProperty("selected").GetProperty("cooler").GetString()),
                    new("badge",row.GetProperty("selected").TryGetProperty("badge",out var badge) ? badge.GetString():null)};
            return Enumerable.Repeat(new SelectionObservation(id,layers),row.GetProperty("count").GetInt32());
        });
        var counted=ObservedSelections.Count("constructed-20",observations);
        var rates=new NativeRateCalculator(PeekedCookBook.Of(art),false).Snapshot("gpu",
            [new("cooler","long"),new("badge",null)],counted,Target,Pool());
        Assert.Equal(2,rates.Observed.Count);
        Assert.Equal(20,rates.Observed.SetSize);
        Assert.Equal(1d/16,rates.Generation.Probability);
        Assert.Equal(1m/20,Assert.Single(rates.Game).Probability);
    }

    [Fact]
    public void Actual_hardware_and_medical_fixture_graphs_validate_before_testing_native_IO()
    {
        using var hw=Hardware();
        var hardware=ItemResolver.Prepare(PeekedCookBook.Of(hw));
        Assert.True(hardware.Result is not null,string.Join("; ",hardware.Diagnostics));
        var resolved=hardware.Result!.Resolve("gpu",[new("cooler","long"),new("badge",null)],requireExactColors:true);
        Assert.True(resolved.Result is not null,string.Join("; ",resolved.Diagnostics));
        Assert.Equal(Target,resolved.Result!.Item.Key);
        using var med=Medical();
        var medical=ItemResolver.Prepare(PeekedCookBook.Of(med));
        Assert.True(medical.Result is not null,string.Join("; ",medical.Diagnostics));
        var outcome=medical.Result!.Resolve("afak",[new("pouch","zip")],requireExactColors:true);
        Assert.True(outcome.Result is not null,string.Join("; ",outcome.Diagnostics));
        var actual=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(outcome.Result!.Item.Components,Json.Options));
        var expected=System.Text.Json.Nodes.JsonNode.Parse(Fixture("medical.expected.json").GetProperty("components").GetRawText());
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(expected,actual));
    }
    private static async Task AssertOrdinaryReadExtendExport(Wave3SliceHarness h)
    {
        var ordinary=WriteOrdinaryWorkingSet(h,"ordinary-working");
        using(var opened=SetReader.ReadCurrent(ordinary)) Assert.Equal(4,opened.Items.Count);
        string grown=h.PathTo("grown");
        var before=Tree(ordinary);
        var extended=await SetWriter.ExtendCurrentAsync(h.PathTo("ordinary-working.cbk"),ordinary,grown,Options(1));
        Assert.Equal(5,extended.Count);
        Assert.Equal(before,Tree(ordinary));
        using(var opened=await SetReader.ReadCurrentAsync(grown)) Assert.Equal(5,opened.Items.Count);
        var request=new Nfty.Core.Publish.NativePublishRequest(Nfty.Core.Publish.NativePackage.AssetPack,Public,h.PathTo("ordinary-export"));
        var plan=await Nfty.Core.Publish.SetExporter.PlanNativeAsync(grown,request);
        Assert.Contains(plan.Entries,e=>e.Name=="nfty/0005.json");
        var allowed=await Nfty.Core.Publish.SetExporter.WriteNativeAsync(plan,plan.Approve(plan.DisclosureDigest));
        Assert.True(File.Exists(allowed) || Directory.Exists(allowed));
    }

    private static async Task AssertOrdinaryCanBeginShare(Wave3SliceHarness h,Community.FakeGitHub handler,GitHubShareClient client,
        GitHubUser user,ShareRequest request,CommunityEndpoints ends)
    {
        var ordinary=CurrentSetFixture.ExtractPreCutoverCommunity(h.PathTo("historical-share"));
        using var stopAfterFirst=new CancellationTokenSource();
        handler.On(HttpMethod.Get,"/repos/test/nfty-public",_=>{
            stopAfterFirst.Cancel(); throw new OperationCanceledException(stopAfterFirst.Token);
        });
        var ordinaryRequest=request with { SetPath=ordinary };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>{ await CommunityShare.RunAsync(client,
            user,ordinaryRequest,ends,h.PathTo("ordinary-stage"),null,stopAfterFirst.Token,[]); });
        var first=Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get,first.Method);
        Assert.Equal("/repos/test/nfty-public",first.Path);
        handler.AssertAllConsumed();
    }

    [Fact]
    public async Task Ordinary_positive_controls_really_read_extend_export_and_reach_only_the_fake_gallery()
    {
        using var h=new Wave3SliceHarness();
        await AssertOrdinaryReadExtendExport(h);
        using var handler=new Community.FakeGitHub();
        using var http=handler.Client();
        var ends=Community.FakeGitHub.Staging;
        var client=new GitHubShareClient(http,"offline",ends);
        var user=new GitHubUser(1,"test",DateTimeOffset.UnixEpoch);
        var request=new ShareRequest("",false,null,false,"Hardware","Native-test fixture",[],null,false);
        await AssertOrdinaryCanBeginShare(h,handler,client,user,request,ends);

        // Exercise the exact independent decode routine on genuine persisted ordinary media too.
        using var ordinarySource=CookBookArchive.Read(h.PathTo("ordinary-working.cbk"));
        using var rendered=Generator.Generate(ordinarySource,Options(4));
        foreach(var asset in rendered.Assets)
            AssertPixels(asset.Image,Path.Combine(h.PathTo("ordinary-working"),"images",
                asset.SetNumber.ToString("D4",System.Globalization.CultureInfo.InvariantCulture)+".png"));
    }

    [Fact]
    public async Task Sync_async_and_direct_stream_obey_accepted_selection_and_pinned_preview()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        var path=h.PathTo("hw.cbk");
        await CookBookArchive.WriteForNativeItemsAsync(path,authored);
        using var book=CookBookArchive.ReadForNativeItems(path);
        var opts=Options(32);
        var left=h.PathTo("sync"); var right=h.PathTo("async");
        SetWriter.CookNative(book,opts,left,SetId,Pool());
        await SetWriter.CookNativeAsync(book,opts,right,SetId,Pool());
        Assert.Equal(Tree(left),Tree(right));
        var disk=NativeRows(left).Select(r=>r.Json).ToArray();
        Assert.Equal(32,disk.Length);
        int i=0;
        foreach(var asset in Generator.GenerateNativeStreaming(book,opts,default))
        {
            using(asset)
            {
                var row=disk[i++];
                Assert.Equal(asset.SetNumber,row.GetProperty("setNumber").GetInt32());
                Assert.Equal(asset.Dna,row.GetProperty("dna").GetString());
                Assert.Equal(asset.RecipeId,row.GetProperty("recipe").GetString());
                var layers=Selection(row);
                var recipe=book.Recipes.Single(r=>r.Manifest.Id==asset.RecipeId);
                Assert.Equal(recipe.Manifest.LayerOrder,layers.Select(l=>l.IngredientId));
                foreach(var layer in layers)
                {
                    if(layer.VariantId is null)
                        Assert.Contains(asset.AbsentLayers,x=>x.IngredientId==layer.IngredientId);
                    else
                        Assert.Contains(asset.Traits,x=>x.IngredientId==layer.IngredientId && x.VariantId==layer.VariantId);
                }
                var request=new ItemSelectionRequest(1,Digest(path),asset.RecipeId,layers);
                var preview=ItemResolver.Preview(book,request);
                Assert.NotNull(preview.Result);
                var nativeItem=row.GetProperty("item");
                var expected=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(preview.Result!.Item,Json.Options));
                Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(expected,
                    System.Text.Json.Nodes.JsonNode.Parse(nativeItem.GetRawText())));
                var wrong=ItemResolver.Preview(book,request with { BookDigest=new string('a',64) });
                Assert.Null(wrong.Result);
                Assert.Contains(wrong.Diagnostics,d=>d.Code=="selection.source");
            }
        }
        Assert.Equal(disk.Length,i);
        Assert.Contains(AuthoringContract.Pending,
            Assert.Throws<InvalidDataException>(()=>CookBookArchive.Read(path)).Message,StringComparison.Ordinal);
        var failed=h.PathTo("unsaved");
        var error=Assert.Throws<InvalidDataException>(()=>SetWriter.CookNative(authored,opts,failed,SetId));
        Assert.Contains("Native cook requires a verified saved archive snapshot.",error.Message,StringComparison.Ordinal);
        // Same source recipe, options, inputs and path work immediately after an authenticated read.
        SetWriter.CookNative(book,opts,h.PathTo("verified-positive"),SetId);
        Assert.False(Directory.Exists(failed));
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task Interrupted_initial_cook_cleans_its_stage_without_touching_neighbors(bool async,bool cancel)
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        string src=h.PathTo("source.cbk"),output=h.PathTo("new-set");
        CookBookArchive.WriteForNativeItems(src,authored);
        using var book=CookBookArchive.ReadForNativeItems(src);
        Directory.CreateDirectory(h.PathTo("other-set"));
        File.WriteAllText(Path.Combine(h.PathTo("other-set"),"keep"),"preexisting bytes");
        var paths=Contents(h.Dir);
        var hashes=Tree(h.Dir);
        using var stop=new CancellationTokenSource();
        int afterFirst=0;
        bool observedStagedPayload=false;
        var callback=new Callback(p=>
        {
            if(p.Completed < 1 || p.Completed >= p.Total) return;
            Interlocked.Increment(ref afterFirst);
            Assert.False(Directory.Exists(output));
            Assert.False(File.Exists(output));
            // The requested output did not yet exist, but at least one actual asset has been
            // rendered and persisted in a new sibling stage. A progress-only stub cannot pass.
            var stage=Assert.Single(Directory.EnumerateDirectories(h.Dir),p=>!paths.Contains(Path.GetRelativePath(h.Dir,p)));
            var stagedImages=Directory.EnumerateFiles(stage,"*.png",SearchOption.AllDirectories).ToArray();
            Assert.NotEmpty(stagedImages);
            using var decoded=Image.Load<Rgba32>(stagedImages[0]);
            var pixels=new Rgba32[decoded.Width*decoded.Height];
            decoded.CopyPixelDataTo(pixels);
            Assert.Contains(pixels,px=>px.A!=0);
            observedStagedPayload=true;
            if(cancel) stop.Cancel(); else throw new IOException("injected staged-output failure");
        });
        async Task Act()
        {
            if(async) await SetWriter.CookNativeAsync(book,Options(16),output,SetId,progress:callback,ct:stop.Token);
            else SetWriter.CookNative(book,Options(16),output,SetId,progress:callback,ct:stop.Token);
        }
        if(cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Act);
        else
        {
            var error=await Assert.ThrowsAnyAsync<IOException>(Act);
            Assert.Contains("injected staged-output failure",error.Message);
        }
        Assert.True(afterFirst>0);
        Assert.True(observedStagedPayload);
        Assert.Equal(paths,Contents(h.Dir));
        Assert.Equal(hashes,Tree(h.Dir));
        SetWriter.CookNative(book,Options(2),output,SetId);
        Assert.Equal(2,SetReader.ReadNative(output).Count);

        // Now try the exact same requested output when it already contains useful content.
        string sentinel=Path.Combine(output,"operator.note");
        File.WriteAllText(sentinel,"keep my existing directory");
        var beforePaths=Contents(h.Dir); var beforeBytes=Tree(h.Dir);
        int reports=0; var observer=new Callback(_=>reports++);
        async Task CookIntoExisting()
        {
            if(async) await SetWriter.CookNativeAsync(book,Options(2),output,SetId,progress:observer);
            else SetWriter.CookNative(book,Options(2),output,SetId,progress:observer);
        }
        var exists=await Assert.ThrowsAsync<IOException>(CookIntoExisting);
        Assert.Contains("Native cook requires a new destination.",exists.Message,StringComparison.Ordinal);
        Assert.Equal(0,reports);
        Assert.Equal(beforePaths,Contents(h.Dir)); Assert.Equal(beforeBytes,Tree(h.Dir));
    }

    [Fact]
    public async Task Prior_public_reader_extend_and_asset_pack_routes_refuse_native_only_output_without_writes()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        string src=h.PathTo("source.cbk"),dir=h.PathTo("working"),outDir=h.PathTo("public");
        CookBookArchive.WriteForNativeItems(src,authored);
        using var book=CookBookArchive.ReadForNativeItems(src);
        SetWriter.CookNative(book,Options(4),dir,SetId);
        var options=Nfty.Core.Publish.ExportOptions.For(Nfty.Core.Publish.ExportPreset.AssetPack);
        await AssertOrdinaryReadExtendExport(h);
        var before=Tree(h.Dir); var paths=Contents(h.Dir);
        var legacy=Assert.Throws<CorruptSetException>(()=>{ using var _=SetReader.Read(dir); });
        var summary=SetReader.SummarizeCurrent(dir);
        var fromAsync=await SetReader.SummarizeCurrentAsync(dir);
        Assert.Equal(5,summary.NextNumber);
        using(var native=SetReader.ReadCurrent(dir))Assert.Equal(native.Items.Select(i=>i.Dna),summary.Dnas);
        Assert.Equal(summary.Dnas,fromAsync.Dnas);
        var publish=await Assert.ThrowsAsync<CorruptSetException>(async()=>{ await Nfty.Core.Publish.SetExporter.ExportAsync(dir,outDir,options); });
        foreach(var ex in new[]{legacy,publish})
            Assert.Contains("This operation does not support the native item payload format.",ex.Message,StringComparison.Ordinal);
        Assert.Equal(before,Tree(h.Dir)); Assert.Equal(paths,Contents(h.Dir));
    }

    [Fact]
    public async Task Portable_recipe_and_nested_ingredient_keep_their_referenced_schemas_and_approved_import_is_atomic()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        var path=h.PathTo("src.cbk");
        CookBookArchive.WriteForNativeItems(path,authored);
        using var source=CookBookArchive.ReadForNativeItems(path);
        // Portable exports own their independent rasters, including the reopened copies.
        using var gpu=PortableAssetEdits.ExtractRecipe(source,"gpu");
        using var cooler=PortableAssetEdits.ExtractIngredient(source,"gpu","cooler");
        var recipePath=h.PathTo("gpu.rcp"); var layerPath=h.PathTo("cooler.igt");
        await RecipeArchive.WriteForNativeItemsAsync(recipePath,gpu);
        IngredientArchive.WriteForNativeItems(layerPath,cooler);
        using var recipe=RecipeArchive.ReadForNativeItems(recipePath);
        using var ingredient=await IngredientArchive.ReadForNativeItemsAsync(layerPath);
        Assert.Contains("pc:gpu",ingredient.Manifest.ItemMetadata!.Schemas!.Keys);
        Assert.Equal(new[]{"game:item","pc:gpu"},recipe.Manifest.ItemMetadata!.Schemas!.Keys.Order(StringComparer.Ordinal).ToArray());
        var recipientBlock=source.Manifest.ItemMetadata! with { Schemas = new Dictionary<string,ComponentSchema> {
            ["game:item"]=source.Manifest.ItemMetadata!.Schemas!["game:item"] }};
        var dest=new LoadedCookBook { Manifest=source.Manifest with {
                ItemMetadata=recipientBlock, RecipeOrder=["case"], RecipeWeights=new Dictionary<string,double>{["case"]=1}},
            Recipes=[source.Recipes.Single(r=>r.Manifest.Id=="case")] };
        var before=JsonSerializer.Serialize(PeekedCookBook.Of(dest),Json.Options);
        var missing=PortableAssetEdits.MissingSchemas(dest,recipe);
        Assert.Equal(new[]{"pc:gpu"},missing);
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportRecipe(dest,recipe,1,[]));
        var conflicting=new LoadedCookBook {Manifest=dest.Manifest with { ItemMetadata=recipientBlock with {
            Schemas=new Dictionary<string,ComponentSchema>(recipientBlock.Schemas!) {
                ["pc:gpu"]=recipe.Manifest.ItemMetadata!.Schemas!["pc:gpu"] with { Version=2 }}}},Recipes=dest.Recipes};
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportRecipe(conflicting,recipe,1,missing));
        var imported=PortableAssetEdits.ImportRecipe(dest,recipe,1,missing);
        Assert.Equal(before,JsonSerializer.Serialize(PeekedCookBook.Of(dest),Json.Options));
        var savedPath=h.PathTo("imported.cbk");
        CookBookArchive.WriteForNativeItems(savedPath,imported);
        using var saved=CookBookArchive.ReadForNativeItems(savedPath);
        var selected=new ItemSelectionRequest(1,Digest(savedPath),"gpu",[new("cooler","long"),new("badge",null)]);
        var preview=ItemResolver.Preview(saved,selected);
        Assert.Equal(Target,preview.Result?.Item.Key);
        Assert.Equal("selection.source",Assert.Single(ItemResolver.Preview(saved,selected with { BookDigest=Digest(path) }).Diagnostics).Code);
    }

    [Fact]
    public async Task Community_refuses_internal_native_before_even_the_first_fake_request_or_staging_root()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        string path=h.PathTo("input.cbk"),dir=h.PathTo("private-native"),stage=h.PathTo("never-created");
        CookBookArchive.WriteForNativeItems(path,authored);
        using var source=CookBookArchive.ReadForNativeItems(path);
        SetWriter.CookNative(source,Options(3),dir,SetId);
        var paths=Contents(h.Dir); var hashes=Tree(h.Dir);
        using var handler=new Community.FakeGitHub();
        using var http=handler.Client();
        var ends=Community.FakeGitHub.Staging;
        var client=new GitHubShareClient(http,"test-no-real-credential",ends);
        var request=new ShareRequest(dir,false,null,false,"Hardware","Native-test fixture",[],null,false);
        Assert.Null(CommunityShare.ListingProblem(request.Name,request.Description,request.Tags));
        var user=new GitHubUser(1,"test",DateTimeOffset.UnixEpoch);
        var ex=await Assert.ThrowsAsync<CommunityException>(async()=> { await CommunityShare.RunAsync(client,
            user,request,ends,stage,null,default,[]); });
        Assert.Equal("This native item Set cannot be shared with the community gallery yet.",ex.Message);
        Assert.Empty(handler.Requests);
        Assert.Equal(paths,Contents(h.Dir));
        Assert.Equal(hashes,Tree(h.Dir));
        Assert.False(Directory.Exists(stage));

        // Identical identity, listing, test-only HTTP client and options. An ordinary working Set reaches
        // scanning; stop at its first scripted fake request, without any remote transport.
        await AssertOrdinaryCanBeginShare(h,handler,client,user,request,ends);
    }

    [Fact]
    public void Changing_only_private_component_bytes_changes_definition_but_not_pixels_or_visual_DNA()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        string oldPath=h.PathTo("original.cbk"),newPath=h.PathTo("edited.cbk");
        CookBookArchive.WriteForNativeItems(oldPath,authored);
        using var saved=CookBookArchive.ReadForNativeItems(oldPath);
        var replacement=JsonSerializer.Deserialize<ItemMetadataBlock>(
            """{"values":{"pc:gpu":{"fans":3,"lengthMm":286}}}""",Json.Options)!;
        var draft=MetadataEdits.Apply(saved,new ItemEditRequest(1,[new("/recipes/gpu/ingredients/cooler/variants/long",replacement)]));
        CookBookArchive.WriteForNativeItems(newPath,draft);
        using var changed=CookBookArchive.ReadForNativeItems(newPath);
        Assert.NotEqual(saved.SourceSha256,changed.SourceSha256);
        var exact=new ItemSelectionRequest(1,saved.SourceSha256!,"gpu",[new("cooler","long"),new("badge",null)]);
        Assert.Equal(Target,ItemResolver.Preview(saved,exact).Result?.Item.Key);
        Assert.Null(ItemResolver.Preview(changed,exact).Result);
        var newKey=ItemResolver.Preview(changed,exact with { BookDigest=changed.SourceSha256! }).Result?.Item.Key;
        Assert.NotNull(newKey); Assert.NotEqual(Target.ComponentDigest,newKey!.ComponentDigest);
        var left=h.PathTo("old-set"); var right=h.PathTo("new-set");
        SetWriter.CookNative(saved,Options(32),left,SetId);
        SetWriter.CookNative(changed,Options(32),right,SetId);
        Assert.Equal(Tree(Path.Combine(left,"images")),Tree(Path.Combine(right,"images")));
        Assert.Equal(NativeRows(left).Select(r=>r.Json.GetProperty("dna").GetString()).ToArray(),
            NativeRows(right).Select(r=>r.Json.GetProperty("dna").GetString()).ToArray());
    }
}
