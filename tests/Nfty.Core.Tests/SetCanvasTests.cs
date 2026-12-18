using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Community;
using Nfty.Core.Stats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>
/// A Set whose recipes differ in size (spec 2026-12-17): <c>set.json</c> records the sizes only when
/// they differ, extend keeps them, the spritesheet anchors each asset bottom-center in the largest
/// cell, and the community gallery lists every size.
/// </summary>
public class SetCanvasTests
{
    private static readonly Rgba32 Red = new(200, 10, 10, 255);
    private static readonly Rgba32 Blue = new(10, 10, 200, 255);

    private static LoadedIngredient Ing(string id, int w, int h, Rgba32 fill, params string[] variants) => new()
    {
        Manifest = new IngredientManifest(id, id, LayerKind.Custom, null,
            variants.Select(v => new Variant(v, v, 1)).ToList()),
        VariantImages = variants.ToDictionary(v => v, _ => new Image<Rgba32>(w, h, fill)),
    };

    private static LoadedRecipe Recipe(string id, Dimensions? canvas, LoadedIngredient ing) => new()
    {
        Manifest = new RecipeManifest(id, id, [ing.Manifest.Id], Array.Empty<IncompatibilityRule>(), Canvas: canvas),
        Ingredients = [ing],
    };

    private static LoadedCookBook Book(Dimensions canvas, params LoadedRecipe[] recipes) => new()
    {
        Manifest = new CookBookManifest("cb", "Mixed", canvas, new Collection("Mixed", "d", "MX"),
            recipes.ToDictionary(r => r.Manifest.Id, _ => 1.0)),
        Recipes = recipes,
    };

    /// <summary>"small" inherits the book's 2x2, "tall" states 3x4 — the pair the spritesheet test names.</summary>
    private static LoadedCookBook Mixed(int tallHeight = 4) => Book(new Dimensions(2, 2),
        Recipe("small", null, Ing("a", 2, 2, Red, "v0", "v1", "v2", "v3", "v4", "v5")),
        Recipe("tall", new Dimensions(3, tallHeight), Ing("b", 3, tallHeight, Blue, "v0", "v1", "v2", "v3", "v4", "v5")));

    private static LoadedCookBook Single() => Book(new Dimensions(2, 2),
        Recipe("small", null, Ing("a", 2, 2, Red, "v0", "v1", "v2", "v3", "v4", "v5")),
        Recipe("other", null, Ing("b", 2, 2, Blue, "v0", "v1", "v2", "v3", "v4", "v5")));

