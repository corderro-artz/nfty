using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;

namespace Nfty.Core.Tests;

/// <summary>Current fixtures exercise the full art-only format; historical archives are never overwritten.</summary>
public class FixtureArchiveTests
{
    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "fixtures", "v4", name);

    [Theory]
    [InlineData("VaporPets.cbk", 2)]
    [InlineData("cat.rcp", 2)]
    [InlineData("aura.igt", 2)]
    [InlineData("v3/Mixed.cbk", 3)]
    public void Historical_authoring_archives_are_rejected_by_version(string name, int version)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "fixtures", name);
        byte[] before = File.ReadAllBytes(path);
        var error = Assert.Throws<UnsupportedSchemaVersionException>(() =>
        {
            using IDisposable asset = Path.GetExtension(path) switch
            {
                ".cbk" => CookBookArchive.Read(path),
                ".rcp" => RecipeArchive.Read(path),
                _ => IngredientArchive.Read(path),
            };
        });
        Assert.Equal(version, error.Found);
        Assert.Equal(4, error.Supported);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void The_cookbook_fixture_still_reads()
    {
        using var book = CookBookArchive.Read(Fixture("VaporPets.cbk"));

        Assert.Equal("VaporPets", book.Manifest.Name);
        Assert.Equal(new Dimensions(8, 8), book.Manifest.Canvas);
        Assert.Equal("VPET", book.Manifest.Collection.Symbol);
        Assert.Equal(100, book.Manifest.RecipeWeights["cat"]);
        Assert.Equal(4, book.Manifest.SchemaVersion);
        Assert.Equal(Schema.Oldest, book.Manifest.SchemaVersion);
    }

    [Fact]
    public void The_cookbook_fixture_carries_all_three_layer_kinds()
    {
        // The point of this fixture: one real archive exercising every kind at once.
        using var book = CookBookArchive.Read(Fixture("VaporPets.cbk"));
        var recipe = Assert.Single(book.Recipes);
        var byId = recipe.Ingredients.ToDictionary(i => i.Manifest.Id);

        Assert.Equal(new[] { "bg", "skin", "aura" }, recipe.Manifest.LayerOrder);
        Assert.Equal(LayerKind.Custom, byId["bg"].Manifest.Kind);
        Assert.Equal(LayerKind.Static, byId["skin"].Manifest.Kind);
        Assert.Equal(LayerKind.Dynamic, byId["aura"].Manifest.Kind);

        Assert.Null(byId["bg"].Manifest.Colorization);
        Assert.Single(byId["skin"].Manifest.Colorization!.Entries);
        Assert.Equal(2, byId["aura"].Manifest.Colorization!.Entries.Count);
    }

    [Fact]
    public void Every_current_fixture_manifest_is_schema_4_with_no_partial_alpha()
    {
        // PartialAlpha is a recomputed listing cache, not authored
        // data — these placeholder images are all fully opaque or fully transparent per pixel,
        // so it must read false at every level, nested included.
        using var book = CookBookArchive.Read(Fixture("VaporPets.cbk"));
        using var recipe = RecipeArchive.Read(Fixture("cat.rcp"));
        using var ing = IngredientArchive.Read(Fixture("aura.igt"));

        Assert.Equal(4, book.Manifest.SchemaVersion);
        Assert.False(book.Manifest.PartialAlpha);

        var nestedRecipe = Assert.Single(book.Recipes);
        Assert.Equal(4, nestedRecipe.Manifest.SchemaVersion);
        Assert.False(nestedRecipe.Manifest.PartialAlpha);
        Assert.Equal(4, recipe.Manifest.SchemaVersion);
        Assert.False(recipe.Manifest.PartialAlpha);

        foreach (var i in nestedRecipe.Ingredients)
        {
            Assert.Equal(4, i.Manifest.SchemaVersion);
            Assert.False(i.Manifest.PartialAlpha);
        }
        Assert.Equal(4, ing.Manifest.SchemaVersion);
        Assert.False(ing.Manifest.PartialAlpha);
    }

    [Fact]
    public void The_stored_partial_alpha_flag_is_also_false_at_every_peeked_level()
    {
        // The test above reads through *Archive.Read, which RECOMPUTES PartialAlpha from decoded
        // pixels on every read — so it cannot tell a correctly-stored flag from one the reader
        // silently overwrote. ArchivePeek.CookBookTree is the one reader that trusts the manifest's
        // own stored value: it decodes nothing, so a wrong flag here is a wrong flag on disk.
        var tree = ArchivePeek.CookBookTree(Fixture("VaporPets.cbk"));

        Assert.False(tree.Manifest.PartialAlpha);
        var recipe = Assert.Single(tree.Recipes);
        Assert.False(recipe.Manifest.PartialAlpha);
        foreach (var ing in recipe.Ingredients)
            Assert.False(ing.PartialAlpha);
    }

    [Fact]
    public void The_aura_glow_variant_carries_its_painted_depth_map()
    {
        // The current fixture exercises depth/{variantId}.dep: glow's top half was painted
        // front 2 / back 1 over every solid pixel; the bottom half, and spark entirely, were left
        // untouched (flat, so spark gets no depth/ entry at all — see IngredientArchive.Write).
        using var ing = IngredientArchive.Read(Fixture("aura.igt"));

        Assert.True(ing.Depths.TryGetValue("glow", out var glow));
        var image = ing.VariantImages["glow"];
        Assert.Equal(image.Width, glow!.Width);
        Assert.Equal(image.Height, glow.Height);

        // A solid pixel in the top half: painted.
        Assert.Equal(2, glow.Front(0, 0));
        Assert.Equal(1, glow.Back(0, 0));
        // A solid pixel in the bottom half: never painted.
        Assert.Equal(0, glow.Front(0, image.Height - 1));
        Assert.Equal(0, glow.Back(0, image.Height - 1));

        Assert.False(ing.Depths.ContainsKey("spark"));
    }

    [Fact]
    public void The_cookbook_fixture_carries_its_incompatibility_rule()
    {
        using var book = CookBookArchive.Read(Fixture("VaporPets.cbk"));

        var rule = Assert.Single(book.Recipes.Single().Manifest.Rules);

        Assert.Equal(RuleType.Exclude, rule.Type);
        Assert.Equal(new RuleTarget("bg", "grid"), rule.When);
        Assert.Equal(new RuleTarget("aura", "spark"), Assert.Single(rule.Targets));
    }

    [Fact]
    public void The_cookbook_fixture_is_valid()
    {
        using var book = CookBookArchive.Read(Fixture("VaporPets.cbk"));

        Assert.Empty(Validator.Validate(book));
    }

    [Fact]
    public void The_cookbook_fixture_generates_and_honours_its_rule()
    {
        using var book = CookBookArchive.Read(Fixture("VaporPets.cbk"));
        using var set = Generator.Generate(book, new GenerateOptions(12, "vapor"));

        Assert.Equal(12, set.Assets.Count);
        Assert.Equal(12, set.Assets.Select(a => a.Dna).Distinct().Count());

        // The rule: Grid background excludes the Spark aura.
        foreach (var asset in set.Assets)
        {
            var chosen = asset.Traits.ToDictionary(t => t.IngredientId, t => t.VariantId);
            Assert.False(chosen["bg"] == "grid" && chosen["aura"] == "spark");
        }
    }

    [Fact]
    public void The_recipe_fixture_reads_standalone()
    {
        using var recipe = RecipeArchive.Read(Fixture("cat.rcp"));

        Assert.Equal("Cat", recipe.Manifest.Name);
        Assert.Equal(3, recipe.Ingredients.Count);
    }

    [Fact]
    public void The_ingredient_fixture_reads_standalone()
    {
        using var ing = IngredientArchive.Read(Fixture("aura.igt"));

        Assert.Equal("Aura", ing.Manifest.Name);
        Assert.Equal(LayerKind.Dynamic, ing.Manifest.Kind);
        Assert.Equal(new[] { "glow", "spark" }, ing.Manifest.Variants.Select(v => v.Id));
        Assert.Equal(8, ing.VariantImages["glow"].Width);
    }

    [Fact]
    public void The_fixture_reproduces_the_same_dna_for_the_same_seed()
    {
        // Pins determinism against a file rather than an in-memory graph: if a change altered
        // what a real archive means, the DNA below moves.
        using var book = CookBookArchive.Read(Fixture("VaporPets.cbk"));
        using var first = Generator.Generate(book, new GenerateOptions(3, "vapor"));
        using var second = Generator.Generate(book, new GenerateOptions(3, "vapor"));

        Assert.Equal(first.Assets.Select(a => a.Dna), second.Assets.Select(a => a.Dna));
    }

    // Constructed from scratch: no historical archive reads, rewrites or version restamping.
    [Fact(Explicit = true)]
    public void Write_the_current_pet_fixtures()
    {
        string? dir = Environment.GetEnvironmentVariable("NFTY_FIXTURE_OUT");
        Assert.False(string.IsNullOrWhiteSpace(dir));
        Assert.Equal(4, Schema.Current);
        Directory.CreateDirectory(dir!);
        string[] outputs = ["VaporPets.cbk", "cat.rcp", "aura.igt"];
        Assert.All(outputs, file => Assert.False(File.Exists(Path.Combine(dir!, file))));

        static LoadedIngredient Layer(string id, string name, LayerKind kind, Colorization? colors,
            IReadOnlyList<Variant> variants, IReadOnlyDictionary<string, DepthMap>? depths = null)
            => new()
            {
                Manifest = new IngredientManifest(id, name, kind, colors, variants),
                VariantImages = variants.ToDictionary(v => v.Id, v => new Image<Rgba32>(8, 8,
                    id == "bg" ? (v.Id == "grid" ? new Rgba32(20, 80, 180, 255) : new Rgba32(230, 110, 35, 255))
                    : new Rgba32(140, 140, 140, 255))),
                Depths = depths ?? DepthMaps.None,
            };
        var depth = new byte[8 * 8 * 2];
        for (int i = 0; i < 8 * 4 * 2; i += 2) { depth[i] = 2; depth[i + 1] = 1; }
        var bg = Layer("bg", "Background", LayerKind.Custom, null,
            [new("sunset", "Sunset", 70), new("grid", "Grid", 30)]);
        var skin = Layer("skin", "Skin", LayerKind.Static,
            new(ColorModel.Hsv, 10, 10, [new(1, null, "hsv:322,83,84")]), [new("smooth", "Smooth", 1)]);
        var aura = Layer("aura", "Aura", LayerKind.Dynamic, new(ColorModel.Hsv, 12, 10,
            [new(70, new ColorRange(170, 200, 40, 100), null), new(30, null, "hex:d6249f")]),
            [new("glow", "Glow", 60), new("spark", "Spark", 40)],
            new Dictionary<string, DepthMap> { ["glow"] = DepthMap.FromBytes(8, 8, depth) });
        var recipe = new LoadedRecipe
        {
            Manifest = new("cat", "Cat", ["bg", "skin", "aura"],
                [new(RuleType.Exclude, new("bg", "grid"), [new("aura", "spark")])]),
            Ingredients = [bg, skin, aura],
        };
        using var book = new LoadedCookBook
        {
            Manifest = new("cb", "VaporPets", new(8, 8), new("VaporPets", "Schema 4 art-only fixture", "VPET"),
                new Dictionary<string, double> { ["cat"] = 100 }),
            Recipes = [recipe],
        };
        Assert.Empty(Validator.Validate(book));
        IngredientArchive.Write(Path.Combine(dir!, "aura.igt"), aura.Manifest, aura.VariantImages, aura.Depths);
        RecipeArchive.Write(Path.Combine(dir!, "cat.rcp"), recipe.Manifest, recipe.Ingredients);
        CookBookArchive.Write(Path.Combine(dir!, "VaporPets.cbk"), book.Manifest, book.Recipes);
    }
}

