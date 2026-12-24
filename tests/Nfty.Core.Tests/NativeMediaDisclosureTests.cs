using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Community;
using Nfty.Core.Publish.Profiles;
using Nfty.Model;

namespace Nfty.Core.Tests;
internal sealed class RealPublisherModel(ModelFormat format) : IAssetModeler
{
    private readonly RiseOptions options=new(){Format=format};
    public SetModels Options=>ModelTokens.Record(options);
    public IReadOnlyList<string> FileNames(string stem)=>format switch
    {
        ModelFormat.Glb=>[stem+".glb"],ModelFormat.GltfWithBin=>[stem+".gltf",stem+".bin"],_=>[stem+".gltf"]
    };
    public IReadOnlyList<SetFile>? Model(GeneratedAsset asset,string stem)
    {
        var mesh=Riser.TryBuild(asset.Image,null,options);
        return mesh is null?null:ModelWriter.Write(mesh,asset.Image,options,stem).Select(f=>new SetFile(f.FileName,f.Bytes)).ToArray();
    }
}

public class NativeMediaDisclosureTests
{
    [Theory]
    [InlineData(ModelFormat.Glb)]
    [InlineData(ModelFormat.GltfWithBin)]
    [InlineData(ModelFormat.GltfEmbedded)]
    public async Task Real_producer_model_is_pinned_to_approved_resources_and_relinked_under_token_naming(ModelFormat format)
    {
        using var e=new NativePublishFixture(new RealPublisherModel(format));
        var opt=e.R("bundle") with {Profile=new(PublicTarget.OpenSea){Files=new("token-id",0),ForRelease=true,
            ImageBaseUri="https://example.com/images/",ModelBaseUri="https://example.com/models/",TokenBaseUri="https://example.com/meta/"}};
        var plan=await SetExporter.PlanNativeAsync(e.Source,opt);
        var token=JsonDocument.Parse(plan.ReadEntry(opt.Profile.Address(1).MetadataEntry)).RootElement;
        var ext=format==ModelFormat.Glb?".glb":".gltf";
        Assert.Equal("https://example.com/models/0"+ext,token.GetProperty("animation_url").GetString());
        var model=plan.ReadEntry("models/0"+ext);Assert.NotEmpty(model);
        if(format==ModelFormat.GltfWithBin)
        {
            var buf=JsonDocument.Parse(model).RootElement.GetProperty("buffers")[0];
            Assert.Equal("0.bin",buf.GetProperty("uri").GetString());
            Assert.Equal(plan.ReadEntry("models/0.bin").Length,buf.GetProperty("byteLength").GetInt32());
        }
        var noModel=await SetExporter.PlanNativeAsync(e.Source,opt with {IncludeModels=false});
        Assert.DoesNotContain(noModel.Entries,r=>r.Name.StartsWith("models/",StringComparison.Ordinal));
        Assert.False(JsonDocument.Parse(noModel.ReadEntry(opt.Profile.Address(1).MetadataEntry)).RootElement.TryGetProperty("animation_url",out _));
    }

