using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Ipfs;
using Nfty.Core.Publish.Profiles;
using Nfty.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public class CorePublishAuditTests : IDisposable
{
    private readonly Wave3SliceHarness h=new();
    public void Dispose()=>h.Dispose();
    private string Temp()=>Directory.CreateDirectory(h.PathTo(Guid.NewGuid().ToString("N"))).FullName;
    private string Source(string name="Collection",bool modeled=false)
    {
        var canvas=new Dimensions(16,16);
        var body=Wave3SliceHarness.Layer("body","Body",canvas,null,("red","Red",null),("blue","Blue",null));
        var hat=Wave3SliceHarness.Layer("hat","Hat",canvas,null,("cap","Cap",null));
        using var book=new LoadedCookBook{Manifest=new("id","Book",canvas,new(name,"description","SYM"),
                new Dictionary<string,double>{{"r",1}}),Recipes=[new(){Manifest=new("r","Recipe",["body","hat"],[],
                    AbsentPercent:new Dictionary<string,double>{{"hat",100}}),Ingredients=[body,hat]}]};
        string src=h.PathTo(Guid.NewGuid().ToString("N"));CurrentSetFixture.Save(book,src+".cbk");
        SetWriter.CookCurrent(src+".cbk",new(1,"seed",EnforceUniqueDna:false),src,modelerFactory:modeled?Modeler:null);
        return src;
    }
    private static IAssetModeler Modeler(LoadedCookBook book,SetModels? _)=>new SetModeler(book,new RiseOptions{Format=ModelFormat.Glb});
    private NativePublishRequest R(NativePackage package=NativePackage.AssetPack)=>new(package,new(PublicTarget.OpenSea){Files=new("token-id",1)},h.PathTo(Guid.NewGuid().ToString("N")));
    private static string Write(string src,NativePublishRequest req)=>CurrentSetFixture.Commit(CurrentSetFixture.Review(src,req));
    private async Task<UploadResult> Upload(IPinningService service,string? target=null,CancellationToken ct=default)
    {
        var req=R(NativePackage.Marketplace);if(target is not null)req=req with{Destination=target};
        var plan=await MarketplaceUpload.PlanNativeAsync(Source(),req,service,ct);
        return await MarketplaceUpload.UploadNativeAsync(plan,plan.Approve(plan.DisclosureDigest),service,ct);
    }

    [Fact]
    public void Reexport_refuses_nonempty_destination_without_removing_private_or_user_files()
    {
        string source=Source();var req=R();var dest=Write(source,req);File.WriteAllText(Path.Combine(dest,"notes.txt"),"mine");
        var before=Wave3SliceHarness.Tree(dest);Assert.Throws<InvalidDataException>(()=>Write(source,req with{Package=NativePackage.Marketplace}));
        Assert.Equal(before,Wave3SliceHarness.Tree(dest));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("CON")]
    [InlineData("trailing. ")]
    public void A_collection_name_is_data_and_cannot_choose_the_output_path(string name)
    {
        string output=Temp();string dest=Path.Combine(output,"chosen");
        var result=Write(Source(name),R() with{Destination=dest});
        Assert.Equal(Path.GetFullPath(output),Path.GetDirectoryName(result));Assert.Equal("chosen",Path.GetFileName(result));
        using var view=SetReader.ReadCurrent(result);Assert.Equal(name,view.Manifest.Name);Assert.True(File.Exists(Path.Combine(result,"set.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unlisted_alternate_formats_stay_in_the_working_folder_but_never_become_approved_media(bool packed)
    {
        string src=Source();Directory.CreateDirectory(Path.Combine(src,"images","hi-res"));
        File.WriteAllText(Path.Combine(src,"images","hi-res","0001.webp"),"alternate");
        File.WriteAllText(Path.Combine(src,"images","0001.webp"),"same-directory-alternate");
        var before=Wave3SliceHarness.Tree(src);var req=R(NativePackage.ImagesOnly) with{Packed=packed};
        var p=CurrentSetFixture.Review(src,req);Assert.Equal(["images/1.png"],p.Entries.Select(e=>e.Name));
        string path=CurrentSetFixture.Commit(p);byte[] image;
        if(packed){using var zip=ZipFile.OpenRead(path);var member=Assert.Single(zip.Entries);Assert.Equal("images/1.png",member.FullName);
            using var stream=member.Open();using var bytes=new MemoryStream();stream.CopyTo(bytes);image=bytes.ToArray();}
        else {Assert.Single(Directory.GetFiles(path,"*",SearchOption.AllDirectories));image=File.ReadAllBytes(Path.Combine(path,"images","1.png"));}
        using var a=Image.Load<Rgba32>(Path.Combine(src,"images","0001.png"));using var b=Image.Load<Rgba32>(image);
        Assert.Equal(a.Size,b.Size);for(int y=0;y<a.Height;y++)for(int x=0;x<a.Width;x++)Assert.Equal(a[x,y],b[x,y]);
        Assert.Equal(before,Wave3SliceHarness.Tree(src));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_pack_preserves_the_actual_existing_manifest_and_verified_index(bool async)
    {
        string src=Source(),occupied=Temp();var before=Wave3SliceHarness.Tree(src);
        if(async)await Assert.ThrowsAsync<IOException>(()=>SetWriter.PackCurrentAsync(src,occupied));else Assert.Throws<IOException>(()=>SetWriter.PackCurrent(src,occupied));
        Assert.Empty(Directory.GetFileSystemEntries(occupied));Assert.Equal(before,Wave3SliceHarness.Tree(src));
        Assert.Equal(2,SetReader.SummarizeCurrent(src).NextNumber);Assert.False(File.Exists(Path.Combine(src,"nfty","0002.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wrong_identity_number_kind_is_corruption_with_canonical_filename_only(bool async)
    {
        string src=Source(),file=Path.Combine(src,"nfty","0001.json");
        var row=JsonNode.Parse(File.ReadAllBytes(file))!;row["setNumber"]="not a number";File.WriteAllText(file,row.ToJsonString());
        var ex=async?await Assert.ThrowsAsync<InvalidDataException>(()=>SetReader.SummarizeCurrentAsync(src)):
            Assert.Throws<InvalidDataException>(()=>SetReader.SummarizeCurrent(src));
        Assert.Contains("nfty/0001.json",ex.Message);Assert.Contains("setNumber",ex.Message);
        Assert.DoesNotContain(src,ex.ToString(),StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_absence_survives_fresh_extension_and_unsupported_historical_metadata_is_never_backfilled(bool async)
    {
        string src=Source();var before=Wave3SliceHarness.Tree(src);var oldToken=CurrentSetFixture.PublicToken(src,1);
        string dest=h.PathTo("combined");var options=new GenerateOptions(1,"more",EnforceUniqueDna:false);
        if(async)await SetWriter.ExtendCurrentAsync(src+".cbk",src,dest,options);else SetWriter.ExtendCurrent(src+".cbk",src,dest,options);
        using var view=SetReader.ReadCurrent(dest);Assert.Equal(2,view.Items.Count);
        foreach(var item in view.Items){
            Assert.Contains(item.Native!.Selection,r=>r.IngredientId=="hat"&&r.VariantId==null);
            Assert.Contains(item.Rarity,r=>r.Trait_type=="Hat"&&r.Value=="None"&&r.RarityPct==100);
        }
        Assert.Contains(view.Manifest.Rarity,r=>r.Trait_type=="Hat"&&r.Value=="None"&&r.RarityPct==100);
        Assert.Equal(oldToken,CurrentSetFixture.PublicToken(dest,1));Assert.Equal(before,Wave3SliceHarness.Tree(src));
        string header=Path.Combine(src,"set.json");var node=JsonNode.Parse(File.ReadAllBytes(header))!.AsObject();
        node["metadataShape"]=1;File.WriteAllText(header,node.ToJsonString());var refused=Wave3SliceHarness.Tree(src);string bad=h.PathTo("refused");
        var ex=async?await Record.ExceptionAsync(()=>SetWriter.ExtendCurrentAsync(src+".cbk",src,bad,options)):
            Record.Exception(()=>SetWriter.ExtendCurrent(src+".cbk",src,bad,options));
        Assert.NotNull(ex);Assert.True(ex is InvalidDataException or CorruptSetException);
        Assert.Equal(refused,Wave3SliceHarness.Tree(src));Assert.False(Path.Exists(bad));
    }

    [Fact]
    public void Delimiter_header_collision_cannot_relabel_a_new_seal()
    {
        string path = Path.Combine(Temp(), "new.tin");
        using var payload = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        Seal.Write(path, payload, "A|1", 2, "C", SealPolicy.ViewOnly,
            "correct-horse-battery-staple", 1000);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            JsonObject header;
            using (var input = zip.GetEntry(Seal.ManifestEntry)!.Open())
                header = JsonNode.Parse(input)!.AsObject();
            header["collection"] = "A"; header["count"] = 1; header["note"] = "2|C";
            zip.GetEntry(Seal.ManifestEntry)!.Delete();
            using var output = zip.CreateEntry(Seal.ManifestEntry).Open();
            JsonSerializer.Serialize(output, header, Json.Options);
        }
        using var opened = new MemoryStream();
        Assert.Throws<SealedSetException>(() => Seal.ExtractTo(path, "correct-horse-battery-staple", opened));
        Assert.Empty(opened.ToArray());
    }

    [Fact]
    public void Seal_written_by_reviewed_build_with_legacy_header_remains_readable()
    {
        // Golden produced by reviewed commit 95eb1e8, not by the new canonical encoder.
        const string original = "UEsDBBQAAAAAAGNpZV1QSw9/FAAAABQAAAALAAAAcGF5bG9hZC5iaW6AcMlZL00/b0GPu+4qn4n1x0N2JFBLAwQUAAAACABjaWVdPhkyq0sBAABDAgAACQAAAHNlYWwuanNvbnWRQW/bMAyF7wX6HwSdG8CiJVrOscAOAzZgp90pioqNKpZhe1iDov99UNIEyWG68b1H8aP08fyklF6F8veo90qnxkRvewC24Bts2oAmCRA7ZAxt0i/nBi45C29jmWrTDzkQn27Wn2nTe2Uu5VQ2qZmSoxqEoixfubnkkU96rz5qqZSmnMvfb+9zWWp7orzKy4MVx5tR9c/7e34S1yneOWqdawETBAnUd6G34AwGjJawbZ2NIfaYUmh8jATAHbKPLXXIBrsvtreYHsAOZRm34VgnzOEtJtitA4HDS1wpPW6yUH2OVe8VNvVcrZVyxdYmEBjfNwjWtEIeG0HPtrfGQOCe9d1OPM6DLP9DIFl34HB34OMNIC10lNfTJhXANNa7Dh+8s35V5kzjdE3bqzqVieXXIml8PwN7nxxAcw+28iBH+i3Levl6eH76/AdQSwECFAAUAAAAAABjaWVdUEsPfxQAAAAUAAAACwAAAAAAAAAAAAAAAAAAAAAAcGF5bG9hZC5iaW5QSwECFAAUAAAACABjaWVdPhkyq0sBAABDAgAACQAAAAAAAAAAAAAAAAA9AAAAc2VhbC5qc29uUEsFBgAAAAACAAIAcAAAAK8BAAAAAA==";
        string path = Path.Combine(Temp(), "legacy.tin");
        File.WriteAllBytes(path, Convert.FromBase64String(original));
        using var opened = new MemoryStream();
        var header = Seal.ExtractTo(path, "correct-horse-battery-staple", opened);
        Assert.Equal("Legacy", header.Collection);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, opened.ToArray());
        Assert.StartsWith("nfty-seal/1|", header.Canonical());
    }

    private sealed class UnknownOwnershipPinning : IPinningService
    {
        public string Provider => "third party";
        public List<string> Removed { get; } = [];
        private int _calls;
        public Task<PinningStatus> StatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PinningStatus(true, Provider, "ok", "ok"));
        public Task<string> AddFolderAsync(string folder, string label, IProgress<PinProgress>? progress = null,
            CancellationToken cancellationToken = default) => ++_calls == 1
                ? Task.FromResult("bafycid1aaaaaaaaaaaaaaaa") : throw new PinningException("metadata failed");
        public Task<bool> RemoveAsync(string cid, CancellationToken cancellationToken = default)
        { Removed.Add(cid); return Task.FromResult(true); }
    }

    [Fact]
    public async Task Unknown_pin_ownership_is_never_assumed_new_during_rollback()
    {
        var pinning = new UnknownOwnershipPinning();
        await Assert.ThrowsAsync<PinningException>(() => Upload(pinning));
        Assert.Empty(pinning.Removed);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(reply(request));
        }
    }
    private static HttpResponseMessage Response(string json) => new(System.Net.HttpStatusCode.OK)
    { Content = new StringContent(json) };
    private const string Cid = "bafybeigdyrzt5sfp7udm7hu76uh7y26nf3efuylqabf3oclgtqy55fbzdi";

    [Theory]
    [InlineData("recursive", false)]
    [InlineData("direct", false)]
    [InlineData("indirect", false)]
    [InlineData(null, true)]
    public async Task Kubo_establishes_prior_pin_ownership_before_adding(string? kind, bool acquired)
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/ls", StringComparison.Ordinal)
            ? Response(kind is null ? "{\"Keys\":{}}" : $"{{\"Keys\":{{\"{Cid}\":{{\"Type\":\"{kind}\"}}}}}}")
            : Response($"{{\"Name\":\"\",\"Hash\":\"{Cid}\"}}"));
        string folder = Temp(); File.WriteAllText(Path.Combine(folder, "1.png"), "art");
        var pin = await new KuboPinning(new HttpClient(handler), "http://localhost:1").AddFolderOwnedAsync(folder, "art");
        Assert.Equal(Cid, pin.Cid); Assert.Equal(acquired, pin.Acquired);
        Assert.Equal("/api/v0/pin/ls?type=all&cid-base=base32", handler.Paths[0]);
        Assert.Contains("pin=true", handler.Paths[1]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"Keys\":null}")]
    [InlineData("{\"Keys\":[]}")]
    [InlineData("invalid")]
    public async Task Kubo_refuses_to_mutate_when_prior_pin_state_is_unreadable(string response)
    {
        var handler = new Handler(_ => Response(response));
        await Assert.ThrowsAsync<PinningException>(() => new KuboPinning(new HttpClient(handler), "http://localhost:1")
            .AddFolderOwnedAsync(Temp(), "art"));
        Assert.Single(handler.Paths);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Keys\":{}}")]
    public async Task Kubo_empty_node_can_acquire_its_first_pin(string response)
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/ls", StringComparison.Ordinal)
            ? Response(response) : Response($"{{\"Name\":\"\",\"Hash\":\"{Cid}\"}}"));
        string folder = Temp(); File.WriteAllText(Path.Combine(folder, "1.png"), "art");
        var pin = await new KuboPinning(new HttpClient(handler), "http://localhost:1").AddFolderOwnedAsync(folder, "art");
        Assert.True(pin.Acquired); Assert.Equal(Cid, pin.Cid);
        Assert.Equal(2, handler.Paths.Count);
    }

    [Theory]
    [InlineData(",\"isDuplicate\":false", true)]
    [InlineData(",\"isDuplicate\":true", false)]
    [InlineData("", false)]
    [InlineData(",\"isDuplicate\":null", false)]
    public async Task Pinata_only_claims_explicit_new_pin_evidence(string duplication, bool acquired)
    {
        var handler = new Handler(_ => Response($"{{\"IpfsHash\":\"{Cid}\"{duplication}}}"));
        string folder = Temp(); File.WriteAllText(Path.Combine(folder, "1.png"), "art");
        var pin = await new PinataPinning(new HttpClient(handler), "fake", "http://localhost:1")
            .AddFolderOwnedAsync(folder, "art");
        Assert.Equal(Cid, pin.Cid); Assert.Equal(acquired, pin.Acquired);
    }

    private sealed class OwnedPinning(bool artNew, bool metadataNew, bool failMetadata = false,
        CancellationTokenSource? cancelAfterMetadata = null,Action? afterMetadata=null) : IPinningService
    {
        public string Provider => "owned stub";
        public List<string> Removed { get; } = [];
        private int _calls;
        public Task<PinningStatus> StatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PinningStatus(true, Provider, "ok", "ok"));
        public Task<string> AddFolderAsync(string folder, string label, IProgress<PinProgress>? progress = null,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Use acquisition seam");
        public Task<PinAcquisition> AddFolderOwnedAsync(string folder, string label, IProgress<PinProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (++_calls == 2)
            {
                if (failMetadata) throw new PinningException("metadata failed");
                afterMetadata?.Invoke();cancelAfterMetadata?.Cancel();
            }
            return Task.FromResult(new PinAcquisition(Cid, _calls == 1 ? artNew : metadataNew));
        }
        public Task<bool> RemoveAsync(string cid, CancellationToken cancellationToken = default)
        { Removed.Add(cid); return Task.FromResult(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metadata_failure_rolls_back_only_new_art_pin(bool artNew)
    {
        var pinning = new OwnedPinning(artNew, false, failMetadata: true);
        await Assert.ThrowsAsync<PinningException>(() => Upload(pinning));
        Assert.Equal(artNew ? new[] { Cid } : [], pinning.Removed);
    }

    [Fact]
    public async Task Repeated_cid_acquired_in_one_run_is_removed_only_once()
    {
        string output = Temp();
        string destination=Path.Combine(output,"Collection");
        var pinning=new OwnedPinning(true,true,afterMetadata:()=>{
            Directory.CreateDirectory(destination);File.WriteAllText(Path.Combine(destination,"user.txt"),"keep");
        });
        await Assert.ThrowsAsync<InvalidDataException>(()=>Upload(pinning,destination));
        Assert.Equal(new[] { Cid }, pinning.Removed);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(output, "Collection", "user.txt")));
    }

    [Fact]
    public async Task Cancellation_rolls_back_new_pins_but_keeps_preexisting_pins()
    {
        using var cancel = new CancellationTokenSource();
        var pinning = new OwnedPinning(false, true, cancelAfterMetadata: cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Upload(pinning,ct:cancel.Token));
        Assert.Equal(new[] { Cid }, pinning.Removed);
    }

    private sealed class ProgressSink(Action<ExportProgress> report) : IProgress<ExportProgress>
    { public void Report(ExportProgress progress) => report(progress); }

    [Fact]
    public async Task Cancellation_after_actual_staging_preserves_empty_parent_and_removes_its_stage()
    {
        string src=Source(),output=Temp(),dest=Path.Combine(output,"Collection");var before=Wave3SliceHarness.Tree(src);
        var plan=CurrentSetFixture.Review(src,R() with{Destination=dest});using var cancel=new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest),ct:cancel.Token,
            progress:new ProgressSink(p=>{if(p.Done>0)cancel.Cancel();})));
        Assert.True(Directory.Exists(output));Assert.Empty(Directory.EnumerateFileSystemEntries(output));Assert.Equal(before,Wave3SliceHarness.Tree(src));
    }

    [Fact]
    public void An_unowned_file_named_like_a_target_token_cannot_supply_or_collide_with_approved_art()
    {
        string src=Source(),extra=Path.Combine(src,"images","1.png");File.WriteAllText(extra,"user alternate");
        var before=Wave3SliceHarness.Tree(src);var req=R(NativePackage.ImagesOnly);string output=Write(src,req);
        Assert.Single(Directory.GetFiles(output,"*",SearchOption.AllDirectories));
        using var actual=Image.Load<Rgba32>(Path.Combine(output,"images","1.png"));using var original=Image.Load<Rgba32>(Path.Combine(src,"images","0001.png"));
        Assert.Equal(original.Size,actual.Size);for(int y=0;y<original.Height;y++)for(int x=0;x<original.Width;x++)Assert.Equal(original[x,y],actual[x,y]);
        Assert.Equal(before,Wave3SliceHarness.Tree(src));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repacking_never_replaces_an_existing_real_archive_and_leaves_no_stage(bool async)
    {
        string src=Source(),archive=h.PathTo("working.set");SetWriter.PackCurrent(src,archive);
        byte[] bytes=File.ReadAllBytes(archive);var before=Wave3SliceHarness.Tree(src);
        using var held=new FileStream(archive,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(async)await Assert.ThrowsAsync<IOException>(()=>SetWriter.PackCurrentAsync(src,archive));
        else Assert.Throws<IOException>(()=>SetWriter.PackCurrent(src,archive));
        Assert.Equal(bytes,File.ReadAllBytes(archive));Assert.Equal(before,Wave3SliceHarness.Tree(src));
        Assert.Empty(Directory.GetFileSystemEntries(h.Dir,".nfty-pack-*"));Assert.Equal(2,SetReader.SummarizeCurrent(src).NextNumber);
    }

    [Fact]
    public void Model_inclusion_stays_limited_to_recorded_primary_files()
    {
        string src=Source(modeled:true);Directory.CreateDirectory(Path.Combine(src,"models","sub"));
        File.WriteAllText(Path.Combine(src,"models","sub","0001.glb"),"user source");
        File.WriteAllText(Path.Combine(src,"models","0001.blend"),"private source");
        var before=Wave3SliceHarness.Tree(src);string output=Write(src,R(NativePackage.ModelsOnly));var file=Assert.Single(Directory.GetFiles(output,"*",SearchOption.AllDirectories));
        Assert.Equal("1.glb",Path.GetFileName(file));
        var expected=GltfReader.Read(Path.Combine(src,"models","0001.glb"));var actual=GltfReader.Read(file);
        Assert.True(actual.Mesh.TriangleCount>0);Assert.Equal(expected.Mesh.Indices,actual.Mesh.Indices);
        Assert.Equal(expected.Mesh.Positions,actual.Mesh.Positions);Assert.Equal(before,Wave3SliceHarness.Tree(src));
    }

    [Fact]
    public void Debug_watermark_preserves_unowned_files_without_exporting_them_or_altering_original_pixels()
    {
        string src=Source();Directory.CreateDirectory(Path.Combine(src,"images","sub"));
        string alternate=Path.Combine(src,"images","sub","0001.png");File.WriteAllText(alternate,"extra not a primary asset");
        var before=Wave3SliceHarness.Tree(src);string output=Write(src,R(NativePackage.ImagesOnly) with{NumberWatermark=true});
        Assert.False(File.Exists(Path.Combine(output,"images","sub","0001.png")));Assert.Equal(before,Wave3SliceHarness.Tree(src));
        using var original=Image.Load<Rgba32>(Path.Combine(src,"images","0001.png"));using var image=Image.Load<Rgba32>(Path.Combine(output,"images","1.png"));
        Assert.Equal(original.Size,image.Size);
        Assert.Contains(Enumerable.Range(0,image.Height),y=>Enumerable.Range(0,image.Width).Any(x=>image[x,y]!=original[x,y]));
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task Model_preflight_refusal_preserves_all_source_bytes_index_and_file_timestamps(bool modeled,bool async)
    {
        string src=Source(modeled:modeled),dest=h.PathTo("fresh");
        var before=Directory.GetFiles(src,"*",SearchOption.AllDirectories).ToDictionary(f=>f,f=>(Bytes:File.ReadAllBytes(f),Modified:File.GetLastWriteTimeUtc(f)));
        Assert.Contains(before.Keys,f=>Path.GetFileName(f)=="set-index.txt");
        Func<LoadedCookBook,SetModels?,IAssetModeler?>? incompatible=modeled?null:Modeler;
        var options=new GenerateOptions(1,"more",EnforceUniqueDna:false);
        var ex=async?await Assert.ThrowsAsync<InvalidDataException>(()=>SetWriter.ExtendCurrentAsync(src+".cbk",src,dest,options,modelerFactory:incompatible)):
            Assert.Throws<InvalidDataException>(()=>SetWriter.ExtendCurrent(src+".cbk",src,dest,options,modelerFactory:incompatible));
        Assert.Contains("model settings",ex.Message);Assert.False(Path.Exists(dest));Assert.Equal(before.Count,Directory.GetFiles(src,"*",SearchOption.AllDirectories).Length);
        foreach(var(f,original)in before){Assert.Equal(original.Bytes,File.ReadAllBytes(f));Assert.Equal(original.Modified,File.GetLastWriteTimeUtc(f));}
    }
}
