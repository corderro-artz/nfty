using System.CommandLine;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Cli.Tests;

/// <summary>
/// The command line around a recipe's own canvas: what <c>inspect</c> reports, <c>set recipe --canvas</c>,
/// the adoption <c>add recipe</c> prints, a manifest's <c>canvas</c> in <c>new recipe</c>, and the size
/// <c>preview</c> draws at. Each runs the real command on a real archive and reads the file back.
/// </summary>
public class RecipeCanvasCommandTests
{
    private static readonly InvocationConfiguration NonThrowing = new() { EnableDefaultExceptionHandler = false };

    private static int Run(params string[] args) =>
        CommandFactory.Build().Parse(args).Invoke(NonThrowing);

    private static (int code, string outText, string errText) Capture(params string[] args)
    {
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        using var outW = new StringWriter();
        using var errW = new StringWriter();
        Console.SetOut(outW);
        Console.SetError(errW);
        int code;
        try { code = Run(args); }
        finally { Console.SetOut(prevOut); Console.SetError(prevErr); }
        return (code, outW.ToString(), errW.ToString());
    }

    private static LoadedRecipe Recipe(string id, int w, int h, Dimensions? canvas = null) => new()
    {
        Manifest = new RecipeManifest(id, id.ToUpperInvariant(), new[] { "bg" },
            Array.Empty<IncompatibilityRule>(), Canvas: canvas),
        Ingredients = new[]
        {
            new LoadedIngredient
            {
                Manifest = new IngredientManifest("bg", "Bg", LayerKind.Custom, null,
                    new[] { new Variant("a", "A", 1) }),
                VariantImages = new Dictionary<string, Image<Rgba32>>
                { ["a"] = new Image<Rgba32>(w, h, new Rgba32(10, 20, 30, 255)) },
            },
        },
    };

    private static LoadedRecipe EmptyRecipe(string id, Dimensions? canvas = null) => new()
    {
        Manifest = new RecipeManifest(id, id.ToUpperInvariant(), Array.Empty<string>(),
            Array.Empty<IncompatibilityRule>(), Canvas: canvas),
        Ingredients = Array.Empty<LoadedIngredient>(),
    };

    /// <summary>Book default 4x4; "small" inherits it, "wide" states 6x2, "blank" has no art.</summary>
    private static string WriteBook(string dir, bool mixed, bool withBlank = false, double blankWeight = 0, bool invalidSibling = false)
    {
        var recipes = new List<LoadedRecipe> { Recipe("small", 4, 4) };
        recipes.Add(mixed ? Recipe("wide", 6, 2, new Dimensions(6, 2)) : Recipe("wide", 4, 4));
        if (withBlank) recipes.Add(EmptyRecipe("blank", new Dimensions(2, 3)));
        var weights = recipes.ToDictionary(r => r.Manifest.Id, _ => 1d);
        if (withBlank) weights["blank"] = blankWeight;
        if (invalidSibling) weights["orphan"] = 1;
        string path = Path.Combine(dir, "book.cbk");
        CookBookArchive.Write(path, new CookBookManifest("book", "Book", new Dimensions(4, 4),
            new Collection("Book", "", "B"), weights), recipes);
        foreach (var r in recipes) r.Dispose();
        return path;
    }

    private static void WithTemp(Action<string> body)
    {
        var tmp = Directory.CreateTempSubdirectory();
        try { body(tmp.FullName); }
        finally { tmp.Delete(recursive: true); }
    }

    [Fact]
    public void Inspect_a_uniform_book_prints_the_one_size_and_no_per_recipe_size()
    {
        WithTemp(dir =>
        {
            var (code, text, _) = Capture("inspect", WriteBook(dir, mixed: false));
            Assert.Equal(0, code);
            Assert.Contains("CookBook: Book (4x4)", text);
            Assert.DoesNotContain("mixed", text);
            Assert.DoesNotContain("canvas=", text);
        });
    }

    [Fact]
    public void Inspect_a_mixed_book_names_the_default_the_count_and_each_recipes_size()
    {
        WithTemp(dir =>
        {
            var (code, text, _) = Capture("inspect", WriteBook(dir, mixed: true));
            Assert.Equal(0, code);
            Assert.Contains("CookBook: Book (default 4x4, mixed: 2 sizes)", text);
            Assert.Contains("[small] (weight=1, canvas=4x4)", text);
            Assert.Contains("[wide] (weight=1, canvas=6x2)", text);
        });
    }

    [Fact]
    public void Inspect_a_loose_recipe_prints_its_stated_canvas_or_that_it_comes_from_the_book()
    {
        WithTemp(dir =>
        {
            string stated = Path.Combine(dir, "wide.rcp");
            using (var r = Recipe("wide", 6, 2, new Dimensions(6, 2))) RecipeArchive.Write(stated, r.Manifest, r.Ingredients);
            string plain = Path.Combine(dir, "small.rcp");
            using (var r = Recipe("small", 4, 4)) RecipeArchive.Write(plain, r.Manifest, r.Ingredients);

            Assert.Contains("canvas: 6x2", Capture("inspect", stated).outText);
            Assert.Contains("canvas: from book", Capture("inspect", plain).outText);
        });
    }

