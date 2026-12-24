using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Model;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public sealed class CurrentSetFacadeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_and_rich_saved_archives_produce_one_native_wire_sync_async_and_owned_views(bool rich)
    {
        using var scratch = new Wave3SliceHarness();
        string source = scratch.PathTo("book.cbk"), first = scratch.PathTo("one"), second=scratch.PathTo("two");
        using (var author = Wave3SliceHarness.Hardware(rich)) CookBookArchive.WriteForNativeItems(source,author);
        var opts=Wave3SliceHarness.Options(3);
        var a=SetWriter.CookCurrent(source,opts,first);
        var b=await SetWriter.CookCurrentAsync(source,opts,second);
        Assert.Equal(a.SetId,b.SetId);
        Assert.Equal(Wave3SliceHarness.Tree(first),Wave3SliceHarness.Tree(second));
        Assert.False(Directory.Exists(Path.Combine(first,"metadata")));
        File.WriteAllText(Path.Combine(first,"UNRELATED.txt"),"not part of the Set");
        using var view=await SetReader.ReadCurrentAsync(Path.Combine(first,"set.json"));
        Assert.NotEqual(first,view.SourceDirectory);
        Assert.False(File.Exists(Path.Combine(view.SourceDirectory,"UNRELATED.txt")));
        Assert.All(view.Items,i => Assert.Equal(i.Dna, i.Native!.Dna));
        Assert.All(view.Items,i => Assert.Equal(Wave3SliceHarness.Digest(i.ImagePath),
            i.Native!.ResourceHashes[$"images/{SetLayout.Stem(i.Number)}.png"]));
        string pack=scratch.PathTo("complete.set");
        await SetWriter.PackCurrentAsync(first,pack);
        string owned;
        using(var reopened=SetReader.ReadCurrent(pack))
        {
            owned=reopened.SourceDirectory;
            Assert.Equal(view.Items.Select(x=>x.Native!.Dna),reopened.Items.Select(x=>x.Native!.Dna));
        }
        Assert.False(Directory.Exists(owned));
        var firstImage=Path.Combine(first,"images","0001.png");
        File.WriteAllText(firstImage,"changed after the view opened");
        Assert.NotEqual(Wave3SliceHarness.Digest(firstImage),Wave3SliceHarness.Digest(view.Items[0].ImagePath));
        await Assert.ThrowsAnyAsync<Exception>(()=>SetReader.ReadCurrentAsync(first));
    }

    [Fact]
    public async Task Callback_does_not_receive_generator_images_and_extension_keeps_recorded_settings_and_old_media()
    {
        using var scratch=new Wave3SliceHarness();
        string path=scratch.PathTo("private.cbk"), orig=scratch.PathTo("first"), reference=scratch.PathTo("reference");
        using(var author=Wave3SliceHarness.Hardware()) CookBookArchive.WriteForNativeItems(path,author);
        var options=Wave3SliceHarness.Options(2);
        var ordinary=SetWriter.CookCurrent(path, options, reference);
        var receipt=await SetWriter.CookCurrentAsync(path,options,orig,modelerFactory:(copy,recorded)=>
        {
            Assert.Null(recorded);
            foreach(var image in copy.Recipes.SelectMany(r=>r.Ingredients).SelectMany(i=>i.VariantImages.Values))
                image[1,1]=new Rgba32(255,0,255);
            return new SetModeler(copy,new RiseOptions());
        });
        Assert.NotNull(receipt.Models);
        Assert.NotEqual(ordinary.SetId,receipt.SetId);
        Assert.Equal(Wave3SliceHarness.Digest(Path.Combine(reference,"images/0001.png")),
            Wave3SliceHarness.Digest(Path.Combine(orig,"images/0001.png")));
        var old=Wave3SliceHarness.Tree(orig);
        string packed=scratch.PathTo("input.set"), next=scratch.PathTo("grown");
        SetWriter.PackCurrent(orig,packed);
        var extended=await SetWriter.ExtendCurrentAsync(path,packed,next,options with {Count=1,Seed="next"},
            modelerFactory:(book,recorded)=>new SetModeler(book,ModelTokens.OptionsOf(Assert.IsType<SetModels>(recorded))));
        Assert.Equal(receipt.SetId,extended.SetId);
        Assert.Equal(3,extended.Count);
        Assert.Equal(old,Wave3SliceHarness.Tree(orig));
        using var prior=SetReader.ReadCurrent(orig);
        using var grown=await SetReader.ReadCurrentAsync(next);
        for(int i=0;i<2;i++) Assert.Equal(prior.Items[i].Native!.ResourceHashes,grown.Items[i].Native!.ResourceHashes);
        Assert.Equal(prior.Items[0].Native!.DropRates.Generation,grown.Items[0].Native!.DropRates.Generation);
        string bad=scratch.PathTo("wrong");
        await Assert.ThrowsAnyAsync<Exception>(()=>SetWriter.ExtendCurrentAsync(path,orig,bad,options));
        Assert.False(Path.Exists(bad));
        await Assert.ThrowsAnyAsync<IOException>(()=>SetWriter.CookCurrentAsync(path,options,orig));
        Assert.Equal(old,Wave3SliceHarness.Tree(orig));
    }

    [Fact]
    public void Book_scoped_pricing_uses_this_books_ids_and_roll_mode_not_the_stored_snapshot()
    {
        using var root=new Wave3SliceHarness();
        using var hardware=Wave3SliceHarness.Hardware();
        using var medical=Wave3SliceHarness.Medical();
        string gpu=root.PathTo("hardware.cbk"), med=root.PathTo("medical.cbk"), dir=root.PathTo("set");
        CookBookArchive.WriteForNativeItems(gpu,hardware);
        CookBookArchive.WriteForNativeItems(med,medical);
        SetWriter.CookCurrent(gpu,Wave3SliceHarness.Options(20),dir);
        using var set=SetReader.ReadCurrent(dir);
        var item=set.Items.First(i=>i.Native!.Selection.Any(s=>s.IngredientId=="cooler" && s.VariantId=="long") &&
            i.Native.Selection.Any(s=>s.IngredientId=="badge" && s.VariantId is null));
        using var source=CookBookArchive.ReadForNativeItems(gpu);
        using var different=CookBookArchive.ReadForNativeItems(med);
        Assert.Equal(1d/16,item.Native!.DropRates.Generation.Probability);
        var weighted=Nfty.Core.Stats.SelectionOdds.Prepare(PeekedCookBook.Of(source));
        var forced=Nfty.Core.Stats.SelectionOdds.Prepare(PeekedCookBook.Of(source),"gpu");
        var unrelated=Nfty.Core.Stats.SelectionOdds.Prepare(PeekedCookBook.Of(different));
        Assert.False(unrelated.Of(item).IsKnown);
        Assert.Equal(1d/4,forced.Of(item).Probability);
        Assert.Equal(1d/16,weighted.Of(item).Probability);
        Assert.Equal(1d/16,item.Native.DropRates.Generation.Probability);
    }

    [Fact]
    public async Task Declined_historical_source_occupied_dest_and_cancellation_never_touch_original()
    {
        using var scratch=new Wave3SliceHarness();
        string old=Wave3SliceHarness.RepoFile("tests","fixtures","VaporPets.cbk");
        string dest=scratch.PathTo("new"), path=scratch.PathTo("book.cbk");
        await Assert.ThrowsAnyAsync<Exception>(()=>SetWriter.CookCurrentAsync(old,Wave3SliceHarness.Options(1),dest));
        Assert.False(Path.Exists(dest));
        using(var author=Wave3SliceHarness.Hardware()) CookBookArchive.WriteForNativeItems(path,author);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SetWriter.CookCurrentAsync(path,Wave3SliceHarness.Options(1),dest,ct:new(true)));
        Assert.False(Path.Exists(dest));
        Assert.False(Directory.EnumerateDirectories(scratch.Dir,".nfty-stage-*").Any());
    }
}
