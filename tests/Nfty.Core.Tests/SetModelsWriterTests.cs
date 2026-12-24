using System.IO.Compression;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;

namespace Nfty.Core.Tests;

// The fake is ONLY a model adapter; the saved authoring archive, rolls, PNGs, item IDs,
// output resources, receipts and source authentication all go through the actual writer.
public class SetModelsWriterTests
{
    private static readonly SetModels Mode=new("glb","center",0.5f);
    private sealed class FakeModeler(SetModels options,params int[] skipped):IAssetModeler
    {
        internal Func<string,string> Name { get; init; } = stem=>stem+".glb";
        internal Action<int>? OnModel { get; init; }
        public SetModels Options=>options;
        public IReadOnlyList<string> FileNames(string baseName)=>[Name(baseName)];
        public IReadOnlyList<SetFile>? Model(GeneratedAsset asset,string baseName)
        {
            OnModel?.Invoke(asset.SetNumber);
            return skipped.Contains(asset.SetNumber) ? null : [new(Name(baseName),[(byte)asset.SetNumber])];
        }
    }

    private sealed class Rig:IDisposable
    {
        internal readonly Wave3SliceHarness H=new();
        internal string Source=>H.PathTo("art.cbk");
        internal string Dir=>H.PathTo("set");
        internal string Grown=>H.PathTo("grown");
        internal Rig()
        {
            using var graph=Wave3SliceHarness.Hardware(false);
            CurrentSetFixture.Save(graph,Source);
        }
        internal SetManifest Cook(int count,IAssetModeler? model=null,string? dest=null)=>
            SetWriter.CookCurrent(Source,Wave3SliceHarness.Options(count),dest??Dir,
                modelerFactory:model is null ? null : (_,_)=>model);
        internal SetManifest Extend(int count,IAssetModeler? model=null)=>SetWriter.ExtendCurrent(Source,Dir,Grown,
            Wave3SliceHarness.Options(count),modelerFactory:model is null ? null : (_,_)=>model);
        public void Dispose()=>H.Dispose();
    }
    private static string FileOf(string dir,int n)=>Path.Combine(dir,"models",SetLayout.Stem(n)+".glb");

    [Fact]
    public void A_cook_with_a_modeler_writes_one_model_per_asset_beside_its_image()
    {
        using var r=new Rig(); r.Cook(3,new FakeModeler(Mode));
        using var set=SetReader.ReadCurrent(r.Dir);
        foreach(var item in set.Items)
        {
            Assert.Equal(new[]{(byte)item.Number},File.ReadAllBytes(FileOf(r.Dir,item.Number)));
            Assert.True(File.Exists(item.ImagePath));
            Assert.Equal(Wave3SliceHarness.Digest(FileOf(r.Dir,item.Number)),item.Native!.ResourceHashes["models/"+SetLayout.Stem(item.Number)+".glb"]);
        }
    }

    [Fact]
    public void The_manifest_records_the_model_options()
    {
        using var r=new Rig(); Assert.Equal(Mode,r.Cook(2,new FakeModeler(Mode)).Models);
    }

    [Fact]
    public void A_cook_without_a_modeler_writes_no_models_folder_and_no_block()
    {
        using var r=new Rig(); Assert.Null(r.Cook(1).Models);
        Assert.False(Directory.Exists(Path.Combine(r.Dir,"models")));
    }

    [Fact]
    public void A_fully_transparent_asset_is_skipped_and_recorded()
    {
        using var r=new Rig(); var result=r.Cook(3,new FakeModeler(Mode,2));
        Assert.False(File.Exists(FileOf(r.Dir,2))); Assert.True(File.Exists(FileOf(r.Dir,3)));
        Assert.Equal([2],result.Models!.Skipped);
    }

    [Fact]
    public void Pack_carries_the_models()
    {
        using var r=new Rig(); r.Cook(1,new FakeModeler(Mode));
        string packed=r.H.PathTo("out.set"); SetWriter.PackCurrent(r.Dir,packed);
        using var zip=ZipFile.OpenRead(packed); Assert.NotNull(zip.GetEntry("models/0001.glb"));
    }

    [Fact]
    public void Extending_a_modeled_set_models_only_the_new_assets()
    {
        using var r=new Rig();r.Cook(2,new FakeModeler(Mode,2));
        var old=Wave3SliceHarness.Tree(r.Dir); var built=new List<int>();
        var result=r.Extend(3,new FakeModeler(Mode,4,5){OnModel=built.Add});
        Assert.Equal([3,4,5],built);
        Assert.Equal(File.ReadAllBytes(FileOf(r.Dir,1)),File.ReadAllBytes(FileOf(r.Grown,1)));
        Assert.True(File.Exists(FileOf(r.Grown,3))); Assert.Equal([2,4,5],result.Models!.Skipped);
        Assert.Equal(old,Wave3SliceHarness.Tree(r.Dir));
    }

    [Fact]
    public void Extending_a_modeled_set_without_a_modeler_is_refused_before_writing()
    {
        using var r=new Rig();r.Cook(1,new FakeModeler(Mode)); var before=Wave3SliceHarness.Tree(r.Dir);
        var error=Assert.Throws<InvalidDataException>(()=>r.Extend(1));
        Assert.Contains("glb",error.Message);Assert.Contains("center",error.Message);
        Assert.Equal(before,Wave3SliceHarness.Tree(r.Dir)); Assert.False(Path.Exists(r.Grown));
    }