    [Fact]
    public void Inspect_a_mixed_menu_names_each_recipes_size()
    {
        WithTemp(dir =>
        {
            string mnu = Path.Combine(dir, "m.mnu");
            Assert.Equal(0, Run("menu", WriteBook(dir, mixed: true), "--out", mnu));
            var (code, text, _) = Capture("inspect", mnu);
            Assert.Equal(0, code);
            Assert.Contains("(default 4x4, mixed: 2 sizes)", text);
            Assert.Contains("canvas=6x2", text);
            Assert.Contains("canvas=4x4", text);
        });
    }

    [Fact]
    public void Inspect_a_uniform_menu_prints_the_one_size()
    {
        WithTemp(dir =>
        {
            string mnu = Path.Combine(dir, "m.mnu");
            Assert.Equal(0, Run("menu", WriteBook(dir, mixed: false), "--out", mnu));
            var (_, text, _) = Capture("inspect", mnu);
            Assert.Contains("Menu: Book (4x4)", text);
            Assert.DoesNotContain("canvas=", text);
        });
    }

    [Fact]
    public void Stats_prints_a_size_table_only_for_a_mixed_book()
    {
        WithTemp(dir =>
        {
            Assert.Contains("Canvas sizes:", Capture("stats", WriteBook(dir, mixed: true)).outText);
        });
        WithTemp(dir =>
        {
            Assert.DoesNotContain("Canvas sizes:", Capture("stats", WriteBook(dir, mixed: false)).outText);
        });
    }