    private static string Cook(LoadedCookBook book, int count, string seed = "canvas")
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        using var set = Generator.Generate(book, new GenerateOptions(count, seed));
        SetWriter.Write(set, dir, pack: false);
        return dir;
    }

    private static void Extend(LoadedCookBook book, string dir, int count, string seed = "more")
    {
        var existing = SetWriter.ReadExisting(dir);
        using var set = Generator.Generate(book, new GenerateOptions(count, seed),
            existing.Dnas, existing.NextNumber);
        SetWriter.Write(set, dir, pack: false);
    }

    private static string SetJson(string dir) => File.ReadAllText(Path.Combine(dir, "set.json"));

    private static Dictionary<string, string>? Block(string dir)
    {
        using var doc = JsonDocument.Parse(SetJson(dir));
        return doc.RootElement.TryGetProperty("canvases", out var c)
            ? c.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
            : null;
    }

    // ---- set.json -----------------------------------------------------------------------------

    [Fact]
    public void A_mixed_set_records_each_recipes_size_and_a_single_size_set_records_nothing()
    {
        string mixed = Cook(Mixed(), 6);
        Assert.Equal(new Dictionary<string, string> { ["small"] = "2x2", ["tall"] = "3x4" }, Block(mixed));

        string single = Cook(Single(), 6);
        Assert.DoesNotContain("canvases", SetJson(single), StringComparison.Ordinal);
        Assert.Null(SetReader.Read(single).Manifest.Canvases);
    }

    [Fact]
    public void A_single_size_set_json_is_the_bytes_it_was_before_the_field_existed()
    {
        string dir = Cook(Single(), 4);
        var manifest = JsonSerializer.Deserialize<SetManifest>(SetJson(dir), Json.Options)!;
        Assert.Null(manifest.Canvases);
        // Re-serializing without the field reproduces the file byte for byte: the field adds nothing when null.
        string again = JsonSerializer.Serialize(manifest, Json.Options);
        Assert.Equal(SetJson(dir).TrimEnd(), again.TrimEnd());
    }

    [Fact]
    public void Extend_keeps_the_block_and_a_size_change_is_refused_before_any_write()
    {
        string dir = Cook(Mixed(), 4);
        Extend(Mixed(), dir, 2);
        Assert.Equal(new Dictionary<string, string> { ["small"] = "2x2", ["tall"] = "3x4" }, Block(dir));

        string before = SetJson(dir);
        // set-index.txt is a cache the rollback drops on any failed run (ReadExisting walks the files
        // instead), so it is not part of what a refusal must leave alone.
        List<string> Files() => Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "set-index.txt").Order(StringComparer.Ordinal).ToList();
        var files = Files();
        var ex = Assert.Throws<InvalidOperationException>(() => Extend(Mixed(tallHeight: 5), dir, 2, "again"));
        Assert.Contains("'tall'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("3x4", ex.Message, StringComparison.Ordinal);
        Assert.Contains("3x5", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, SetJson(dir));
        Assert.Equal(files, Files());
    }

    [Fact]
    public void A_set_with_no_block_extends_unchanged_and_a_new_size_makes_it_mixed()
    {
        // An older Set: one size, no block. Extending it with the same book changes nothing about canvases.
        string dir = Cook(Single(), 4);
        Extend(Single(), dir, 2);
        Assert.Null(Block(dir));

        // A recipe it does not hold yet may join at its own size: the Set becomes mixed and says so.
        using var grown = Book(new Dimensions(2, 2),
            Recipe("small", null, Ing("a", 2, 2, Red, "v0", "v1", "v2", "v3", "v4", "v5")),
            Recipe("other", null, Ing("b", 2, 2, Blue, "v0", "v1", "v2", "v3", "v4", "v5")),
            Recipe("tall", new Dimensions(3, 4), Ing("c", 3, 4, Blue, "v0", "v1", "v2", "v3", "v4", "v5")));
        using (var set = Generator.Generate(grown, new GenerateOptions(3, "tall-only", RecipeId: "tall"),
                   SetWriter.ReadExisting(dir).Dnas, SetWriter.ReadExisting(dir).NextNumber))
            SetWriter.Write(set, dir, pack: false);
        Assert.Equal(new Dictionary<string, string> { ["other"] = "2x2", ["small"] = "2x2", ["tall"] = "3x4" },
            Block(dir));
    }

    [Fact]
    public void A_recipe_that_changes_size_in_a_set_with_no_block_is_refused()
    {
        string dir = Cook(Single(), 4);
        using var changed = Book(new Dimensions(2, 2),
            Recipe("small", new Dimensions(3, 3), Ing("a", 3, 3, Red, "v0", "v1", "v2", "v3", "v4", "v5")),
            Recipe("other", new Dimensions(3, 3), Ing("b", 3, 3, Blue, "v0", "v1", "v2", "v3", "v4", "v5")));
        var ex = Assert.Throws<InvalidOperationException>(() => Extend(changed, dir, 2));
        Assert.Contains("2x2", ex.Message, StringComparison.Ordinal);
        Assert.Contains("3x3", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_set_report_lists_the_sizes_by_recipe()
    {
        using var set = SetReader.Read(Cook(Mixed(), 4));
        string report = SetReport.Render(set);
        Assert.Contains("Canvases (2 sizes, by recipe id):", report, StringComparison.Ordinal);
        Assert.Contains("small", report, StringComparison.Ordinal);
        Assert.Contains("3x4", report, StringComparison.Ordinal);

        using var plain = SetReader.Read(Cook(Single(), 4));
        Assert.DoesNotContain("Canvases", SetReport.Render(plain), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("32x48", 32, 48)]
    [InlineData("1x1", 1, 1)]
    public void A_recorded_size_reads_back(string text, int w, int h) =>
        Assert.Equal(new Dimensions(w, h), SetCanvases.Parse(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("32")]
    [InlineData("x32")]
    [InlineData("0x4")]
    [InlineData("-1x4")]
    [InlineData("3 x 4")]
    public void An_unreadable_size_is_absent(string? text) => Assert.Null(SetCanvases.Parse(text));

    // ---- the spritesheet -----------------------------------------------------------------------

    [Theory]
    [InlineData(3, 4, 2, 2, 0, 2)]
    [InlineData(4, 4, 4, 4, 0, 0)]
    [InlineData(5, 3, 2, 1, 1, 2)]
    public void The_cell_offset_is_bottom_center(int cw, int ch, int w, int h, int x, int y) =>
        Assert.Equal(new Point(x, y), SpriteSheet.CellOffset(cw, ch, w, h));

    [Fact]
    public void A_two_by_two_asset_lands_bottom_center_in_a_three_by_four_cell()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        string small = Path.Combine(dir, "small.png"), tall = Path.Combine(dir, "tall.png");
        using (var a = new Image<Rgba32>(2, 2, Red)) a.SaveAsPng(small);
        using (var b = new Image<Rgba32>(3, 4, Blue)) b.SaveAsPng(tall);
        var items = new[]
        {
            new SetItem(1, small, "d1", "small", [], []),
            new SetItem(2, tall, "d2", "tall", [], []),
        };
        string png = Path.Combine(dir, "sheet.png");
        SpriteSheet.Write(items, new SpriteSheetLayout(2, 1, 3, 4, SheetGrid.BottomCenter), png);

        using var sheet = Image.Load<Rgba32>(png);
        Assert.Equal(6, sheet.Width);
        Assert.Equal(4, sheet.Height);
        var clear = new Rgba32(0, 0, 0, 0);
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 3; x++)
        {
            bool inside = x is >= 0 and < 2 && y is >= 2 and < 4;
            Assert.Equal(inside ? Red : clear, sheet[x, y]);
            Assert.Equal(Blue, sheet[3 + x, y]);
        }

        var grid = SheetGrid.Read(png);
        Assert.Equal(SheetGrid.BottomCenter, grid!.Anchor);
    }

    [Fact]
    public void The_anchor_is_written_only_when_stated_and_read_leniently()
    {
        Assert.Equal("cols=2;rows=1;cell=3x4;count=2", new SheetGrid(2, 1, 3, 4, 2).ToChunkText());
        Assert.Equal("cols=2;rows=1;cell=3x4;count=2;anchor=bottom-center",
            new SheetGrid(2, 1, 3, 4, 2, SheetGrid.BottomCenter).ToChunkText());

        Assert.Equal(SheetGrid.BottomCenter, SheetGrid.Parse("cols=2;rows=1;cell=3x4;count=2;anchor=bottom-center")!.Anchor);
        Assert.Null(SheetGrid.Parse("cols=2;rows=1;cell=3x4;count=2")!.Anchor);
        Assert.Null(SheetGrid.Parse("cols=2;rows=1;cell=3x4;count=2;anchor="));  // strict on values, as every key is
        Assert.NotNull(SheetGrid.Parse("cols=2;rows=1;cell=3x4;count=2;future=1;anchor=bottom-center"));
    }

    [Fact]
    public void A_mixed_sets_sheet_uses_the_largest_cell_and_the_plan_says_so()
    {
        string dir = Cook(Mixed(), 6);
        var options = ExportOptions.For(ExportPreset.AssetPack) with { SpriteSheet = true };
        var plan = SetExporter.Plan(dir, options);
        Assert.Equal(3, plan.SpriteSheet!.CellWidth);
        Assert.Equal(4, plan.SpriteSheet.CellHeight);
        Assert.Equal(SheetGrid.BottomCenter, plan.SpriteSheet.Anchor);
        Assert.Contains(plan.Parts(), p => p.Contains("cell 3x4 (largest), anchor bottom-center", StringComparison.Ordinal));

        string single = Cook(Single(), 6);
        var plain = SetExporter.Plan(single, options);
        Assert.Null(plain.SpriteSheet!.Anchor);
        Assert.DoesNotContain(plain.Parts(), p => p.Contains("anchor", StringComparison.Ordinal));
    }

    // ---- community -----------------------------------------------------------------------------

    [Fact]
    public async Task Share_check_judges_each_asset_against_its_own_recipes_size()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        using (var cooked = Generator.Generate(Mixed(), new GenerateOptions(6, "canvas")))
            SetWriter.Write(cooked, dir, pack: true);
        string set = SetLayout.PackedPath(dir);

        var facts = await ShareCheck.CheckAsync(set, TestContext.Current.CancellationToken);
        Assert.Empty(facts.Problems);
        Assert.Equal([new CommunityCanvas(2, 2), new CommunityCanvas(3, 4)], facts.Canvases);
    }

    [Fact]
    public void Canvas_words_name_one_size_or_the_range()
    {
        Assert.Equal("32 x 32", ShareRules.CanvasWords([new CommunityCanvas(32, 32)]));
        Assert.Equal("3 sizes (16 x 16 to 64 x 64)", ShareRules.CanvasWords(
            [new CommunityCanvas(16, 16), new CommunityCanvas(32, 48), new CommunityCanvas(64, 64)]));
        Assert.Equal("600 assets, 32 x 32", ShareRules.AssetsAndCanvases(600, [new CommunityCanvas(32, 32)]));
    }

    [Fact]
    public void A_canvas_list_is_distinct_and_sorted_and_its_largest_is_per_axis()
    {
        var list = CommunityCanvas.ListOf([new(32, 48), new(16, 64), new(32, 48), new(16, 16)]);
        Assert.Equal([new CommunityCanvas(16, 16), new CommunityCanvas(16, 64), new CommunityCanvas(32, 48)], list);
        Assert.Equal(new CommunityCanvas(32, 64), CommunityCanvas.Largest(list));
    }

    [Fact]
    public async Task A_mixed_preview_has_the_largest_cell_and_checks_against_it()
    {
        string dir = Cook(Mixed(), 6);
        using var set = SetReader.Read(dir);
        var sizes = new[] { new CommunityCanvas(2, 2), new CommunityCanvas(3, 4) };
        string png = Path.Combine(Directory.CreateTempSubdirectory().FullName, "preview.png");
        await CommunityPreview.WriteAsync(set.Items, sizes, png, TestContext.Current.CancellationToken);

        var grid = SheetGrid.Read(png)!;
        Assert.Equal((3, 4), (grid.CellWidth, grid.CellHeight));
        Assert.Equal(SheetGrid.BottomCenter, grid.Anchor);
        Assert.Empty(CommunityPreview.Check(png, sizes));
        Assert.NotEmpty(CommunityPreview.Check(png, [new CommunityCanvas(2, 2)]));
    }
}
