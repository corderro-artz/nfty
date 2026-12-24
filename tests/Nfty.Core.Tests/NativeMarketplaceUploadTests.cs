using System.Text.Json;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Ipfs;
using Nfty.Model;

namespace Nfty.Core.Tests;

public class NativeMarketplaceUploadTests
{
    [Fact]
    public async Task Reviewed_local_rpc_cannot_be_retargeted_between_invocations()
    {
        using var fixture = new NativePublishFixture();
        using var http = new HttpClient();
        Task<NativePublishPlan> Review(string api) => MarketplaceUpload.PlanNativeAsync(
            fixture.Source, fixture.R("upload"), new KuboPinning(http, api));
        var original = await Review("http://127.0.0.1:5001");
        var same = await Review("http://127.0.0.1:5001/");
        var changed = await Review("http://127.0.0.1:5002");
        Assert.Equal(original.DisclosureDigest, same.DisclosureDigest);
        Assert.Throws<InvalidDataException>(() => changed.Approve(original.DisclosureDigest));
    }

    private sealed class Recorder : IPinningService
    {
        public string Provider=>"in-process recorder";
        public int FailAt { get; init; }
        public bool Remove { get; init; }=true;
        public bool AcquiredFirst { get; init; }=true;
        public List<(string Name,Dictionary<string,byte[]> Files)> Calls {get;}=[];
        public List<string> Removed {get;}=[];
        internal int Probes {get;private set;}
        public Task<PinningStatus> StatusAsync(CancellationToken cancellationToken=default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Probes++;
            return Task.FromResult(new PinningStatus(true,Provider,"in-process","ok"));
        }
        public Task<string> AddFolderAsync(string folder,string label,IProgress<PinProgress>? progress=null,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<PinAcquisition> AddFolderOwnedAsync(string folder,string label,IProgress<PinProgress>? progress=null,CancellationToken cancellationToken=default)
        {
            Calls.Add((label,Directory.GetFiles(folder).ToDictionary(p=>Path.GetFileName(p),File.ReadAllBytes,StringComparer.Ordinal)));
            if(FailAt==Calls.Count)throw new IOException("synthetic failure");
            return Task.FromResult(new PinAcquisition("bafyverifiednative"+Calls.Count,Calls.Count!=1||AcquiredFirst));
        }
        public Task<bool> RemoveAsync(string cid,CancellationToken cancellationToken=default){Removed.Add(cid);return Task.FromResult(Remove);}
    }
    [Fact]
    public async Task Reviewed_snapshot_pins_only_selected_actual_bytes_and_local_matches_every_remote_body()
    {
        using var e=new NativePublishFixture(new RealPublisherModel(ModelFormat.Glb));var fake=new Recorder();
        var req=e.R("upload");
        var plan=await MarketplaceUpload.PlanNativeAsync(e.Source,req,fake);
        Assert.Empty(fake.Calls);
        var approved=plan.Approve(plan.DisclosureDigest);
        Assert.Equal(0,fake.Probes);var different=new Recorder();
        await Assert.ThrowsAsync<InvalidDataException>(()=>MarketplaceUpload.UploadNativeAsync(plan,approved,different));
        Assert.Equal(0,different.Probes);Assert.Equal(0,fake.Probes);
        Assert.Empty(fake.Calls);
        File.WriteAllText(Path.Combine(e.Source,"nfty/0001.json"),"private input replaced after approval");
        var r=await MarketplaceUpload.UploadNativeAsync(plan,approved,fake);
        Assert.Equal(1,fake.Probes);
        Assert.Equal(["images","models","metadata"],fake.Calls.Select(c=>c.Name));Assert.Empty(fake.Removed);
        Assert.Equal("ipfs://bafyverifiednative3/",r.BaseUri);
        foreach(var (group,files) in fake.Calls)
            foreach(var (key,body) in files)
            {
                string relative=key=="collection.json"?key:group+"/"+key;
                Assert.Equal(body,File.ReadAllBytes(Path.Combine(r.Local.Path,relative)));
                if(key.EndsWith(".json",StringComparison.Ordinal))
                {
                    var txt=System.Text.Encoding.UTF8.GetString(body);
                    foreach(var excluded in new[]{"approved-image","approved-model","dropRates","seed","setId","private","nfty/"})Assert.DoesNotContain(excluded,txt);
                }
            }
        var item=JsonDocument.Parse(fake.Calls[2].Files["0001.json"]).RootElement;
        Assert.Equal("ipfs://bafyverifiednative1/0001.png",item.GetProperty("image").GetString());
        Assert.Equal("ipfs://bafyverifiednative2/0001.glb",item.GetProperty("animation_url").GetString());
        Assert.Equal(8,item.GetProperty("attributes")[4].GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(true,true)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    public async Task Failure_only_releases_owned_pins_and_exposes_unconfirmed_residue(bool acquired,bool remove)
    {
        using var e=new NativePublishFixture();var f=new Recorder {FailAt=2,AcquiredFirst=acquired,Remove=remove};
        var p=await MarketplaceUpload.PlanNativeAsync(e.Source,e.R("never-written"),f);
        var ex=await Assert.ThrowsAsync<IOException>(()=>MarketplaceUpload.UploadNativeAsync(p,p.Approve(p.DisclosureDigest),f));
        Assert.Equal(acquired?["bafyverifiednative1"]:Array.Empty<string>(),f.Removed);
        if(acquired&&!remove)Assert.Contains("bafyverifiednative1",ex.Message);
        Assert.False(Directory.Exists(p.Request.Destination));
    }
}
