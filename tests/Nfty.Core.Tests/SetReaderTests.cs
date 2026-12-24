using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.Core.Tests;

public class SetReaderTests
{
    // Minimal 1-recipe, 2-variant custom cookbook (custom = no colorization) with an 8x8 canvas.
    private static LoadedCookBook TinyBook()
    {
        LoadedIngredient Ing() => new()
        {
            Manifest = new IngredientManifest("bg", "bg", LayerKind.Custom, null,
                new[] { new Variant("a", "A", 1), new Variant("b", "B", 1) }),
            VariantImages = new Dictionary<string, Image<Rgba32>>
                { ["a"] = new(8, 8), ["b"] = new(8, 8) },
        };
        var recipe = new LoadedRecipe
        {
            Manifest = new RecipeManifest("cat", "Cat", new[] { "bg" }, System.Array.Empty<IncompatibilityRule>()),
            Ingredients = new[] { Ing() },
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Book", new Dimensions(8, 8),
                new Collection("VaporCats", "desc", "VC"), new Dictionary<string, double> { ["cat"] = 100 }),
            Recipes = new[] { recipe },
        };
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("manifest")]
    [InlineData("archive")]
    public void Cookbook_search_hint_is_separate_from_owned_media_and_never_trusted(string kind)
    {
        using var h=new Wave3SliceHarness();
        string folder=h.PathTo("set"), source=h.PathTo("real.cbk");
        using var book=TinyBook(); CurrentSetFixture.Save(book,source);
        SetWriter.CookCurrent(source,new(1,"hint"),folder);
        string location=folder, expected=folder;
        if(kind=="archive"){location=h.PathTo("packed.set"); SetWriter.PackCurrent(folder,location); expected=h.Dir;}
        if(kind=="manifest") location=Path.Combine(folder,"set.json");
        using var set=SetReader.ReadCurrent(location);
        Assert.Equal(Path.GetFullPath(expected),set.CookbookSearchDirectory);
        Assert.NotEqual(set.SourceDirectory,set.CookbookSearchDirectory);
        Assert.StartsWith(set.SourceDirectory,set.Items[0].ImagePath,StringComparison.Ordinal);
        string verified=Wave3SliceHarness.Digest(set.Items[0].ImagePath);
        File.WriteAllText(Path.Combine(folder,"images","0001.png"),"changed after loading");
        Assert.Equal(verified,Wave3SliceHarness.Digest(set.Items[0].ImagePath));
        File.WriteAllText(Path.Combine(expected,"wrong.cbk"),"unrelated");
        Assert.NotEqual(set.Manifest.CookbookSha256,Wave3SliceHarness.Digest(Path.Combine(expected,"wrong.cbk")));
        Assert.Equal(Wave3SliceHarness.Digest(source),set.Manifest.CookbookSha256);
        Assert.DoesNotContain("cookbookSearchDirectory",System.Text.Json.JsonSerializer.Serialize(set,Json.Options),StringComparison.OrdinalIgnoreCase);
    }

    private static string CookTo(bool pack)
    {
        string root=Directory.CreateTempSubdirectory().FullName, dir=Path.Combine(root,"set");
        using var book=TinyBook();
        CurrentSetFixture.Cook(book,new GenerateOptions(2,"seed1"),dir);
        if (pack) SetWriter.PackCurrent(dir,dir+".set");
        return dir;
    }

    [Fact]
    public async Task A_canceled_read_of_a_packed_set_throws_and_opens_nothing()
    {
        var dir = CookTo(pack: true);
        var archive = dir+".set";
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SetReader.ReadCurrentAsync(archive, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SetReader.ReadCurrentAsync(dir, cts.Token));
    }

    /// <summary>Hands out temp directories under one root the test owns, so "nothing left behind"
    /// can be asserted without racing other tests over the shared TEMP.</summary>
    private static (string Root, Func<string> NewTemp) TempRoot()
    {
        var root = Directory.CreateTempSubdirectory("nfty-set-root-").FullName;
        return (root, () => Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName);
    }

    [Fact]
    public async Task An_archive_that_fails_to_unpack_leaves_no_temp_copy()
    {
        var bad = Path.Combine(Directory.CreateTempSubdirectory().FullName, "broken.set");
        File.WriteAllText(bad, "not a zip");
        var (root, newTemp) = TempRoot();

        Assert.ThrowsAny<Exception>(() => SetReader.ReadCurrentOwnedAsync(bad,default,newTemp).GetAwaiter().GetResult());
        await Assert.ThrowsAnyAsync<Exception>(() => SetReader.ReadCurrentOwnedAsync(bad, CancellationToken.None, newTemp));
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public async Task A_canceled_unpack_leaves_no_temp_copy()
    {
        var archive = CookTo(pack:true)+".set";
        var (root, newTemp) = TempRoot();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SetReader.ReadCurrentOwnedAsync(archive, cts.Token, newTemp));
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void A_read_canceled_between_assets_stops_and_deletes_the_unpacked_copy()
    {
        string dir=CookTo(pack:true);
        var (root,newTemp)=TempRoot();
        using var cts=new CancellationTokenSource();
        int seen=0;
        var progress=new InlineRead(p=>{seen=p.Done; if(p.Done==1) cts.Cancel();});
        Assert.ThrowsAny<OperationCanceledException>(()=>SetReader.ReadCurrentOwnedAsync(dir+".set",cts.Token,newTemp,progress).GetAwaiter().GetResult());
        Assert.Equal(1,seen);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public void A_SET_PAST_TEN_THOUSAND_ASSETS_LOADS_IN_NUMBER_ORDER()
    {
        // A sparse hand-built set would now be invalid. Exercise the actual four-to-five-digit
        // boundary on a real issued, contiguous collection, never by fabricating hashes or rows.
        using var scratch=new Wave3SliceHarness();
        using var book=TinyBook();
        string dir=scratch.PathTo("large");
        CurrentSetFixture.Cook(book,new GenerateOptions(10001,"thousand-boundary",EnforceUniqueDna:false),dir);
        using var read=SetReader.ReadCurrent(dir);
        Assert.Equal(Enumerable.Range(1,10001),read.Items.Select(i=>i.Number));
        Assert.Equal(new[]{"9999.png","10000.png","10001.png"},read.Items.Skip(9998).Select(i=>Path.GetFileName(i.ImagePath)));
        Assert.All(read.Items.Skip(9998),i=>Assert.Equal(i.Number,i.Native!.SetNumber));
    }

    private sealed class InlineRead(Action<SetReadProgress> callback):IProgress<SetReadProgress>
    { public void Report(SetReadProgress value)=>callback(value); }

    [Fact]
    public void Reads_a_cooked_folder()
    {
        var dir = CookTo(pack: false);
        using var loaded = SetReader.ReadCurrent(dir);
        Assert.Equal("VaporCats", loaded.Manifest.Name);
        Assert.Equal(2, loaded.Manifest.Count);
        Assert.Equal(2, loaded.Items.Count);
        Assert.All(loaded.Items, i => Assert.True(File.Exists(i.ImagePath)));
        Assert.All(loaded.Items, i => Assert.False(string.IsNullOrEmpty(i.Dna)));
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Reads_a_packed_set_and_cleans_up_temp_on_dispose()
    {
        var dir = CookTo(pack: true);
        string archive=dir+".set";
        string? tempSeen;
        using (var loaded = SetReader.ReadCurrent(archive))
        {
            Assert.Equal(2, loaded.Items.Count);
            tempSeen = Path.GetDirectoryName(loaded.Items[0].ImagePath);   // inside the extracted temp dir
            Assert.True(File.Exists(loaded.Items[0].ImagePath));
        }
        // after Dispose, the extracted temp dir is gone (the archive + original dir remain)
        Assert.False(Directory.Exists(Path.GetDirectoryName(tempSeen!)));
        Assert.True(File.Exists(archive));
        // Packaging never places an archive inside a working Set.
        Assert.False(File.Exists(Path.Combine(dir,"set.set")));
        Directory.Delete(Path.GetDirectoryName(dir)!,recursive:true);
    }

    [Fact]
    public void Missing_set_json_throws()
    {
        var empty = Directory.CreateTempSubdirectory().FullName;
        Assert.ThrowsAny<System.Exception>(() => SetReader.ReadCurrent(empty));
        Directory.Delete(empty, recursive: true);
    }
}