/// <summary>A current book with inherited and explicit recipe sizes.</summary>
public class MixedCanvasFixtureTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "fixtures", "v4", "Mixed.cbk");

    [Fact]
    public void The_mixed_size_fixture_reads_at_schema_4()
    {
        using var book = CookBookArchive.Read(Fixture);

        Assert.Equal(4, book.Manifest.SchemaVersion);
        Assert.Equal("Mixed", book.Manifest.Name);
        Assert.Equal(new Dimensions(4, 4), book.Manifest.Canvas);
        Assert.Equal(new[] { "banner", "charm" },
            book.Recipes.Select(r => r.Manifest.Id).Order(StringComparer.Ordinal));
        Assert.All(book.Recipes, r => Assert.Equal(4, r.Manifest.SchemaVersion));

        var charm = book.Recipes.Single(r => r.Manifest.Id == "charm");
        var banner = book.Recipes.Single(r => r.Manifest.Id == "banner");
        Assert.Null(charm.Manifest.Canvas);
        Assert.Equal(new Dimensions(3, 6), banner.Manifest.Canvas);
        Assert.Equal(new[] { "cloth", "trim" }, banner.Manifest.LayerOrder);
        Assert.Equal(LayerKind.Dynamic, banner.Ingredient("trim").Manifest.Kind);

        Assert.True(CookBookCanvas.IsMixed(book));
        Assert.Equal(new[] { new Dimensions(3, 6), new Dimensions(4, 4) }, CookBookCanvas.Distinct(book));
        Assert.Empty(Validator.Validate(book));
    }

    [Fact]
    public void The_mixed_size_fixture_cooks_each_asset_at_its_recipes_size()
    {
        using var book = CookBookArchive.Read(Fixture);
        using var set = Generator.Generate(book, new GenerateOptions(6, "fixture"));

        Assert.Equal(2, set.Assets.Select(a => a.RecipeId).Distinct().Count());
        foreach (var asset in set.Assets)
            Assert.Equal(asset.RecipeId == "banner" ? new SixLabors.ImageSharp.Size(3, 6) : new SixLabors.ImageSharp.Size(4, 4),
                asset.Image.Size);
    }

    /// <summary>
    /// The generator that wrote the committed fixture. Explicit: it runs only when asked
    /// (<c>dotnet test --filter FullyQualifiedName~Write_the_mixed_size_fixture -- xUnit.Explicit=only</c>
    /// with <c>NFTY_FIXTURE_OUT</c> set to a folder), and it must NOT be re-run to make a failing
    /// fixture test pass — see tests/fixtures/README.md.
    /// </summary>
    [Fact(Explicit = true)]
    public void Write_the_mixed_size_fixture()
    {
        var outDir = Environment.GetEnvironmentVariable("NFTY_FIXTURE_OUT");
        Assert.False(string.IsNullOrEmpty(outDir), "Set NFTY_FIXTURE_OUT to the folder to write Mixed.cbk into.");

        Assert.Equal(4, Schema.Current);
        Assert.False(File.Exists(Path.Combine(outDir!, "Mixed.cbk")));

        static SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32> Fill(int w, int h, byte r, byte g, byte b) =>
            new(w, h, new SixLabors.ImageSharp.PixelFormats.Rgba32(r, g, b, 255));

        var gem = new LoadedIngredient
        {
            Manifest = new IngredientManifest("gem", "Gem", LayerKind.Custom, null,
                new[] { new Variant("ruby", "Ruby", 1), new Variant("jade", "Jade", 1) }),
            VariantImages = new Dictionary<string, SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>>
            {
                ["ruby"] = Fill(4, 4, 200, 20, 40),
                ["jade"] = Fill(4, 4, 30, 170, 90),
            },
        };
        var cloth = new LoadedIngredient
        {
            Manifest = new IngredientManifest("cloth", "Cloth", LayerKind.Custom, null,
                new[] { new Variant("blue", "Blue", 1) }),
            VariantImages = new Dictionary<string, SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>>
            {
                ["blue"] = Fill(3, 6, 20, 40, 200),
            },
        };
        var trimArt = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(3, 6);
        for (int x = 0; x < 3; x++)
            trimArt[x, 5] = new SixLabors.ImageSharp.PixelFormats.Rgba32(160, 160, 160, 255);
        var trim = new LoadedIngredient
        {
            Manifest = new IngredientManifest("trim", "Trim", LayerKind.Dynamic,
                new Colorization(ColorModel.Hsv, 30, 40,
                    new[] { new ColorEntry(1, new ColorRange(0, 360, 40, 100), null) }),
                new[] { new Variant("hem", "Hem", 1) }),
            VariantImages = new Dictionary<string, SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>>
            {
                ["hem"] = trimArt,
            },
        };

        var recipes = new[]
        {
            new LoadedRecipe
            {
                Manifest = new RecipeManifest("charm", "Charm", new[] { "gem" }, Array.Empty<IncompatibilityRule>()),
                Ingredients = new[] { gem },
            },
            new LoadedRecipe
            {
                Manifest = new RecipeManifest("banner", "Banner", new[] { "cloth", "trim" },
                    Array.Empty<IncompatibilityRule>(), Canvas: new Dimensions(3, 6)),
                Ingredients = new[] { cloth, trim },
            },
        };
        using var book = new LoadedCookBook
        {
            Manifest = new CookBookManifest("mixed", "Mixed", new Dimensions(4, 4),
                new Collection("Mixed", "Two recipes, two sizes.", "MIX"),
                new Dictionary<string, double> { ["charm"] = 60, ["banner"] = 40 }),
            Recipes = recipes,
        };
        Assert.Empty(Validator.Validate(book));
        Directory.CreateDirectory(outDir!);
        CookBookArchive.Write(Path.Combine(outDir!, "Mixed.cbk"), book.Manifest, book.Recipes);
    }
}