    [Fact]
    public void Extending_an_unmodeled_set_with_a_modeler_is_refused()
    {
        using var r=new Rig();r.Cook(1);var before=Wave3SliceHarness.Tree(r.Dir);
        var ex=Assert.Throws<InvalidDataException>(()=>r.Extend(1,new FakeModeler(Mode)));
        Assert.Contains("without 3D models",ex.Message);
        Assert.Equal(before,Wave3SliceHarness.Tree(r.Dir));Assert.False(Path.Exists(r.Grown));
    }

    [Theory]
    [InlineData("gltf","center",0.5f)]
    [InlineData("glb","bottom-center",0.5f)]
    [InlineData("glb","center",2f)]
    public void Extending_with_different_options_is_refused_naming_both(string format,string pivot,float voxel)
    {
        using var r=new Rig(); r.Cook(1,new FakeModeler(Mode));
        var ex=Assert.Throws<InvalidDataException>(()=>r.Extend(1,new FakeModeler(new(format,pivot,voxel))));
        Assert.Contains("glb, center, voxel 0.5",ex.Message); Assert.Contains($"{format}, {pivot}, voxel",ex.Message);
        Assert.False(Path.Exists(r.Grown)); Assert.False(File.Exists(Path.Combine(r.Dir,"images","0002.png")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void A_bad_model_file_name_on_any_asset_leaves_nothing_new_on_disk(int bad)
    {
        using var r=new Rig(); var badStem=SetLayout.Stem(bad);
        var model=new FakeModeler(Mode){ Name=stem=>stem==badStem ? "../x" : stem+".glb" };
        Assert.Throws<InvalidOperationException>(()=>r.Cook(3,model));
        Assert.False(Path.Exists(r.Dir));Assert.False(File.Exists(r.H.PathTo("x")));
        Assert.Empty(Directory.EnumerateDirectories(r.H.Dir,".nfty-stage-*"));
    }

    [Fact]
    public void Models_are_built_and_written_one_at_a_time_never_held_for_the_whole_set()
    {
        using var r=new Rig(); int outstanding=0;
        var model=new FakeModeler(Mode){OnModel=n=>
        {
            var stage=Directory.EnumerateDirectories(r.H.Dir,".nfty-stage-*").Single();
            int prior=Directory.EnumerateFiles(Path.Combine(stage,"models")).Count();
            outstanding=Math.Max(outstanding,n-prior);
            Assert.False(Path.Exists(r.Dir));
        }};
        r.Cook(400,model);Assert.Equal(1,outstanding);
    }

    [Fact]
    public void A_new_cook_that_skips_a_model_never_replaces_an_issued_model()
    {
        using var r=new Rig();r.Cook(2,new FakeModeler(Mode));
        var old=Wave3SliceHarness.Tree(r.Dir);
        Assert.Throws<IOException>(()=>r.Cook(2,new FakeModeler(Mode,2)));
        Assert.Equal(old,Wave3SliceHarness.Tree(r.Dir));
        var next=r.Cook(2,new FakeModeler(Mode,2),r.Grown);
        Assert.True(File.Exists(FileOf(r.Dir,2)));Assert.False(File.Exists(FileOf(r.Grown,2)));
        Assert.True(File.Exists(FileOf(r.Grown,1)));Assert.Equal([2],next.Models!.Skipped);
    }

    [Fact]
    public async Task Sync_and_async_writers_produce_identical_bytes()
    {
        using var r=new Rig();r.Cook(4,new FakeModeler(Mode,3));
        await SetWriter.CookCurrentAsync(r.Source,Wave3SliceHarness.Options(4),r.Grown,modelerFactory:(_,_)=>new FakeModeler(Mode,3));
        Assert.Equal(Wave3SliceHarness.Tree(r.Dir),Wave3SliceHarness.Tree(r.Grown));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_and_async_readers_report_the_recorded_models(bool async)
    {
        using var r=new Rig();r.Cook(2,new FakeModeler(Mode,2));
        using var set=async ? await SetReader.ReadCurrentAsync(r.Dir) : SetReader.ReadCurrent(r.Dir);
        Assert.Equal(Mode,set.Manifest.Models! with {Skipped=null});Assert.Equal([2],set.Manifest.Models!.Skipped);
    }

    [Fact]
    public void An_unmodeled_set_json_has_no_models_key()
    {
        using var r=new Rig(); r.Cook(1);
        using var json=JsonDocument.Parse(File.ReadAllBytes(SetLayout.ManifestPath(r.Dir)));
        Assert.False(json.RootElement.TryGetProperty("models",out _));
    }

    [Fact]
    public void Pack_with_models_takes_only_the_files_the_set_names()
    {
        using var r=new Rig();r.Cook(1,new FakeModeler(Mode));
        string privateFile=Path.Combine(r.Dir,"models","secret-source.blend");
        File.WriteAllText(privateFile,"source");
        string packed=r.H.PathTo("out.set");SetWriter.PackCurrent(r.Dir,packed);
        using var zip=ZipFile.OpenRead(packed);
        Assert.Equal(["models/0001.glb"],zip.Entries.Select(e=>e.FullName).Where(n=>n.StartsWith("models/",StringComparison.Ordinal)));
        Assert.Equal("source",File.ReadAllText(privateFile));
    }

    [Fact]
    public void Re_skipping_publishes_to_a_new_destination_and_never_touches_unrelated_files()
    {
        using var r=new Rig(); r.Cook(2,new FakeModeler(Mode));
        string other=Path.Combine(r.Dir,"models","0002.blend"); File.WriteAllText(other,"user source");
        r.Cook(2,new FakeModeler(Mode,2),r.Grown);
        Assert.True(File.Exists(FileOf(r.Dir,2)));Assert.Equal("user source",File.ReadAllText(other));
        Assert.False(File.Exists(FileOf(r.Grown,2)));
        Assert.False(File.Exists(Path.Combine(r.Grown,"models","0002.blend")));
    }
}
