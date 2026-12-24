using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Demo;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Ticket;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public class WaveOneBoundaryTests
{
    private static SetManifest Example => new("Parts", 0, "s", null, "test", [], []);
    private static JsonObject Manifest() =>
        JsonSerializer.SerializeToNode(Example, Json.Options)!.AsObject();

    [Theory]
    [InlineData("format", null)]
    [InlineData("format", "2")]
    [InlineData("kind", null)]
    [InlineData("kind", "\"community\"")]
    [InlineData("kind", "\"unknown\"")]
    public async Task Invalid_set_envelope_refuses_before_sync_async_index_or_item_reads(string key, string? replacement)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var m = Manifest();
            if (replacement is null) m.Remove(key); else m[key] = JsonNode.Parse(replacement);
            var path = Path.Combine(dir.FullName, "set.json");
            File.WriteAllText(path, m.ToJsonString());
            var sentinels = File.ReadAllBytes(path);
            var items = Directory.CreateDirectory(Path.Combine(dir.FullName, "nfty"));
            File.WriteAllText(Path.Combine(items.FullName, "0001.json"), "not an item");
            Assert.Throws<CorruptSetException>(() => SetReader.IsSetFolder(dir.FullName));
            Assert.Throws<CorruptSetException>(() => SetReader.Read(dir.FullName));
            Assert.Throws<CorruptSetException>(() => SetReader.SummarizeCurrent(dir.FullName));
            await Assert.ThrowsAsync<CorruptSetException>(() => SetReader.SummarizeCurrentAsync(dir.FullName));
            Assert.Equal(sentinels, File.ReadAllBytes(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Ambiguous_discriminators_are_rejected_and_valid_native_header_reopens()
    {
        var good = Manifest().ToJsonString();
        Assert.Equal(1, NativeSetContract.Parse(good, "set.json").Format);
        Assert.Throws<CorruptSetException>(() => NativeSetContract.Parse("{\"format\":1," + good[1..], "set.json"));
    }

    [Fact]
    public void Artist_cooks_current_working_set_without_any_custom_declarations()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string book=DemoCookBook.WriteTo(dir.FullName), working=Path.Combine(dir.FullName,"cooked");
            SetWriter.CookCurrent(book,new(1,"wave-one"),working);
            var pack=Path.Combine(dir.FullName,"cooked.set");
            SetWriter.PackCurrent(working,pack);
            using var set = SetReader.ReadCurrent(pack);
            Assert.NotNull(set.Items.Single().Native);
            Assert.False(Directory.Exists(Path.Combine(working,"metadata")));
            Assert.Equal("native", set.Manifest.Kind);
            Assert.Equal(1, set.Manifest.Format);
            Assert.Single(set.Items);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(MenuArtMode.Atlas)]
    [InlineData(MenuArtMode.Loose)]
    public void Real_written_menu_keeps_roll_graph_but_no_private_authoring_bytes(MenuArtMode mode)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            static ItemMetadataBlock Private(string owner) => new() { Family = "PRIVATE_SENTINEL_" + owner };
            using var b = new LoadedCookBook
            {
                Manifest = new CookBookManifest("b", "B", new(2, 2), new("B", "D", "B"), new Dictionary<string, double> { ["r"] = 1 }) { ItemMetadata = Private("book") },
                Recipes = [new LoadedRecipe
                {
                    Manifest = new RecipeManifest("r", "R", ["i"], []) { ItemMetadata = Private("recipe") },
                    Ingredients = [new LoadedIngredient
                    {
                        Manifest = new IngredientManifest("i", "I", LayerKind.Custom, null,
                            [new Variant("v", "Visible", 1) { ItemMetadata = Private("variant") }]) { ItemMetadata = Private("ingredient") },
                        VariantImages = new Dictionary<string, Image<Rgba32>> { ["v"] = new(2, 2, new Rgba32(1,2,3,255)) }
                    }]
                }]
            };
            var path = Path.Combine(directory.FullName, "proof.mnu");
            MenuWriter.Write(b, path, new() { Art = mode });
            using var archive = ZipFile.OpenRead(path);
            using var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open());
            var json = reader.ReadToEnd();
            Assert.DoesNotContain("PRIVATE_SENTINEL_", json);
            Assert.DoesNotContain("itemMetadata", json);
            Assert.Contains("Visible", json);
            using var actual = MenuArchive.Open(path);
            Assert.Equal("v", actual.Book.Recipes.Single().Layers.Single().Variants.Single().Id);
            Assert.Throws<InvalidOperationException>(() => Generator.Generate(b, new(1, "not-ready-to-cook")));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Structured_request_round_trips_an_explicit_omission_and_keeps_exact_colors()
    {
        var r = new ItemSelectionRequest(1,"pinned","gpu",[new("cooler","long") { ExactH=12.25, ExactS=0.125 }, new("badge", null)]);
        var read = JsonSerializer.Deserialize<ItemSelectionRequest>(JsonSerializer.Serialize(r, Json.Options), Json.Options)!;
        Assert.Equal(r.Layers.ToArray(), read.Layers.ToArray());
        Assert.Null(read.Layers[1].VariantId);
    }
}