    [Theory]
    [InlineData(ModelFormat.Glb)]
    [InlineData(ModelFormat.GltfWithBin)]
    [InlineData(ModelFormat.GltfEmbedded)]
    public async Task Real_64_square_checkerboard_admits_bounded_model_payload_not_large_structure(ModelFormat format)
    {
        using var e=new NativePublishFixture(new RealPublisherModel(format),64,true);
        var p=await SetExporter.PlanNativeAsync(e.Source,e.R("checker"));
        var ext=format==ModelFormat.Glb?".glb":".gltf";
        var token=JsonDocument.Parse(p.ReadEntry("metadata/0001.json")).RootElement;
        Assert.Equal("models/0001"+ext,token.GetProperty("animation_url").GetString());
        if(format==ModelFormat.GltfEmbedded)
        {
            Assert.True(p.ReadEntry("models/0001.gltf").Length>128*1024);
            var path=Path.Combine(e.Source,"models/0001.gltf");
            var json=JsonNode.Parse(File.ReadAllBytes(path))!;
            // A large approved inline binary must not let unrelated huge metadata evade the structure bound.
            json["extras"]=new string('x',132*1024);File.WriteAllText(path,json.ToJsonString());
            var record=Path.Combine(e.Source,"nfty/0001.json");
            var doc=JsonNode.Parse(File.ReadAllBytes(record))!;
            foreach(var r in doc["resources"]!.AsArray())if((string?)r!["path"]=="models/0001.gltf")r["sha256"]=NativePublishPlan.Hash(File.ReadAllBytes(path));
            File.WriteAllText(record,doc.ToJsonString());
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(record,e.R("bad")));
        }
    }

    [Theory]
    [InlineData("extras")]
    [InlineData("uri")]
    [InlineData("metadata")]
    [InlineData("spareBinary")]
    public async Task Model_digest_alone_never_authorizes_extras_links_or_unreferenced_binary(string issue)
    {
        using var e=new NativePublishFixture(new RealPublisherModel(ModelFormat.GltfWithBin));
        string src=Path.Combine(e.Source,"models/0001.gltf");
        var node=JsonNode.Parse(File.ReadAllBytes(src))!;
        if(issue=="extras")node["nodes"]![0]!["extras"]=new JsonObject {["PRIVATE_DAMAGE"]=99};
        if(issue=="uri")node["buffers"]![0]!["uri"]="../private.json";
        if(issue=="metadata")node["asset"]!["copyright"]="private rate table";
        if(issue=="spareBinary")node["buffers"]![0]!["byteLength"]=123456789;
        File.WriteAllText(src,node.ToJsonString());
        // Model a newly imported native record whose author rehashed its own potentially private bytes.
        var file=Path.Combine(e.Source,"nfty/0001.json");var json=JsonNode.Parse(File.ReadAllBytes(file))!;
        foreach(var r in json["resources"]!.AsArray()) if((string?)r!["path"]=="models/0001.gltf")r["sha256"]=NativePublishPlan.Hash(File.ReadAllBytes(src));
        File.WriteAllText(file,json.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(file,e.R("bad")));
        Assert.False(Directory.Exists(e.PathOf("bad")));
    }

    [Fact]
    public async Task Forged_header_refuses_at_shared_local_gate_and_png_ancillary_payload_is_rejected_even_with_new_digest()
    {
        using var e=new NativePublishFixture();
        var header=Path.Combine(e.Source,"set.json");var m=JsonNode.Parse(File.ReadAllBytes(header))!.AsObject();
        m.Remove("itemFormat");m.Remove("setId");File.WriteAllText(header,m.ToJsonString());
        Assert.NotNull(ShareRules.SourceRefusal(e.Source));
        var image=Path.Combine(e.Source,"images/0001.png");var png=File.ReadAllBytes(image);
        var extra=new byte[]{0,0,0,1,(byte)'t',(byte)'E',(byte)'X',(byte)'t',42,0,0,0,0};
        byte[] hidden=[..png[..33],..extra,..png[33..]];File.WriteAllBytes(image,hidden);
        var file=Path.Combine(e.Source,"nfty/0001.json");var json=JsonNode.Parse(File.ReadAllBytes(file))!;
        json["resources"]![0]!["sha256"]=NativePublishPlan.Hash(hidden);File.WriteAllText(file,json.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(file,e.R("bad")));
    }

    [Fact]
    public async Task Changed_media_or_zip_alias_fails_without_creating_destination()
    {
        using var e=new NativePublishFixture();string packed=e.PathOf("bad.set");ZipFile.CreateFromDirectory(e.Source,packed);
        using(var z=ZipFile.Open(packed,ZipArchiveMode.Update)){using var f=z.CreateEntry("../secret.txt").Open();f.WriteByte(1);}
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanNativeAsync(packed,e.R("bad")));
        File.AppendAllText(Path.Combine(e.Source,"images/0001.png"),"tamper");
        await Assert.ThrowsAnyAsync<Exception>(()=>SetExporter.PlanNativeAsync(e.Source,e.R("bad")));
        Assert.False(Directory.Exists(e.PathOf("bad")));
    }
}
