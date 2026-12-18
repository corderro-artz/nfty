using System.IO.Compression;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Publish;
using Nfty.Ticket;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>A Menu of a book whose recipes differ in size: schema 3's recipe <c>canvas</c>.</summary>
public class MenuCanvasTests
{
    private static LoadedRecipe Recipe(string id, Rgba32 fill, int w, int h, Dimensions? canvas) => new()
    {
        Manifest = new RecipeManifest(id, id, new[] { "L" }, Array.Empty<IncompatibilityRule>(), Canvas: canvas),
        Ingredients = new[]
        {
            new LoadedIngredient
            {
                Manifest = new IngredientManifest("L", "L", LayerKind.Custom, null, new[] { new Variant("v", "v", 1) }),
                VariantImages = new Dictionary<string, Image<Rgba32>> { ["v"] = new Image<Rgba32>(w, h, fill) },
            },
        },
    };

    /// <summary>Book default 2x2; recipe "a" inherits it, recipe "b" states 3x1.</summary>
    private static LoadedCookBook Mixed() => new()
    {
        Manifest = new CookBookManifest("cb", "Mixed", new Dimensions(2, 2),
            new Collection("Mixed", "d", "MIX"), new Dictionary<string, double> { ["a"] = 1, ["b"] = 1 }),
        Recipes = new[]
        {
            Recipe("a", new Rgba32(200, 30, 30, 255), 2, 2, null),
            Recipe("b", new Rgba32(30, 30, 200, 255), 3, 1, new Dimensions(3, 1)),
        },
    };

    private static LoadedCookBook Uniform() => new()
    {
        Manifest = new CookBookManifest("cb", "Uniform", new Dimensions(2, 2),
            new Collection("Uniform", "d", "UNI"), new Dictionary<string, double> { ["a"] = 1, ["b"] = 1 }),
        Recipes = new[]
        {
            Recipe("a", new Rgba32(200, 30, 30, 255), 2, 2, null),
            Recipe("b", new Rgba32(30, 30, 200, 255), 2, 2, null),
        },
    };

    private static string Temp() => Path.Combine(Directory.CreateTempSubdirectory().FullName, "m.mnu");

    [Fact]
    public void Projection_carries_the_recipe_canvas_and_the_effective_rule()
    {
        using var book = Mixed();
        var menu = MenuProjection.From(book);
        Assert.Null(menu.Recipes.Single(r => r.Id == "a").Canvas);
        Assert.Equal(new Dimensions(3, 1), menu.Recipes.Single(r => r.Id == "b").Canvas);
        Assert.Equal(new Dimensions(2, 2), menu.CanvasOf("a"));
        Assert.Equal(new Dimensions(3, 1), menu.CanvasOf("b"));
        Assert.Throws<KeyNotFoundException>(() => menu.CanvasOf("nope"));
    }

    [Fact]
    public void An_atlas_slot_is_the_widest_by_the_tallest_cell_and_each_cell_keeps_its_own_size()
    {
        using var book = Mixed();
        string mnu = Temp();
        MenuWriter.Write(book, mnu, new MenuWriteOptions { Art = MenuArtMode.Atlas });

        using var menu = MenuArchive.Open(mnu);
        var art = menu.Book.Art;
        // Two cells, two columns, one row; slot 3x2.
        Assert.Equal(6, art.AtlasWidth);
        Assert.Equal(2, art.AtlasHeight);
        var a = art.Cells.Single(c => c.Key == "a/L/v");
        var b = art.Cells.Single(c => c.Key == "b/L/v");
        Assert.Equal(new MenuCell("a/L/v", 0, 0, 2, 2), a);
        Assert.Equal(new MenuCell("b/L/v", 3, 0, 3, 1), b);

        using var atlas = Image.Load<Rgba32>(menu.ArtBytes("a/L/v"));
        Assert.Equal(new Rgba32(200, 30, 30, 255), atlas[1, 1]);
        Assert.Equal(new Rgba32(30, 30, 200, 255), atlas[5, 0]);
        Assert.Equal(new Rgba32(0, 0, 0, 0), atlas[3, 1]);   // below b's 3x1, still inside its slot
        Assert.Equal(new Rgba32(0, 0, 0, 0), atlas[2, 0]);   // right of a's 2x2, inside its slot
    }