    [Fact]
    public void Set_recipe_canvas_states_the_size_its_art_already_has_and_default_takes_it_back()
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: true);
            var (code, text, _) = Capture("set", "recipe", path, "--id", "small", "--canvas", "4x4");
            Assert.Equal(0, code);
            Assert.Contains("canvas 4x4", text);
            using (var book = CookBookArchive.Read(path))
                Assert.Equal(new Dimensions(4, 4), book.Recipes.Single(r => r.Manifest.Id == "small").Manifest.Canvas);

            Assert.Equal(0, Run("set", "recipe", path, "--id", "small", "--canvas", "default"));
            using (var book = CookBookArchive.Read(path))
                Assert.Null(book.Recipes.Single(r => r.Manifest.Id == "small").Manifest.Canvas);
        });
    }

    [Fact]
    public void Default_canvas_reset_on_shelved_empty_recipe_preserves_art_and_still_refuses_generation()
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: true, withBlank: true);
            Assert.Equal(0, Run("set", "recipe", path, "--id", "blank", "--canvas", "default"));
            using var book = CookBookArchive.Read(path);
            var blank = book.Recipes.Single(r => r.Manifest.Id == "blank");
            Assert.Null(blank.Manifest.Canvas);
            Assert.Equal(book.Manifest.Canvas, CookBookCanvas.Of(book.Manifest, blank.Manifest));
            Assert.Empty(blank.Ingredients);
            Assert.Equal(0, book.Manifest.RecipeWeights["blank"]);
            Assert.Equal(new Dimensions(6, 2), book.Recipes.Single(r => r.Manifest.Id == "wide").Manifest.Canvas);
            var output = Path.Combine(dir, "output");
            var error = Assert.Throws<InvalidOperationException>(() =>
                Run("generate", path, "--count", "1", "--out", output));
            Assert.Contains("empty layerOrder", error.Message);
            Assert.False(File.Exists(Path.Combine(output, "set.json")));
        });
    }

    [Theory]
    [InlineData(1, false, "empty layerOrder")]
    [InlineData(0, true, "unknown recipe 'orphan'")]
    public void Default_canvas_reset_does_not_hide_invalid_books(double blankWeight, bool invalidSibling, string problem)
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: true, withBlank: true,
                blankWeight: blankWeight, invalidSibling: invalidSibling);
            var before = File.ReadAllBytes(path);
            var (code, _, err) = Capture("set", "recipe", path, "--id", "blank", "--canvas", "default");
            Assert.Equal(1, code);
            Assert.Contains(problem, err);
            Assert.Equal(before, File.ReadAllBytes(path));
        });
    }

    [Fact]
    public void Set_recipe_canvas_is_refused_when_the_recipe_holds_art_of_another_size()
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: true);
            var ex = Assert.Throws<InvalidOperationException>(
                () => CommandFactory.Build().Parse(["set", "recipe", path, "--id", "small", "--canvas", "9x9"]).Invoke(NonThrowing));
            Assert.Contains("small", ex.Message, StringComparison.OrdinalIgnoreCase);
            using var book = CookBookArchive.Read(path);
            Assert.Null(book.Recipes.Single(r => r.Manifest.Id == "small").Manifest.Canvas);
        });
    }

    [Fact]
    public void Set_recipe_takes_weight_alone_canvas_alone_or_both_but_not_neither()
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: true);
            Assert.Equal(0, Run("set", "recipe", path, "--id", "small", "--weight", "5"));
            Assert.Equal(0, Run("set", "recipe", path, "--id", "wide", "--weight", "2", "--canvas", "6x2"));
            using (var book = CookBookArchive.Read(path))
            {
                Assert.Equal(5, book.Manifest.RecipeWeights["small"]);
                Assert.Equal(2, book.Manifest.RecipeWeights["wide"]);
                Assert.Equal(new Dimensions(6, 2), book.Recipes.Single(r => r.Manifest.Id == "wide").Manifest.Canvas);
            }
            Assert.Throws<InvalidOperationException>(
                () => CommandFactory.Build().Parse(["set", "recipe", path, "--id", "small"]).Invoke(NonThrowing));
        });
    }

    [Theory]
    [InlineData("32")]
    [InlineData("0x4")]
    [InlineData("axb")]
    [InlineData("-3x4")]
    public void Set_recipe_canvas_rejects_text_that_is_not_a_size(string bad)
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: false);
            Assert.NotEqual(0, Run("set", "recipe", path, "--id", "small", "--canvas", bad));
        });
    }

    [Fact]
    public void Add_recipe_adopts_a_part_of_another_size_and_says_so()
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: false);
            string rcp = Path.Combine(dir, "tall.rcp");
            using (var r = Recipe("tall", 3, 7)) RecipeArchive.Write(rcp, r.Manifest, r.Ingredients);

            var (code, text, _) = Capture("add", "recipe", path, "--rcp", rcp, "--weight", "1");
            Assert.Equal(0, code);
            Assert.Contains("adopted at 3x7", text);
            using var book = CookBookArchive.Read(path);
            Assert.Equal(new Dimensions(3, 7), book.Recipes.Single(r => r.Manifest.Id == "tall").Manifest.Canvas);
            Assert.Equal(new Dimensions(4, 4), book.Manifest.Canvas);
        });
    }

    [Fact]
    public void Add_recipe_of_the_books_own_size_stamps_nothing_and_prints_no_adoption()
    {
        WithTemp(dir =>
        {
            string path = WriteBook(dir, mixed: false);
            string rcp = Path.Combine(dir, "same.rcp");
            using (var r = Recipe("same", 4, 4)) RecipeArchive.Write(rcp, r.Manifest, r.Ingredients);

            var (code, text, _) = Capture("add", "recipe", path, "--rcp", rcp, "--weight", "1");
            Assert.Equal(0, code);
            Assert.DoesNotContain("adopted", text);
            using var book = CookBookArchive.Read(path);
            Assert.Null(book.Recipes.Single(r => r.Manifest.Id == "same").Manifest.Canvas);
        });
    }

    private static string NewRecipeFiles(string dir, Dimensions? canvas, int artW, int artH)
    {
        string ingredients = Path.Combine(dir, "ing");
        Directory.CreateDirectory(ingredients);
        using (var r = Recipe("wide", artW, artH))
            IngredientArchive.Write(Path.Combine(ingredients, "bg.igt"), r.Ingredients[0].Manifest,
                r.Ingredients[0].VariantImages, new Dictionary<string, DepthMap>());
        string manifest = Path.Combine(dir, "wide.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(
            new RecipeManifest("wide", "Wide", new[] { "bg" }, Array.Empty<IncompatibilityRule>(), Canvas: canvas),
            Json.Options));
        return manifest;
    }

    [Fact]
    public void New_recipe_keeps_a_manifest_canvas_and_checks_the_art_against_it()
    {
        WithTemp(dir =>
        {
            string manifest = NewRecipeFiles(dir, new Dimensions(6, 2), 6, 2);
            string outPath = Path.Combine(dir, "wide.rcp");
            Assert.Equal(0, Run("new", "recipe", outPath, "--manifest", manifest, "--ingredients", Path.Combine(dir, "ing")));
            using var recipe = RecipeArchive.Read(outPath);
            Assert.Equal(new Dimensions(6, 2), recipe.Manifest.Canvas);
        });
        WithTemp(dir =>
        {
            string manifest = NewRecipeFiles(dir, new Dimensions(6, 2), 4, 4);
            string outPath = Path.Combine(dir, "wide.rcp");
            var (code, _, err) = Capture("new", "recipe", outPath, "--manifest", manifest, "--ingredients", Path.Combine(dir, "ing"));
            Assert.Equal(1, code);
            Assert.Contains("6x2", err);
            Assert.False(File.Exists(outPath));
        });
    }

    [Fact]
    public void Preview_a_recipe_draws_at_its_stated_canvas()
    {
        WithTemp(dir =>
        {
            string rcp = Path.Combine(dir, "wide.rcp");
            using (var r = Recipe("wide", 6, 2, new Dimensions(6, 2))) RecipeArchive.Write(rcp, r.Manifest, r.Ingredients);
            string png = Path.Combine(dir, "p.png");
            Assert.Equal(0, Run("preview", rcp, "--seed", "s", "--out", png));
            using var img = Image.Load<Rgba32>(png);
            Assert.Equal((6, 2), (img.Width, img.Height));
        });
    }
}
