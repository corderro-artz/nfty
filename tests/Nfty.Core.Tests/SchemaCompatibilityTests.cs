using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>Deliberately incompatible authored formats are rejected; optional fields remain optional.</summary>
public class SchemaCompatibilityTests
{
    private static string TempDir() => Directory.CreateTempSubdirectory().FullName;
    private static string TempPath(string name) => Path.Combine(TempDir(), name);

    private static LoadedIngredient Ing() => new()
    {
        Manifest = new IngredientManifest("bg", "BG", LayerKind.Custom, null,
            new[] { new Variant("a", "A", 1) }),
        VariantImages = new Dictionary<string, Image<Rgba32>>
        {
            ["a"] = new Image<Rgba32>(2, 2, new Rgba32(1, 2, 3, 255)),
        },
    };

    /// <summary>Two variants, so the unique space is 2 and a generation comparison actually exercises
    /// rolling. One variant gives a space of exactly 1, and asking for more correctly throws
    /// UniqueSpaceExhaustedException - the engine being right, not the test.</summary>
    private static LoadedIngredient RollableIng() => new()
    {
        Manifest = new IngredientManifest("bg", "BG", LayerKind.Custom, null,
            new[] { new Variant("a", "A", 1), new Variant("b", "B", 1) }),
        VariantImages = new Dictionary<string, Image<Rgba32>>
        {
            ["a"] = new Image<Rgba32>(2, 2, new Rgba32(1, 2, 3, 255)),
            ["b"] = new Image<Rgba32>(2, 2, new Rgba32(4, 5, 6, 255)),
        },
    };