    [Theory]
    [InlineData(MenuArtMode.Atlas)]
    [InlineData(MenuArtMode.Loose)]
    public void The_renderer_composites_at_the_rolled_recipes_size(MenuArtMode art)
    {
        using var book = Mixed();
        string mnu = Temp();
        MenuWriter.Write(book, mnu, new MenuWriteOptions { Art = art });

        using var menu = MenuArchive.Open(mnu);
        var prepared = Ticketer.Prepare(menu.Book);
        var rng = new SplitMix64Rng(SeedHash.ToUlong("canvas"));
        var sizes = new Dictionary<string, (int, int)>();
        for (int i = 0; i < 40 && sizes.Count < 2; i++)
        {
            var t = Ticketer.TryRoll(prepared, rng);
            if (t is null) continue;
            using var img = MenuRenderer.Render(menu, t);
            sizes[t.RecipeId] = (img.Width, img.Height);
            Assert.Equal(t.RecipeId == "a" ? new Rgba32(200, 30, 30, 255) : new Rgba32(30, 30, 200, 255), img[0, 0]);
        }
        Assert.Equal((2, 2), sizes["a"]);
        Assert.Equal((3, 1), sizes["b"]);
    }

    [Fact]
    public void The_recipe_canvas_round_trips_through_the_manifest_and_is_written_only_when_set()
    {
        using var book = Mixed();
        string mnu = Temp();
        MenuWriter.Write(book, mnu, new MenuWriteOptions { Art = MenuArtMode.Loose });
        using (var menu = MenuArchive.Open(mnu))
        {
            Assert.Equal(MenuSchema.Current, menu.Book.MenuSchemaVersion);
            Assert.Null(menu.Book.Recipes.Single(r => r.Id == "a").Canvas);
            Assert.Equal(new Dimensions(3, 1), menu.Book.Recipes.Single(r => r.Id == "b").Canvas);
        }
        using var doc = JsonDocument.Parse(ManifestText(mnu));
        var recipes = doc.RootElement.GetProperty("recipes").EnumerateArray().ToList();
        Assert.False(recipes.Single(r => r.GetProperty("id").GetString() == "a").TryGetProperty("canvas", out _));
        Assert.True(recipes.Single(r => r.GetProperty("id").GetString() == "b").TryGetProperty("canvas", out _));
    }

    private static string ManifestText(string mnu)
    {
        using var zip = ZipFile.OpenRead(mnu);
        using var r = new StreamReader(zip.GetEntry("manifest.json")!.Open());
        return r.ReadToEnd();
    }

    [Fact]
    public void A_single_size_book_packs_the_atlas_exactly_as_before_and_writes_no_recipe_canvas()
    {
        using var book = Uniform();
        string mnu = Temp();
        MenuWriter.Write(book, mnu, new MenuWriteOptions { Art = MenuArtMode.Atlas });

        using var menu = MenuArchive.Open(mnu);
        // Pinned layout of the pre-change writer: columns = ceil(sqrt(n)), slot = canvas, ordinal order.
        Assert.Equal(4, menu.Book.Art.AtlasWidth);
        Assert.Equal(2, menu.Book.Art.AtlasHeight);
        Assert.Equal(new[] { new MenuCell("a/L/v", 0, 0, 2, 2), new MenuCell("b/L/v", 2, 0, 2, 2) },
            menu.Book.Art.Cells.ToArray());
        Assert.DoesNotContain("\"canvas\":{\"width\":2,\"height\":2},\"layers\"", ManifestText(mnu));
        using var doc = JsonDocument.Parse(ManifestText(mnu));
        foreach (var r in doc.RootElement.GetProperty("recipes").EnumerateArray())
            Assert.False(r.TryGetProperty("canvas", out _));
    }

    [Fact]
    public void A_cell_of_the_wrong_size_for_its_recipe_is_refused_by_name()
    {
        using var book = Mixed();
        string mnu = Temp();
        MenuWriter.Write(book, mnu, new MenuWriteOptions { Art = MenuArtMode.Loose });
        var root = System.Text.Json.Nodes.JsonNode.Parse(ManifestText(mnu))!;
        var b = root["recipes"]!.AsArray().Single(r => (string?)r!["id"] == "b")!;
        b["canvas"]!["width"] = 2;
        b["canvas"]!["height"] = 2;
        string text = root.ToJsonString();
        using (var zip = ZipFile.Open(mnu, ZipArchiveMode.Update))
        {
            zip.GetEntry("manifest.json")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(text);
        }
        var ex = Assert.Throws<InvalidDataException>(() => MenuArchive.Open(mnu));
        Assert.Contains("recipe's canvas 2x2", ex.Message);
    }
}
