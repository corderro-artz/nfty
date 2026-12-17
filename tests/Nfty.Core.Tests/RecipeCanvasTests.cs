using System.IO.Compression;
using System.Text.Json;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>
/// Per-recipe canvas (spec 2026-12-17): a recipe may state its own canvas, the book's is the
/// default, and the effective size is <c>recipe.Canvas ?? book.Canvas</c> — one rule,
/// <see cref="CookBookCanvas"/>.
/// </summary>
public class RecipeCanvasTests
{
    private static readonly Rgba32 Red = new(200, 10, 10, 255);
    private static readonly Rgba32 Blue = new(10, 10, 200, 255);

    private static string TempPath(string name) =>
        Path.Combine(Directory.CreateTempSubdirectory().FullName, name);

    private static LoadedIngredient Ing(string id, int w, int h, Rgba32 fill, params string[] variants) => new()
    {
        Manifest = new IngredientManifest(id, id, LayerKind.Custom, null,
            variants.Select(v => new Variant(v, v, 1)).ToList()),
        VariantImages = variants.ToDictionary(v => v, _ => new Image<Rgba32>(w, h, fill)),
    };

    private static LoadedRecipe Recipe(string id, Dimensions? canvas, params LoadedIngredient[] ings) => new()
    {
        Manifest = new RecipeManifest(id, id, ings.Select(i => i.Manifest.Id).ToList(),
            Array.Empty<IncompatibilityRule>(), Canvas: canvas),
        Ingredients = ings,
    };

    private static LoadedCookBook Book(Dimensions canvas, params LoadedRecipe[] recipes) => new()
    {
        Manifest = new CookBookManifest("cb", "Mixed", canvas, new Collection("Mixed", "d", "MX"),
            recipes.ToDictionary(r => r.Manifest.Id, _ => 1.0)),
        Recipes = recipes,
    };

    // The 2x2 / 3x1 pair the spec names: "small" inherits the 2x2 default, "wide" states 3x1.
    private static LoadedCookBook MixedBook() => Book(new Dimensions(2, 2),
        Recipe("small", null, Ing("a", 2, 2, Red, "x", "y")),
        Recipe("wide", new Dimensions(3, 1), Ing("b", 3, 1, Blue, "x", "y")));