    private static LoadedCookBook RollableBook(int? targetSupply)
    {
        var recipe = new LoadedRecipe
        {
            Manifest = new RecipeManifest("cat", "Cat", new[] { "bg" }, Array.Empty<IncompatibilityRule>()),
            Ingredients = new[] { RollableIng() },
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "VaporPets", new Dimensions(2, 2),
                new Collection("VaporPets", "d", "VP"),
                new Dictionary<string, double> { ["cat"] = 1 }, TargetSupply: targetSupply),
            Recipes = new[] { recipe },
        };
    }

    private static LoadedCookBook Book(int? targetSupply = null, int schemaVersion = Schema.Current)
    {
        var recipe = new LoadedRecipe
        {
            Manifest = new RecipeManifest("cat", "Cat", new[] { "bg" }, Array.Empty<IncompatibilityRule>()),
            Ingredients = new[] { Ing() },
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "VaporPets", new Dimensions(2, 2),
                new Collection("VaporPets", "d", "VP"),
                new Dictionary<string, double> { ["cat"] = 1 },
                SchemaVersion: schemaVersion, TargetSupply: targetSupply),
            Recipes = new[] { recipe },
        };
    }

    // ---- the accepted range -------------------------------------------------------------------

    [Theory]
    [InlineData(1, 4, false)]
    [InlineData(2, 4, false)]
    [InlineData(3, 4, false)]
    [InlineData(4, 4, true)]
    [InlineData(4, 5, true)] // An explicitly compatible future reader may widen its upper bound.
    [InlineData(5, 4, false)]
    [InlineData(0, 4, false)]
    [InlineData(-1, 4, false)]
    public void The_supported_range_is_oldest_through_current(int version, int current, bool expected)
        => Assert.Equal(expected, Schema.IsSupported(version, current));

    [Fact]
    public void Every_readable_version_is_written_back_as_current()
    {
        // A valid writer stamps the supported version on every nested manifest.
        for (int v = Schema.Oldest; v <= Schema.Current; v++)
        {
            var path = TempPath($"v{v}.cbk");
            using (var book = Book(schemaVersion: v))
                CookBookArchive.Write(path, book.Manifest, book.Recipes);

            using var read = CookBookArchive.Read(path);
            Assert.Equal(Schema.Current, read.Manifest.SchemaVersion);
            Assert.All(read.Recipes, r => Assert.Equal(Schema.Current, r.Manifest.SchemaVersion));
        }
    }

    [Fact]
    public void One_past_current_is_refused_and_says_why()
    {
        var path = TempPath("future.cbk");
        using (var book = Book(schemaVersion: Schema.Current + 1))
            RawArchiveFixture.Write(path, book.Manifest);

        var ex = Assert.Throws<UnsupportedSchemaVersionException>(() => CookBookArchive.Read(path));

        Assert.Equal(Schema.Current + 1, ex.Found);
        Assert.Equal(Schema.Current, ex.Supported);
        // The message must name the boundary, not just fail: a user hitting this needs to know
        // whether to upgrade nfty or fix the file.
        Assert.Contains(Schema.Current.ToString(), ex.Message);
        Assert.Contains("supports up to", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_version_below_one_is_refused_as_invalid_not_as_too_new(int version)
    {
        var path = TempPath($"bad{version}.cbk");
        using (var book = Book(schemaVersion: version))
            RawArchiveFixture.Write(path, book.Manifest);

        var ex = Assert.Throws<UnsupportedSchemaVersionException>(() => CookBookArchive.Read(path));

        Assert.Equal(version, ex.Found);
        Assert.Contains("at least 1", ex.Message);
        Assert.DoesNotContain("supports up to", ex.Message);   // a different failure, a different message
    }

    [Fact]
    public void The_range_check_applies_to_every_archive_type_not_just_cookbooks()
    {
        var igt = TempPath("future.igt");
        using var ing = Ing();
        RawArchiveFixture.Write(igt, ing.Manifest with { SchemaVersion = Schema.Current + 1 });
        Assert.Throws<UnsupportedSchemaVersionException>(() => IngredientArchive.Read(igt));

        var rcp = TempPath("future.rcp");
        var manifest = new RecipeManifest("cat", "Cat", ["bg"], [], SchemaVersion: Schema.Current + 1);
        RawArchiveFixture.Write(rcp, manifest);
        Assert.Throws<UnsupportedSchemaVersionException>(() => RecipeArchive.Read(rcp));
    }

    // A current art-only book requires no rich item declarations.

    [Fact]
    public void A_current_minimal_manifest_omits_optional_fields()
    {
        var path = TempPath("minimal.cbk");
        const string minimalJson = """
        {
          "id": "cb",
          "name": "VaporPets",
          "canvas": { "width": 2, "height": 2 },
          "collection": { "name": "VaporPets", "description": "d", "symbol": "VP" },
          "recipeWeights": { "cat": 1 },
          "schemaVersion": 4
        }
        """;

        // Build a .cbk by hand with that manifest and one real nested recipe, so the read exercises
        // the whole path rather than just JSON deserialization.
        using (var src = Book())
        {
            CookBookArchive.Write(path, src.Manifest, src.Recipes);
        }
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            zip.GetEntry("manifest.json")!.Delete();
            var entry = zip.CreateEntry("manifest.json");
            using var s = entry.Open();
            s.Write(Encoding.UTF8.GetBytes(minimalJson));
        }

        using var read = CookBookArchive.Read(path);

        Assert.Equal("cb", read.Manifest.Id);
        Assert.Equal(4, read.Manifest.SchemaVersion);
        Assert.Null(read.Manifest.TargetSupply);   // absent means unset, not zero
        Assert.False(read.Manifest.PartialAlpha);  // recomputed from pixels either way, but absent too
    }

    [Fact]
    public void The_frozen_v2_cookbook_is_refused_without_modifying_it()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "fixtures", "VaporPets.cbk");
        byte[] before = File.ReadAllBytes(fixture);
        var error = Assert.Throws<UnsupportedSchemaVersionException>(() => CookBookArchive.Read(fixture));
        Assert.Equal(2, error.Found);
        Assert.Equal(4, error.Supported);
        Assert.Equal(before, File.ReadAllBytes(fixture));
    }

    // ---- target supply -------------------------------------------------------------------------

    [Fact]
    public void Target_supply_round_trips_through_an_archive()
    {
        var path = TempPath("target.cbk");
        using (var book = Book(targetSupply: 500))
            CookBookArchive.Write(path, book.Manifest, book.Recipes);

        using var read = CookBookArchive.Read(path);
        Assert.Equal(500, read.Manifest.TargetSupply);
    }

    [Fact]
    public void Target_supply_is_absent_from_the_json_when_unset_so_older_builds_see_no_change()
    {
        var path = TempPath("none.cbk");
        using (var book = Book(targetSupply: null))
            CookBookArchive.Write(path, book.Manifest, book.Recipes);

        using var zip = ZipFile.OpenRead(path);
        using var s = zip.GetEntry("manifest.json")!.Open();
        using var doc = JsonDocument.Parse(s);

        // Null is written as JSON null or omitted; either way it must not deserialize to a number.
        if (doc.RootElement.TryGetProperty("targetSupply", out var prop))
            Assert.Equal(JsonValueKind.Null, prop.ValueKind);
    }

    // Adding_target_supply_did_not_bump_the_schema used to pin Schema.Current == 1 as a reminder
    // that the purely-additive target-supply field required no bump. Rise, 2026-09-25: Current is
    // 2 now, for an unrelated reason (depth maps + partial alpha, see CLAUDE.md) — the reminder did
    // its job by failing here and forcing this comment instead of a silent drift. Target supply's
    // own claim (additive, no bump needed on its own) is still true and still covered by the two
    // tests above; there is no longer a single historical constant worth pinning for it.

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1_000_000_000)]
    public void A_target_supply_outside_the_allowed_range_is_a_validation_problem(int target)
    {
        using var book = Book(targetSupply: target);
        var problems = Validator.Validate(book);

        Assert.Contains(problems, p => p.Contains("target supply", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(10_000)]
    [InlineData(999_999_999)]
    public void An_unset_or_positive_target_supply_is_not_a_problem(int? target)
    {
        using var book = Book(targetSupply: target);
        var problems = Validator.Validate(book);

        Assert.DoesNotContain(problems, p => p.Contains("target supply", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Target_supply_does_not_influence_generation()
    {
        // It is declarative. Two books identical but for the target must cook byte-identical output,
        // or the field has quietly become part of the pipeline.
        using var withTarget = RollableBook(targetSupply: 3);
        using var without = RollableBook(targetSupply: null);

        using var a = Generation.Generator.Generate(withTarget, new Generation.GenerateOptions(2, "seed"));
        using var b = Generation.Generator.Generate(without, new Generation.GenerateOptions(2, "seed"));

        Assert.Equal(a.Assets.Count, b.Assets.Count);
        Assert.Equal(a.Assets.Select(x => x.Dna), b.Assets.Select(x => x.Dna));
    }
}
