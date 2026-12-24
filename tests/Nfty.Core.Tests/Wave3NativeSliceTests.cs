using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using SixLabors.ImageSharp;
using static Nfty.Core.Tests.Wave3SliceHarness;

namespace Nfty.Core.Tests;

public sealed class Wave3NativeSliceTests
{
    [Fact]
    public async Task Mixed_native_cook_can_be_read_and_projected_without_the_source_or_marketplace_siblings()
    {
        using var h=new Wave3SliceHarness();
        using var authored=Hardware();
        string src=h.PathTo("source.cbk"), dir=h.PathTo("set");
        CookBookArchive.WriteForNativeItems(src,authored);
        string sourceHash=Digest(src);
        using(var saved=await CookBookArchive.ReadForNativeItemsAsync(src))
        {
            Assert.Equal(sourceHash,saved.SourceSha256);
            await SetWriter.CookNativeAsync(saved,Options(512),dir,SetId,Pool());
        }
        File.Delete(src); // Only our temporary archive. The consumer below has no mutable book to consult.
        Assert.False(Directory.Exists(Path.Combine(dir,"metadata")));
        var manifest=ReadJson(Path.Combine(dir,"set.json"));
        Assert.Equal(1,manifest.GetProperty("format").GetInt32());
        Assert.Equal("native",manifest.GetProperty("kind").GetString());
        Assert.Equal(512,manifest.GetProperty("count").GetInt32());
        Assert.Equal(512,(await SetReader.ReadNativeAsync(dir)).Count);
        var all=NativeRows(dir).ToArray();
        Assert.Equal(512,all.Length);
        // Same ordered IDs, weights, seed, art and options, but *no* item declarations.
        // Source the oracle from a real ordinary archive using the pre-existing generator.
        using var stripped=Hardware(rich:false);
        string ordinaryArchive=h.PathTo("art.cbk");
        CookBookArchive.Write(ordinaryArchive,stripped.Manifest,stripped.Recipes);
        using var ordinarySource=CookBookArchive.Read(ordinaryArchive);
        using var oracle=Generator.Generate(ordinarySource,Options(512));
        Assert.Equal(Enumerable.Range(1,512),all.Select(r=>r.Json.GetProperty("setNumber").GetInt32()));
        foreach(var (row,index) in all.Select((r,i)=>(r.Json,i)))
            AssertActualAppearance(oracle.Assets[index],row,dir);
        var longBare=all.Where(r=>LongBare(r.Json)).ToArray();
        Assert.Equal(31,longBare.Length);
        foreach(var (path,row) in all)
        {
            Assert.Equal(1,row.GetProperty("format").GetInt32());
            Assert.Equal(SetId,row.GetProperty("setId").GetString());
            Assert.Equal(Seed,row.GetProperty("seed").GetString());
            Assert.Equal(sourceHash,row.GetProperty("bookDigest").GetString());
            Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("dna").GetString()));
            var resources=row.GetProperty("resources").EnumerateArray().ToArray();
            var png=Assert.Single(resources,r=>r.GetProperty("path").GetString()!.EndsWith(".png",StringComparison.OrdinalIgnoreCase));
            string file=Path.Combine(dir,png.GetProperty("path").GetString()!);
            Assert.Equal(Digest(file),png.GetProperty("sha256").GetString());
            var image=Image.Identify(file);
            Assert.Equal(64,image.Width);
            Assert.Equal(row.GetProperty("recipe").GetString()=="gpu" ? 32 : 64,image.Height);
            Assert.Equal(image.Width,row.GetProperty("canvas").GetProperty("width").GetInt32());
            Assert.Equal(image.Height,row.GetProperty("canvas").GetProperty("height").GetInt32());
            Assert.Equal(row.GetProperty("setNumber").GetInt32(),int.Parse(Path.GetFileNameWithoutExtension(path),
                System.Globalization.CultureInfo.InvariantCulture));
        }
        var longItem=longBare[0];
        var native=longItem.Json;
        var item=native.GetProperty("item");
        Assert.Equal(Target,item.GetProperty("key").Deserialize<DefinitionKey>(Json.Options));
        var facts=item.GetProperty("components").GetProperty("pc:gpu").GetProperty("value");
        Assert.Equal(3,facts.GetProperty("fans").GetInt64());
        Assert.Equal(285,facts.GetProperty("lengthMm").GetInt64());
        Assert.Equal(115,facts.GetProperty("boardW").GetInt64());
        Assert.Equal(8,facts.GetProperty("memoryGB").GetInt64());
        Assert.False(item.GetProperty("components").GetProperty("game:item").GetProperty("value").TryGetProperty("badge",out _));
        var policy=native.GetProperty("policy");
        Assert.Equal(1,policy.GetProperty("algorithmVersion").GetInt32());
        Assert.False(policy.GetProperty("uniqueDna").GetBoolean());
        var nativeRarity=native.GetProperty("rarity").EnumerateArray().ToArray();
        Assert.NotEmpty(nativeRarity);
        Assert.DoesNotContain(nativeRarity,v=>v.GetProperty("trait_type").GetString() is "Tier" or "VRAM (GB)");
        var rate=native.GetProperty("dropRates");
        Assert.Equal(1,rate.GetProperty("format").GetInt32());
        Assert.Equal("exact",rate.GetProperty("generation").GetProperty("certainty").GetString());
        Assert.Equal(0.0625,rate.GetProperty("generation").GetProperty("probability").GetDouble());
        Assert.Equal(31,rate.GetProperty("observed").GetProperty("count").GetInt32());
        Assert.Equal(512,rate.GetProperty("observed").GetProperty("setSize").GetInt32());
        var game=Assert.Single(rate.GetProperty("game").EnumerateArray());
        Assert.Equal(0.05m,game.GetProperty("probability").GetDecimal());
        Assert.Equal("fixture:parts",game.GetProperty("poolId").GetString());

        var standalone=h.PathTo("detached-native.json");
        File.Copy(longItem.Path,standalone);
        var read=SetReader.ReadNativeItem(standalone);
        var token=SetReader.ProjectNative(read,Public).Token.ToUtf8();
        int n=native.GetProperty("setNumber").GetInt32();
        var golden=JsonNode.Parse(Fixture("opensea.expected.json").GetRawText())!.AsObject();
        golden["name"]="Clockout #"+n;
        golden["image"]="https://example.com/images/"+n.ToString("D4",System.Globalization.CultureInfo.InvariantCulture)+".png";
        golden.Remove("animation_url"); // Model generation was not requested; do not invent a GLB link.
        Assert.True(JsonNode.DeepEquals(golden,JsonNode.Parse(token)),Encoding.UTF8.GetString(token));
        var pubRows=JsonNode.Parse(token)!["attributes"]!.AsArray();
        Assert.Equal(8,pubRows[^1]!["value"]!.GetValue<int>());
        var present=all.First(r=>r.Json.GetProperty("recipe").GetString()=="gpu" &&
            Selection(r.Json).Any(s=>s is {IngredientId:"badge",VariantId:"on"}));
        Assert.Equal(Canary,present.Json.GetProperty("item").GetProperty("components").GetProperty("game:item")
            .GetProperty("value").GetProperty("badge").GetString());
        var presentPublic=SetReader.ProjectNative(SetReader.ReadNativeItem(present.Path),Public).Token.ToUtf8();
        foreach(var b in new[]{token,presentPublic})
            foreach(var privateText in new[]{Canary,"lengthMm","boardW","fans","dropRates","observed","lowerBound",
                "poolId","fixture:parts",SetId,sourceHash,Seed,Target.Family,Target.ComponentDigest})
                Assert.DoesNotContain(privateText,Encoding.UTF8.GetString(b),StringComparison.Ordinal);
        var shortGpu=all.First(r=>r.Json.GetProperty("recipe").GetString()=="gpu" &&
            Selection(r.Json).Any(s=>s is {IngredientId:"cooler",VariantId:"short"}));
        var shortFacts=shortGpu.Json.GetProperty("item").GetProperty("components").GetProperty("pc:gpu").GetProperty("value");
        Assert.Equal(2,shortFacts.GetProperty("fans").GetInt32());
        Assert.Equal(199,shortFacts.GetProperty("lengthMm").GetInt32());
    }

    [Fact]
    public void Ordinary_frozen_art_cooks_with_no_game_declaration_or_invented_game_rates()
    {
        using var h=new Wave3SliceHarness();
        using var source=CookBookArchive.ReadForNativeItems(RepoFile("tests","fixtures","v4","VaporPets.cbk"));
        Assert.Null(source.Manifest.ItemMetadata);
        var dir=h.PathTo("ordinary");
        SetWriter.CookNative(source,Options(8),dir,"plain-art");
        Assert.Equal(8,SetReader.ReadNative(dir).Count);
        // This historical current-format art book contains an always-present static skin and dynamic aura.
        using var ordinarySource=CookBookArchive.Read(RepoFile("tests","fixtures","v4","VaporPets.cbk"));
        using var oracle=Generator.Generate(ordinarySource,Options(8));
        var rows=NativeRows(dir).ToArray();
        Assert.Equal(8,rows.Length);
        Assert.Equal(Enumerable.Range(1,8),rows.Select(r=>r.Json.GetProperty("setNumber").GetInt32()));
        foreach(var (_,row) in rows)
        {
            var genuine=oracle.Assets[row.GetProperty("setNumber").GetInt32()-1];
            AssertActualAppearance(genuine,row,dir);
            var exact=Selection(row);
            foreach(var id in new[]{"skin","aura"})
            {
                var color=Assert.Single(genuine.ColorRolls,c=>c.LayerId==id);
                var picked=Assert.Single(exact,c=>c.IngredientId==id);
                Assert.NotNull(color.H); Assert.NotNull(color.S);
                Assert.Equal(color.H,picked.ExactH);
                Assert.Equal(color.S,picked.ExactS);
            }
            var item=row.GetProperty("item");
            Assert.False(item.TryGetProperty("key",out var k) && k.ValueKind!=JsonValueKind.Null);
            Assert.Empty(item.GetProperty("components").EnumerateObject());
            var rates=row.GetProperty("dropRates");
            Assert.Empty(rates.GetProperty("game").EnumerateArray());
            Assert.Equal(8,rates.GetProperty("observed").GetProperty("setSize").GetInt32());
        }
        Assert.False(Directory.Exists(Path.Combine(dir,"metadata")));
    }

    [Fact]
    public void Medical_consumer_gets_health_and_inventory_from_one_standalone_item_and_no_game_balance_leaks()
    {
        using var h=new Wave3SliceHarness();
        using var authoring=Medical();
        string book=h.PathTo("medical.cbk"),dir=h.PathTo("medical");
        CookBookArchive.WriteForNativeItems(book,authoring);
        using(var saved=CookBookArchive.ReadForNativeItems(book))
            SetWriter.CookNative(saved,Options(1),dir,"med-set");
        var sample=Assert.Single(NativeRows(dir));
        var facts=sample.Json.GetProperty("item");
        var expected=Fixture("medical.expected.json");
        Assert.Equal(expected.GetProperty("family").GetString(),facts.GetProperty("key").GetProperty("family").GetString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.GetProperty("components").GetRawText()),
            JsonNode.Parse(facts.GetProperty("components").GetRawText())));
        var token=SetReader.ProjectNative(SetReader.ReadNativeItem(sample.Path),Public).Token.ToUtf8();
        using var opened=JsonDocument.Parse(token);
        var visual=opened.RootElement.GetProperty("attributes").EnumerateArray();
        Assert.Single(visual,r=>r.GetProperty("trait_type").GetString()=="Closure" && r.GetProperty("value").GetString()=="Zip pulls");
        var text=Encoding.UTF8.GetString(token);
        foreach(var key in expected.GetProperty("publicForbidden").EnumerateArray()) Assert.DoesNotContain(key.GetString()!,text);
        Assert.DoesNotContain("dropRates",text);
        Assert.DoesNotContain("loot:trauma-kit",text);
        Assert.DoesNotContain(expected.GetProperty("catalogId").GetString()!,text);
    }
}
