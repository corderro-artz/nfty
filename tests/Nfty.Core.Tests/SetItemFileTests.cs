using System.Text;
using System.Text.Json;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish.Profiles;

namespace Nfty.Core.Tests;

public class SetItemFileTests
{
    // Seven real issued IDs, not a synthetic pair with a hole at the start.
    private static (string Book,string Folder) Cook(Wave3SliceHarness h)
    {
        string dir=h.PathTo("current");
        using var author=Wave3SliceHarness.Hardware(false);
        string book=CurrentSetFixture.Cook(author,Wave3SliceHarness.Options(7),dir);
        return (book,dir);
    }

    [Theory]
    [InlineData("read","null")]
    [InlineData("async","null")]
    [InlineData("pack","null")]
    [InlineData("extend","null")]
    [InlineData("read","{ truncated")]
    [InlineData("async","{ truncated")]
    public async Task A_null_or_unparsable_item_is_named_by_every_current_reader(string reader,string content)
    {
        using var h=new Wave3SliceHarness();
        var (book,dir)=Cook(h);
        File.WriteAllText(Path.Combine(dir,"nfty","0007.json"),content);
        var before=Wave3SliceHarness.Tree(dir);
        async Task Run()
        {
            switch (reader)
            {
                case "read": SetReader.ReadCurrent(dir).Dispose(); break;
                case "async": (await SetReader.ReadCurrentAsync(dir)).Dispose(); break;
                case "pack": await SetWriter.PackCurrentAsync(dir,h.PathTo("out.set")); break;
                default: await SetWriter.ExtendCurrentAsync(book,dir,h.PathTo("grown"),Wave3SliceHarness.Options(1));break;
            }
        }
        var ex=await Assert.ThrowsAsync<InvalidDataException>(Run);
        Assert.Contains("nfty/0007.json",ex.Message,StringComparison.Ordinal);
        Assert.DoesNotContain(content,ex.Message,StringComparison.Ordinal);
        Assert.Equal(before,Wave3SliceHarness.Tree(dir));
        Assert.False(Path.Exists(h.PathTo("out.set")));
        Assert.False(Path.Exists(h.PathTo("grown")));
    }

    [Theory]
    [InlineData("{ truncated")]
    [InlineData("null")]
    [InlineData("{\"name\":null,\"description\":\"d\",\"image\":\"i.png\",\"attributes\":[]}")]
    [InlineData("{\"name\":\"n\",\"description\":\"d\",\"image\":null,\"attributes\":[]}")]
    public void An_invalid_public_token_is_rejected_as_public_but_never_read_or_copied_on_native_extend(string json)
    {
        using var h=new Wave3SliceHarness();
        var (book,dir)=Cook(h);
        var pub=Directory.CreateDirectory(Path.Combine(dir,"metadata")).FullName;
        File.WriteAllText(Path.Combine(pub,"0007.json"),json);
        Assert.ThrowsAny<JsonException>(()=>PublicToken.Read(Encoding.UTF8.GetBytes(json),PublicTarget.OpenSea));
        var before=Wave3SliceHarness.Tree(dir);
        string dest=h.PathTo("grown");
        var result=SetWriter.ExtendCurrent(book,dir,dest,Wave3SliceHarness.Options(1));
        Assert.Equal(8,result.Count);
        Assert.False(Directory.Exists(Path.Combine(dest,"metadata")));
        Assert.Equal(before,Wave3SliceHarness.Tree(dir));
        using var old=SetReader.ReadCurrent(dir);
        using var after=SetReader.ReadCurrent(dest);
        Assert.Equal(old.Items.Select(i=>i.Dna),after.Items.Take(7).Select(i=>i.Dna));
    }
}
