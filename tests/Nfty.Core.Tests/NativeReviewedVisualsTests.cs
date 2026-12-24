using System.Security.Cryptography;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Imaging;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Publish.Ipfs;
using Nfty.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public class NativeReviewedVisualsTests
{
    private static string Digest(string path)=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static string[] Inputs(string root)=>Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(p=>Path.GetRelativePath(root,p)+":"+Digest(p)).ToArray();
    private static Rgba32[] Pixels(Image<Rgba32> image)
    {
        var result=new Rgba32[image.Width*image.Height];image.CopyPixelDataTo(result);return result;
    }

    [Theory]
    [InlineData(ModelFormat.Glb)]
    [InlineData(ModelFormat.GltfWithBin)]
    [InlineData(ModelFormat.GltfEmbedded)]
    public async Task Art_only_contains_real_images_and_models_and_stamp_is_confined_to_the_derivative(ModelFormat format)
    {
        using var f=new NativePublishFixture(new RealPublisherModel(format),16);
        var before=Inputs(f.Source);
        var req=f.R("visual") with {Package=NativePackage.ArtOnly, Profile=new(PublicTarget.OpenSea){Files=new("token-id",0)}};
        var clean=await SetExporter.PlanCurrentAsync(f.Source,req);
        var mark=await SetExporter.PlanCurrentAsync(f.Source,req with {NumberWatermark=true,WatermarkCorner=StampCorner.BottomLeft});
        var other=await SetExporter.PlanCurrentAsync(f.Source,req with {NumberWatermark=true,WatermarkCorner=StampCorner.TopLeft});
        Assert.NotEqual(clean.DisclosureDigest,mark.DisclosureDigest);
        Assert.Throws<InvalidDataException>(()=>other.Approve(mark.DisclosureDigest));
        Assert.All(mark.Entries,e=>Assert.True(e.Name.StartsWith("images/",StringComparison.Ordinal)||e.Name.StartsWith("models/",StringComparison.Ordinal)));
        Assert.Equal(clean.Entries.Where(e=>e.Name.StartsWith("models/")),mark.Entries.Where(e=>e.Name.StartsWith("models/")));
        string outDir=await SetExporter.CommitCurrentAsync(mark,mark.Approve(mark.DisclosureDigest));
        foreach(var e in mark.Entries) { var info=new FileInfo(Path.Combine(outDir,e.Name));Assert.Equal(e.Length,info.Length);Assert.Equal(e.Sha256,Digest(info.FullName)); }
        Assert.Equal(before,Inputs(f.Source));
        string ext=format==ModelFormat.Glb?".glb":".gltf";
        var expected=GltfReader.Read(Path.Combine(f.Source,"models","0001"+ext));
        var exported=GltfReader.Read(Path.Combine(outDir,"models","0"+ext));
        Assert.Equal(expected.Mesh.Positions,exported.Mesh.Positions);Assert.Equal(expected.Mesh.Indices,exported.Mesh.Indices);
        using var srcTexture=ImageFormats.Load(expected.TexturePng);using var texture=ImageFormats.Load(exported.TexturePng);
        Assert.Equal(Pixels(srcTexture),Pixels(texture));
        using var source=ImageFormats.Load(Path.Combine(f.Source,"images","0001.png"));
        using var numbered=ImageFormats.Load(Path.Combine(outDir,"images","0.png"));
        bool changed=false;
        for(int y=0;y<16;y++)for(int x=0;x<16;x++)if(source[x,y]!=numbered[x,y])
        { changed=true;Assert.True(x<8 && y>=8,"Only bottom-left stamp pixels may differ."); }
        Assert.True(changed);
        NumberStamp.Draw(source,1,StampCorner.BottomLeft);
        Assert.Equal(Pixels(source),Pixels(numbered));
    }

    [Fact]
    public async Task Author_grid_is_carried_in_stitched_reviewed_pixels_and_in_its_receipt()
    {
        using var f=new NativePublishFixture(size:16);
        string src=f.PathOf("three");
        using(var book=CookBookArchive.ReadForNativeItems(f.Book))
            SetWriter.CookNative(book,new GenerateOptions(3,"grid-3",EnforceUniqueDna:false),src,"reviewed-grid");
        var req=f.R("sheet") with {Package=NativePackage.ImagesOnly,SpriteSheet=true,SpriteSheetColumns=3,SpriteSheetRows=1,
            NumberWatermark=true,WatermarkCorner=StampCorner.BottomLeft};
        var plan=await SetExporter.PlanCurrentAsync(src,req);
        var derivedRows=await SetExporter.PlanCurrentAsync(src,req with {SpriteSheetRows=null});
        Assert.Equal(plan.Entries,derivedRows.Entries);Assert.NotEqual(plan.DisclosureDigest,derivedRows.DisclosureDigest);
        Assert.Equal(["images/0001.png","images/0002.png","images/0003.png","spritesheet.png"],plan.Entries.Select(e=>e.Name));
        string output=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest));
        var sheetPath=Path.Combine(output,"spritesheet.png");Assert.Equal(new SheetGrid(3,1,16,16,3),SheetGrid.Read(sheetPath));
        using var sheet=ImageFormats.Load(sheetPath);
        for(int n=1;n<=3;n++)
        {
            using var img=ImageFormats.Load(Path.Combine(output,"images",SetLayout.Stem(n)+".png"));
            for(int y=0;y<16;y++)for(int x=0;x<16;x++)Assert.Equal(img[x,y],sheet[(n-1)*16+x,y]);
        }
        var single=await SetExporter.PlanCurrentAsync(src,req with {Package=NativePackage.SpriteSheet,Destination=f.PathOf("single"),SpriteSheet=false});
        Assert.Equal(plan.Entries[^1],Assert.Single(single.Entries));
    }

    [Theory]
    [InlineData(ModelFormat.Glb)]
    [InlineData(ModelFormat.GltfEmbedded)]
    [InlineData(ModelFormat.GltfWithBin)]
    public async Task Reviewed_note_is_clear_and_only_verified_display_geometry_survives_sealed_reopen(ModelFormat format)
    {
        if(!Seal.IsSupported)return;
        using var f=new NativePublishFixture(new RealPublisherModel(format),16,true);
        var req=f.R("review.tin") with {Package=NativePackage.SealedCritique,SealNote="  Check the fan.  ",NumberWatermark=true,
            Profile=new(PublicTarget.OpenSea){Files=new("token-id",0)}};
        var plan=await SetExporter.PlanCurrentAsync(f.Source,req);
        var other=await SetExporter.PlanCurrentAsync(f.Source,req with {SealNote="Check the port."});
        Assert.Equal(plan.Entries,other.Entries);
        Assert.Throws<InvalidDataException>(()=>other.Approve(plan.DisclosureDigest));
        Assert.Equal("Check the fan.",plan.Request.SealNote);
        const string pw="picnic scope violet";
        string path=await SetExporter.CommitCurrentAsync(plan,plan.Approve(plan.DisclosureDigest),pw);
        Assert.Equal("Check the fan.",Seal.Peek(path).Note);
        Assert.Throws<SealedSetException>(()=>SealedSetReader.OpenNativePublic(path,"not the password",PublicTarget.OpenSea));
        var view=SealedSetReader.OpenNativePublic(path,pw,PublicTarget.OpenSea);
        Assert.Equal(SealPolicy.ViewOnly,view.Header.Policy);Assert.Equal(2,view.Tokens.Count);
        string ext=format==ModelFormat.Glb?".glb":".gltf";
        for(int i=0;i<2;i++)
        {
            var expected=GltfReader.Read(Path.Combine(f.Source,"models",SetLayout.Stem(i+1)+ext));
            using var geom=view.OpenModelForDisplay(i);
            Assert.NotNull(geom);
            var rebuilt=new Mesh(geom.Positions,geom.Normals,geom.TexCoords,geom.Indices,geom.Texture.Width,geom.Texture.Height);
            Assert.Equal(expected.Mesh.Positions,rebuilt.Positions);Assert.Equal(expected.Mesh.Normals,rebuilt.Normals);
            Assert.Equal(expected.Mesh.TexCoords,rebuilt.TexCoords);Assert.Equal(expected.Mesh.Indices,rebuilt.Indices);
            using var expectedTexture=ImageFormats.Load(expected.TexturePng);
            Assert.Equal(Pixels(expectedTexture),Pixels(geom.Texture));
            geom.Positions[0]=-12345;geom.Texture[0,0]=new Rgba32(12,34,56);
            using var second=view.OpenModelForDisplay(i);
            Assert.NotNull(second);Assert.Equal(expected.Mesh.Positions[0],second.Positions[0]);Assert.Equal(expectedTexture[0,0],second.Texture[0,0]);
        }
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanCurrentAsync(path,f.R("no-extraction") with {Package=NativePackage.ArtOnly}));
        Assert.False(Directory.Exists(f.PathOf("no-extraction")));
    }

    [Fact]
    public async Task No_model_is_an_empty_display_choice_and_not_a_file_fallback()
    {
        if(!Seal.IsSupported)return;
        using var f=new NativePublishFixture();
        var p=await SetExporter.PlanCurrentAsync(f.Source,f.R("flat.tin") with {Package=NativePackage.SealedCritique});
        const string pw="picnic scope violet";
        var path=await SetExporter.CommitCurrentAsync(p,p.Approve(p.DisclosureDigest),pw);
        var view=SealedSetReader.OpenNativePublic(path,pw,PublicTarget.OpenSea);
        Assert.Null(view.OpenModelForDisplay(0));Assert.Null(view.OpenModelForDisplay(1));
    }

    // No endpoint exists: even a connectivity/status probe would fail this assertion.
    private sealed class OfflinePinning : IPinningService
    {
        internal int Calls;
        public string Provider=>"offline-check";
        private Exception Unexpected(){Calls++;return new InvalidOperationException("No transport operation is authorized.");}
        public Task<PinningStatus> StatusAsync(CancellationToken cancellationToken=default)=>throw Unexpected();
        public Task<string> AddFolderAsync(string folder,string label,IProgress<PinProgress>? progress=null,CancellationToken cancellationToken=default)=>throw Unexpected();
        public Task<bool> RemoveAsync(string cid,CancellationToken cancellationToken=default)=>throw Unexpected();
    }

    [Fact]
    public async Task Reviewed_local_derivatives_do_not_expand_network_admission()
    {
        using var f=new NativePublishFixture();var r=f.R("not-uploaded");var fake=new OfflinePinning();
        foreach(var request in new[]{r with {NumberWatermark=true},r with {SpriteSheet=true},
            r with {Package=NativePackage.ArtOnly},r with {SealNote="not a public credential"}})
            await Assert.ThrowsAsync<InvalidDataException>(()=>MarketplaceUpload.PlanNativeAsync(f.Source,request,fake));
        Assert.Equal(0,fake.Calls);Assert.False(File.Exists(r.Destination));Assert.False(Directory.Exists(r.Destination));
    }

    [Fact]
    public async Task Unrepresentable_options_and_oversized_grids_refuse_without_writing()
    {
        using var f=new NativePublishFixture();var r=f.R("unused");
        foreach(var req in new[]{r with {Package=NativePackage.AssetPack, NumberWatermark=true},
            r with {Package=NativePackage.GamePack,SpriteSheet=true},r with {Package=NativePackage.ModelsOnly,NumberWatermark=true},
            r with {Package=NativePackage.SealedCritique,SpriteSheet=true},r with {SealNote="not sealed"},
            r with {Package=NativePackage.SealedCritique,SealNote=new string('x',4097)},r with {SpriteSheetRows=2},
            r with {SpriteSheet=true,SpriteSheetColumns=1,SpriteSheetRows=1},r with {SpriteSheet=true,SpriteSheetColumns=int.MaxValue,SpriteSheetRows=int.MaxValue},
            r with {SpriteSheet=true,SpriteSheetColumns=0},r with {WatermarkCorner=StampCorner.TopRight},
            r with {NumberWatermark=true,WatermarkCorner=(StampCorner)99},r with {Package=NativePackage.ArtOnly,IncludeModels=false}})
            await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanCurrentAsync(f.Source,req));
        Assert.False(Directory.Exists(r.Destination));Assert.False(File.Exists(r.Destination));
    }
}