    private static string ManifestJson(ZipArchive zip)
    {
        using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open());
        return reader.ReadToEnd();
    }

    // ---- the rule -----------------------------------------------------------------------------

    [Fact]
    public void A_recipe_without_a_canvas_takes_the_books()
    {
        using var book = MixedBook();
        Assert.Equal(new Dimensions(2, 2), CookBookCanvas.Of(book, "small"));
        Assert.Equal(new Dimensions(3, 1), CookBookCanvas.Of(book, "wide"));
        Assert.Throws<ArgumentException>(() => CookBookCanvas.Of(book, "nope"));
    }

    [Fact]
    public void Mixed_is_derived_and_distinct_sizes_sort_by_width_then_height()
    {
        using var mixed = MixedBook();
        Assert.True(CookBookCanvas.IsMixed(mixed));
        Assert.Equal(new[] { new Dimensions(2, 2), new Dimensions(3, 1) }, CookBookCanvas.Distinct(mixed));

        // A recipe that states the default size is not a second size.
        using var same = Book(new Dimensions(2, 2),
            Recipe("a", null, Ing("a", 2, 2, Red, "x")),
            Recipe("b", new Dimensions(2, 2), Ing("b", 2, 2, Red, "x")));
        Assert.False(CookBookCanvas.IsMixed(same));
        Assert.Equal(new[] { new Dimensions(2, 2) }, CookBookCanvas.Distinct(same));

        using var tall = Book(new Dimensions(2, 2),
            Recipe("a", new Dimensions(2, 5), Ing("a", 2, 5, Red, "x")),
            Recipe("b", new Dimensions(2, 1), Ing("b", 2, 1, Red, "x")),
            Recipe("c", new Dimensions(1, 9), Ing("c", 1, 9, Red, "x")));
        Assert.Equal(new[] { new Dimensions(1, 9), new Dimensions(2, 1), new Dimensions(2, 5) },
            CookBookCanvas.Distinct(tall));
    }

    [Fact]
    public void An_empty_book_reports_its_default_alone()
    {
        using var empty = Book(new Dimensions(4, 4));
        Assert.Equal(new[] { new Dimensions(4, 4) }, CookBookCanvas.Distinct(empty));
        Assert.False(CookBookCanvas.IsMixed(empty));
    }

    // ---- archives ------------------------------------------------------------------------------

    [Fact]
    public void A_recipe_canvas_round_trips_through_rcp_and_cbk()
    {
        using var book = MixedBook();
        var cbk = TempPath("mixed.cbk");
        CookBookArchive.Write(cbk, book.Manifest, book.Recipes);
        using (var read = CookBookArchive.Read(cbk))
        {
            Assert.Null(read.Recipes.Single(r => r.Manifest.Id == "small").Manifest.Canvas);
            Assert.Equal(new Dimensions(3, 1), read.Recipes.Single(r => r.Manifest.Id == "wide").Manifest.Canvas);
            Assert.Empty(Validator.Validate(read));
        }

        var peeked = ArchivePeek.CookBookTree(cbk);
        Assert.Equal(new Dimensions(3, 1), CookBookCanvas.Of(peeked, "wide"));
        Assert.True(CookBookCanvas.IsMixed(peeked));

        var wide = book.Recipes.Single(r => r.Manifest.Id == "wide");
        var rcp = TempPath("wide.rcp");
        RecipeArchive.Write(rcp, wide.Manifest, wide.Ingredients);
        using var readRcp = RecipeArchive.Read(rcp);
        Assert.Equal(new Dimensions(3, 1), readRcp.Manifest.Canvas);
        Assert.Equal(new Dimensions(3, 1), ArchivePeek.Recipe(rcp).Canvas);
    }

    [Fact]
    public async Task The_async_writers_carry_the_canvas_too()
    {
        using var book = MixedBook();
        var cbk = TempPath("mixed.cbk");
        await CookBookArchive.WriteAsync(cbk, book.Manifest, book.Recipes, TestContext.Current.CancellationToken);
        using var read = await CookBookArchive.ReadAsync(cbk, TestContext.Current.CancellationToken);
        Assert.Equal(new Dimensions(3, 1), read.Recipes.Single(r => r.Manifest.Id == "wide").Manifest.Canvas);
    }

    [Fact]
    public void A_null_canvas_is_omitted_from_the_json_and_a_stated_one_is_written()
    {
        var none = JsonSerializer.Serialize(
            new RecipeManifest("r", "R", new[] { "a" }, Array.Empty<IncompatibilityRule>()), Json.Options);
        Assert.DoesNotContain("canvas", none, StringComparison.Ordinal);

        var some = JsonSerializer.Serialize(
            new RecipeManifest("r", "R", new[] { "a" }, Array.Empty<IncompatibilityRule>(),
                Canvas: new Dimensions(3, 1)), Json.Options);
        using var doc = JsonDocument.Parse(some);
        var canvas = doc.RootElement.GetProperty("canvas");
        Assert.Equal(3, canvas.GetProperty("width").GetInt32());
        Assert.Equal(1, canvas.GetProperty("height").GetInt32());
    }

    [Fact]
    public void A_book_with_no_overrides_writes_no_canvas_on_any_recipe()
    {
        using var book = Book(new Dimensions(2, 2),
            Recipe("a", null, Ing("a", 2, 2, Red, "x")),
            Recipe("b", null, Ing("b", 2, 2, Blue, "x")));
        var cbk = TempPath("plain.cbk");
        CookBookArchive.Write(cbk, book.Manifest, book.Recipes);

        using var zip = ZipFile.OpenRead(cbk);
        var recipeEntries = zip.Entries.Where(e => e.FullName.EndsWith(".rcp", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, recipeEntries.Count);
        foreach (var entry in recipeEntries)
        {
            using var inner = new ZipArchive(entry.Open(), ZipArchiveMode.Read);
            var json = ManifestJson(inner);
            Assert.DoesNotContain("\"canvas\"", json, StringComparison.Ordinal);
            Assert.Contains($"\"schemaVersion\": {Schema.Current}", json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_schema_2_recipe_reads_with_no_canvas()
    {
        var json = """
            {"id":"r","name":"R","layerOrder":[],"rules":[],"schemaVersion":2}
            """;
        var m = JsonSerializer.Deserialize<RecipeManifest>(json, Json.Options)!;
        Assert.Equal(2, m.SchemaVersion);
        Assert.Null(m.Canvas);
    }

    // ---- generation ----------------------------------------------------------------------------

    [Fact]
    public void A_mixed_book_cooks_each_asset_at_its_recipes_size()
    {
        using var book = MixedBook();
        using var set = Generator.Generate(book, new GenerateOptions(4, "mixed"));

        Assert.Equal(new[] { "small", "wide" }, set.Assets.Select(a => a.RecipeId).Distinct().Order(StringComparer.Ordinal));
        foreach (var asset in set.Assets)
        {
            var (w, h, fill) = asset.RecipeId == "small" ? (2, 2, Red) : (3, 1, Blue);
            Assert.Equal(w, asset.Image.Width);
            Assert.Equal(h, asset.Image.Height);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    Assert.Equal(fill, asset.Image[x, y]);
        }
    }

    [Fact]
    public void The_streaming_oracle_cooks_mixed_sizes_identically()
    {
        using var book = MixedBook();
        using var set = Generator.Generate(book, new GenerateOptions(4, "mixed"));
        var streamed = Generator.GenerateStreaming(book, new GenerateOptions(4, "mixed")).ToList();
        try
        {
            Assert.Equal(set.Assets.Select(a => a.Dna), streamed.Select(a => a.Dna));
            for (int i = 0; i < streamed.Count; i++)
            {
                Assert.Equal(set.Assets[i].Image.Size, streamed[i].Image.Size);
                Assert.True(PixelsEqual(set.Assets[i].Image, streamed[i].Image));
            }
        }
        finally
        {
            foreach (var a in streamed) a.Dispose();
        }
    }

    [Fact]
    public void Stating_the_default_canvas_changes_neither_pixels_nor_dna()
    {
        // Determinism: a recipe stating exactly the book's canvas is the same book as one stating
        // none — the size is not part of the roll, so the DNA and the pixels must not move.
        using var plain = Book(new Dimensions(2, 2),
            Recipe("a", null, Ing("a", 2, 2, Red, "x", "y")),
            Recipe("b", null, Ing("b", 2, 2, Blue, "x", "y")));
        using var stated = Book(new Dimensions(2, 2),
            Recipe("a", new Dimensions(2, 2), Ing("a", 2, 2, Red, "x", "y")),
            Recipe("b", new Dimensions(2, 2), Ing("b", 2, 2, Blue, "x", "y")));

        using var p = Generator.Generate(plain, new GenerateOptions(4, "same"));
        using var s = Generator.Generate(stated, new GenerateOptions(4, "same"));
        Assert.Equal(p.Assets.Select(a => a.Dna), s.Assets.Select(a => a.Dna));
        Assert.Equal(p.Assets.Select(a => a.RecipeId), s.Assets.Select(a => a.RecipeId));
        for (int i = 0; i < p.Assets.Count; i++)
            Assert.True(PixelsEqual(p.Assets[i].Image, s.Assets[i].Image));
    }

    [Fact]
    public void A_recipes_size_never_enters_its_dna()
    {
        // The same selection on a 2x2 and a 3x1 recipe of the same id hashes the same: size is
        // not identity. (Two recipes of different ids can never collide: the id is hashed.)
        using var small = Book(new Dimensions(2, 2), Recipe("r", null, Ing("a", 2, 2, Red, "x")));
        using var wide = Book(new Dimensions(2, 2), Recipe("r", new Dimensions(3, 1), Ing("a", 3, 1, Red, "x")));
        using var a = Generator.Generate(small, new GenerateOptions(1, "s"));
        using var b = Generator.Generate(wide, new GenerateOptions(1, "s"));
        Assert.Equal(a.Assets[0].Dna, b.Assets[0].Dna);
        Assert.Equal(new Size(3, 1), b.Assets[0].Image.Size);
    }

    private static bool PixelsEqual(Image<Rgba32> a, Image<Rgba32> b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
                if (a[x, y] != b[x, y]) return false;
        return true;
    }

    // ---- validation ----------------------------------------------------------------------------

    [Fact]
    public void A_variant_is_checked_against_its_recipes_canvas_not_the_books()
    {
        using var ok = MixedBook();
        Assert.Empty(Validator.Validate(ok));

        // "wide" states 3x1 but carries 2x2 art: wrong for its recipe even though 2x2 is the default.
        using var bad = Book(new Dimensions(2, 2),
            Recipe("wide", new Dimensions(3, 1), Ing("b", 2, 2, Blue, "x")));
        var problem = Assert.Single(Validator.Validate(bad));
        Assert.Contains("2x2", problem, StringComparison.Ordinal);
        Assert.Contains("expected canvas 3x1", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(4, -1)]
    public void A_stated_recipe_canvas_must_be_positive(int w, int h)
    {
        using var book = Book(new Dimensions(2, 2),
            Recipe("odd", new Dimensions(w, h), Ing("a", 2, 2, Red, "x")));
        var problems = Validator.Validate(book);
        Assert.Contains(problems, p => p.Contains("Recipe 'odd' has canvas", StringComparison.Ordinal)
            && p.Contains("must be positive", StringComparison.Ordinal));
    }

    [Fact]
    public void A_stated_recipe_canvas_may_not_exceed_the_pixel_ceiling()
    {
        using var book = Book(new Dimensions(2, 2),
            Recipe("huge", new Dimensions(20_000, 20_000), Ing("a", 2, 2, Red, "x")));
        Assert.Contains(Validator.Validate(book), p => p.Contains("Recipe 'huge' has canvas 20000x20000", StringComparison.Ordinal)
            && p.Contains("100,000,000 pixels", StringComparison.Ordinal));

        using var loose = Recipe("huge", new Dimensions(20_000, 20_000), Ing("a", 2, 2, Red, "x"));
        Assert.Contains(Validator.ValidateRecipe(loose), p => p.Contains("100,000,000 pixels", StringComparison.Ordinal));
    }

    [Fact]
    public void A_loose_recipe_with_a_canvas_checks_every_variant_against_it()
    {
        using var ok = Recipe("wide", new Dimensions(3, 1), Ing("b", 3, 1, Blue, "x"));
        Assert.Empty(Validator.ValidateRecipe(ok));

        using var bad = Recipe("wide", new Dimensions(3, 1), Ing("b", 2, 2, Blue, "x"));
        var problem = Assert.Single(Validator.ValidateRecipe(bad));
        Assert.Contains("expected the recipe's canvas 3x1", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_loose_recipe_without_a_canvas_only_needs_its_art_to_agree()
    {
        using var bad = Recipe("r", null, Ing("a", 2, 2, Red, "x"), Ing("b", 3, 1, Red, "y"));
        var problem = Assert.Single(Validator.ValidateRecipe(bad));
        Assert.Contains("differing sizes (2x2, 3x1)", problem, StringComparison.Ordinal);
        Assert.Contains("match each other", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("CookBook", problem, StringComparison.Ordinal);
    }

    // ---- edits ---------------------------------------------------------------------------------

    [Fact]
    public void Setting_a_canvas_on_an_empty_recipe_is_free()
    {
        using var book = Book(new Dimensions(2, 2), LoadedRecipe.Empty("r", "R"));
        var sized = CookBookEdits.SetRecipeCanvas(book, "r", new Dimensions(5, 7));
        Assert.Equal(new Dimensions(5, 7), CookBookCanvas.Of(sized, "r"));
        var back = CookBookEdits.SetRecipeCanvas(sized, "r", null);
        Assert.Null(back.Recipes.Single().Manifest.Canvas);
    }

    [Fact]
    public void Setting_a_canvas_the_art_is_not_is_refused_by_name()
    {
        using var book = MixedBook();
        var ex = Assert.Throws<InvalidOperationException>(
            () => CookBookEdits.SetRecipeCanvas(book, "wide", new Dimensions(4, 4)));
        Assert.Contains("Recipe 'wide' holds art at 3x1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("become 4x4", ex.Message, StringComparison.Ordinal);
        Assert.Contains("never resizes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Clearing_back_to_the_default_is_refused_unless_the_art_is_the_default_size()
    {
        using var book = MixedBook();
        var ex = Assert.Throws<InvalidOperationException>(
            () => CookBookEdits.SetRecipeCanvas(book, "wide", null));
        Assert.Contains("go back to the CookBook's default 2x2", ex.Message, StringComparison.Ordinal);

        // A recipe whose art IS the default size may drop its explicit canvas.
        using var explicitDefault = Book(new Dimensions(2, 2),
            Recipe("r", new Dimensions(2, 2), Ing("a", 2, 2, Red, "x")));
        var cleared = CookBookEdits.SetRecipeCanvas(explicitDefault, "r", null);
        Assert.Null(cleared.Recipes.Single().Manifest.Canvas);
        Assert.Empty(Validator.Validate(cleared));
    }

    [Fact]
    public void Setting_a_canvas_checks_the_value_and_the_recipe()
    {
        using var book = MixedBook();
        Assert.Throws<KeyNotFoundException>(() => CookBookEdits.SetRecipeCanvas(book, "nope", null));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CookBookEdits.SetRecipeCanvas(book, "small", new Dimensions(0, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CookBookEdits.SetRecipeCanvas(book, "small", new Dimensions(20_000, 20_000)));
    }

    [Fact]
    public void Other_edits_keep_a_recipes_canvas()
    {
        using var book = MixedBook();
        var wide = book.Recipes.Single(r => r.Manifest.Id == "wide");
        var size = new Dimensions(3, 1);

        var upserted = CookBookEdits.UpsertRecipe(book, wide, 5);
        Assert.Equal(size, CookBookCanvas.Of(upserted, "wide"));

        var withIng = CookBookEdits.UpsertIngredient(book, "wide", Ing("c", 3, 1, Red, "z"));
        Assert.Equal(size, CookBookCanvas.Of(withIng, "wide"));

        var withoutVariant = CookBookEdits.RemoveVariant(withIng, "wide", "b", "y");
        Assert.Equal(size, CookBookCanvas.Of(withoutVariant, "wide"));

        var withoutLayer = CookBookEdits.RemoveIngredient(withIng, "wide", "c");
        Assert.Equal(size, CookBookCanvas.Of(withoutLayer, "wide"));

        Assert.Equal(size, CookBookEdits.WithoutLayer(wide.Manifest, "b").Canvas);

        var moved = CookBookEdits.MoveRecipe(book, "wide", 0);
        Assert.Equal(size, CookBookCanvas.Of(moved, "wide"));
    }

    [Fact]
    public void A_recipe_whose_art_is_not_the_default_is_adopted_at_its_arts_size()
    {
        using var book = Book(new Dimensions(2, 2), Recipe("small", null, Ing("a", 2, 2, Red, "x")));
        using var incoming = Recipe("tall", null, Ing("t", 1, 4, Blue, "x", "y"));

        var (recipe, adopted) = CookBookEdits.AdoptCanvas(book, incoming);
        Assert.Equal(new Dimensions(1, 4), adopted);
        Assert.Equal(new Dimensions(1, 4), recipe.Manifest.Canvas);
        Assert.Same(incoming.Ingredients, recipe.Ingredients);

        var joined = CookBookEdits.UpsertRecipe(book, recipe, 1);
        Assert.Empty(Validator.Validate(joined));
        Assert.True(CookBookCanvas.IsMixed(joined));
    }

    [Fact]
    public void Adoption_stamps_nothing_when_there_is_nothing_to_adopt()
    {
        using var book = Book(new Dimensions(2, 2));

        // Art at the default size: the book stays override-free.
        using var fits = Recipe("fits", null, Ing("a", 2, 2, Red, "x"));
        var (r1, a1) = CookBookEdits.AdoptCanvas(book, fits);
        Assert.Null(a1);
        Assert.Same(fits, r1);

        // A stated canvas is kept as it is.
        using var stated = Recipe("stated", new Dimensions(3, 1), Ing("a", 3, 1, Red, "x"));
        var (r2, a2) = CookBookEdits.AdoptCanvas(book, stated);
        Assert.Null(a2);
        Assert.Same(stated, r2);

        // No art fits any canvas; art of two sizes is the Validator's to report.
        using var empty = LoadedRecipe.Empty("e", "E");
        Assert.Null(CookBookEdits.AdoptCanvas(book, empty).Adopted);
        using var ragged = Recipe("ragged", null, Ing("a", 2, 2, Red, "x"), Ing("b", 3, 1, Red, "y"));
        Assert.Null(CookBookEdits.AdoptCanvas(book, ragged).Adopted);
    }
}
