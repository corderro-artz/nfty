using System.CommandLine;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Cli.Tests;

public sealed class NativeItemsCliTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    private string PathOf(string name) => Path.Combine(temp.FullName, name);
    public void Dispose() => temp.Delete(true);

    private static JsonElement Run(int expected, params string[] args)
    {
        var prior = Console.Out;
        using var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            var parsed = CommandFactory.Build().Parse([..args, "--json"]);
            Assert.Empty(parsed.Errors);
            Assert.Equal(expected, parsed.Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false }));
            using var doc = JsonDocument.Parse(capture.ToString());
            return doc.RootElement.Clone();
        }
        finally { Console.SetOut(prior); }
    }

    private string Book(string recipeId = "r", string layer = "part")
    {
        using var recipe = new LoadedRecipe
        {
            Manifest = new RecipeManifest(recipeId, "Type A", [layer], []),
            Ingredients = [new LoadedIngredient
            {
                Manifest = new IngredientManifest(layer, layer, LayerKind.Custom, null, [new Variant("blue", "Blue", 1)]),
                VariantImages = new Dictionary<string, Image<Rgba32>> { ["blue"] = new(2, 1, new Rgba32(0, 0, 180, 255)) }
            }]
        };
        var file = PathOf(recipeId + ".cbk");
        CookBookArchive.Write(file, new CookBookManifest("b", "Book", new Dimensions(2, 1),
            new Collection("Parts", "", "P"), new Dictionary<string, double> { [recipeId] = 1 }), [recipe]);
        return file;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Portable_import_reviews_missing_declarations_before_writing(bool ingredient)
    {
        var source = Book();
        var target = Book("other", "base");
        var before = File.ReadAllBytes(target);
        string changes = PathOf("changes.json");
        File.WriteAllText(changes, """
            {"format":1,"edits":[
              {"owner":"/","block":{"format":1,"schemas":{"demo:size":{"version":1,"fields":{"mm":{"type":"int","required":true,"public":false}}}}}},
              {"owner":"/recipes/r/ingredients/part","block":{"values":{"demo:size":{"mm":3}}}}
            ]}
            """);
        Run(0, "set", "metadata", source, "--from", changes);
        var part = PathOf(ingredient ? "part.igt" : "r.rcp");
        var result = PathOf("result.cbk");
        string[] extra = ingredient ? ["--ingredient", "part"] : [];
        Run(1, "export", source, "--recipe", "missing", "--out", part);
        Run(0, ["export", source, "--recipe", "r", "--out", part, ..extra]);
        Run(0, "validate", part);
        string[] args = ingredient
            ? ["add", "ingredient", target, "--recipe", "other", "--igt", part, "--out", result]
            : ["add", "recipe", target, "--rcp", part, "--weight", "1", "--out", result];
        var plan = Run(0, [..args, "--dry-run"]);
        Assert.Equal("demo:size", plan.GetProperty("missingSchemas")[0].GetString());
        Run(1, args);
        Run(1, [..args, "--approve-schema", "demo:other"]);
        Assert.False(File.Exists(result));
        Run(1, [..args, "--approve-schema", "demo:size"]);
        Assert.False(File.Exists(result));
        Run(0, [..args, "--approve-schema", "demo:size", "--approve-import", plan.GetProperty("approvalDigest").GetString()!]);
        Assert.Equal(before, File.ReadAllBytes(target));
        Run(0, "validate", result);
        using var merged = CookBookArchive.ReadForNativeItems(result);
        Assert.Contains("demo:size", merged.Manifest.ItemMetadata!.Schemas!.Keys);
        var block = merged.Recipe(ingredient ? "other" : "r").Ingredient("part").Manifest.ItemMetadata!;
        Assert.Null(block.Schemas);
        Assert.Contains("demo:size", block.Values!.Keys);
    }

    [Fact]
    public void Packed_native_extension_keeps_the_source_and_recomputes_observations()
    {
        var book = Book();
        var first = PathOf("initial");
        var next = PathOf("extended");
        Run(0, "generate", book, "--native", "--out", first, "--count", "2", "--unlimited", "--pack");
        Assert.False(Directory.Exists(Path.Combine(first, "metadata")));
        var snapshot = File.ReadAllBytes(first + ".set");
        Run(0, "extend", book, first + ".set", "--out", next, "--to", "3");
        Assert.Equal(snapshot, File.ReadAllBytes(first + ".set"));
        Assert.Equal(2, Run(0, "validate", first).GetProperty("count").GetInt32());
        Assert.Equal(3, Run(0, "validate", next).GetProperty("count").GetInt32());
        var item = Run(0, "stats", next, "--item", "1");
        Assert.Equal(3, item.GetProperty("dropRates").GetProperty("observed").GetProperty("setSize").GetInt32());
    }

    [Fact]
    public void Native_export_binds_approval_to_the_output_and_reproduces_the_preview()
    {
        var book = Book();
        var source = PathOf("private");
        var destination = PathOf("public");
        Run(0, "generate", book, "--native", "--out", source, "--count", "1");
        string[] args = ["export", source, "--native", "--folder", "--preset", "marketplace", "--item", "1",
            "--token-names", "token-id", "--start-id", "0"];
        var review = Run(0, [..args, "--out", destination, "--dry-run"]);
        var digest = review.GetProperty("disclosureDigest").GetString()!;
        Run(1, [..args, "--out", destination]);
        Run(1, [..args, "--out", PathOf("wrong"), "--approve", digest]);
        Assert.False(Directory.Exists(PathOf("wrong")));
        Assert.False(Directory.Exists(destination));
        Run(0, [..args, "--out", destination, "--approve", digest]);
        Assert.False(File.Exists(Path.Combine(destination, "set.json")));
        Assert.False(Directory.Exists(Path.Combine(destination, "nfty")));
        Assert.Equal(review.GetProperty("tokens")[0].GetProperty("json").GetString(),
            File.ReadAllText(Path.Combine(destination, "metadata", "0")));
    }

    [Fact]
    public void Supplied_profile_restricts_traits_and_the_public_reader_checks_the_actual_file()
    {
        var source = PathOf("working");
        Run(0, "generate", Book(), "--native", "--out", source, "--count", "1");
        var file = PathOf("policy.json");
        string[] args = ["export", source, "--folder", "--policy", file, "--out", PathOf("display")];
        File.WriteAllText(file, """{"target":"openSea","includeTraits":["Type","Type"]}""");
        Run(1, [..args, "--dry-run"]);
        File.WriteAllText(file, """{"target":"openSea","includeTraits":["Type"]}""");
        var review = Run(0, [..args, "--dry-run"]);
        Run(0, [..args, "--approve", review.GetProperty("disclosureDigest").GetString()!]);
        var path = PathOf("display/metadata/0001.json");
        using var token = JsonDocument.Parse(File.ReadAllBytes(path));
        var traits = token.RootElement.GetProperty("attributes");
        Assert.Equal(1, traits.GetArrayLength());
        Assert.Equal("Type", traits[0].GetProperty("trait_type").GetString());
        Run(0, "validate", path, "--profile", "openSea", "--open-rarity", "--erc721-collection");
        Run(1, "validate", path, "--profile", "erc721");
    }

    [Fact]
    public void Inspect_a_view_only_seal_with_a_named_key_and_refuse_reexport()
    {
        if (!Nfty.Core.Publish.Seal.IsSupported) return;
        var source = PathOf("working");
        Run(0, "generate", Book(), "--native", "--out", source, "--count", "1");
        var path = PathOf("review.tin");
        var key = PathOf("key.txt");
        File.WriteAllText(key, "local test phrase only");
        string[] args = ["export", source, "--seal", "--out", path];
        var review = Run(0, [..args, "--dry-run"]);
        Run(0, [..args, "--approve", review.GetProperty("disclosureDigest").GetString()!, "--key", "file:" + key]);
        Assert.False(Run(0, "inspect", path).GetProperty("verified").GetBoolean());
        Assert.True(Run(0, "inspect", path, "--key", "file:" + key).GetProperty("verified").GetBoolean());
        Run(1, "export", path, "--out", PathOf("copy"), "--dry-run");
    }

    [Fact]
    public void Inspect_is_an_edit_batch_and_failed_edits_do_not_touch_the_source()
    {
        var book = Book();
        var original = File.ReadAllBytes(book);
        var batch = Run(0, "inspect", book, "--metadata");
        Assert.Equal("/recipes/r/ingredients/part/variants/blue", batch.GetProperty("edits")[3].GetProperty("owner").GetString());
        var file = PathOf("edit.json");
        File.WriteAllText(file, batch.GetRawText());
        Assert.False(Run(0, "set", "metadata", book, "--from", file, "--dry-run").GetProperty("written").GetBoolean());
        Run(1, "set", "metadata", book, "--target", "/invalid", "--clear");
        Assert.Equal(original, File.ReadAllBytes(book));
        File.WriteAllText(file, """{"format":1}""");
        Run(0, "set", "metadata", book, "--target", "/", "--from", file);
        Assert.Equal(1, Run(0, "inspect", book, "--metadata").GetProperty("edits")[0].GetProperty("block").GetProperty("format").GetInt32());
        Run(0, "set", "metadata", book, "--target", "/", "--clear");
    }

    [Fact]
    public void Exact_selection_is_bound_to_the_source_for_preview_explanation_and_odds()
    {
        var book = Book();
        var digest = Run(0, "validate", book).GetProperty("bookDigest").GetString()!;
        var request = new ItemSelectionRequest(1, digest, "r", [new("part", "blue")]);
        var file = PathOf("selection.json");
        File.WriteAllText(file, JsonSerializer.Serialize(request, Json.Options));
        var inspect = Run(0, "inspect", book, "--selection", file, "--explain");
        var preview = Run(0, "preview", book, "--selection", file, "--out", PathOf("preview.png"), "--resolved", PathOf("facts.json"));
        Assert.Equal(inspect.GetRawText(), preview.GetRawText());
        Assert.True(File.Exists(PathOf("preview.png")));
        Assert.Equal(1d, Run(0, "stats", book, "--selection", file).GetProperty("generation").GetProperty("probability").GetDouble());
        File.WriteAllText(file, JsonSerializer.Serialize(request with { BookDigest = new string('0', 64) }, Json.Options));
        Run(1, "preview", book, "--selection", file, "--out", PathOf("failed.png"));
        Assert.False(File.Exists(PathOf("failed.png")));
    }
}
