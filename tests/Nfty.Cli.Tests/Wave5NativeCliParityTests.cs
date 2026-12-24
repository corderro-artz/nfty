using System.CommandLine;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Imaging;
using Nfty.Core.Items;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Cli.Tests;

public sealed class Wave5NativeCliParityTests : IDisposable
{
    private const string LongOwner = "/recipes/gpu/ingredients/cooler/variants/long";
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    public void Dispose() => temp.Delete(true);

    private string PathOf(string name) => Path.Combine(temp.FullName, name);

    private string Sample(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string source = Path.Combine(dir.FullName, "samples", "Nfty.ItemReader.Sample", "data", name);
            if (!File.Exists(source)) continue;
            string dest = PathOf(name);
            File.Copy(source, dest);
            return dest;
        }
        throw new FileNotFoundException(name);
    }

    private static JsonElement Run(int expected, params string[] args)
    {
        var prior = Console.Out;
        var culture = CultureInfo.CurrentCulture;
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Console.SetOut(output);
            var parsed = CommandFactory.Build().Parse([.. args, "--json"]);
            Assert.Empty(parsed.Errors);
            Assert.Equal(expected, parsed.Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false }));
            using var doc = JsonDocument.Parse(output.ToString());
            Assert.Equal(1, doc.RootElement.GetProperty("format").GetInt32());
            return doc.RootElement.Clone();
        }
        finally
        {
            Console.SetOut(prior);
            CultureInfo.CurrentCulture = culture;
        }
    }

    private string Document<T>(string name, T value)
    {
        string path = PathOf(name);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, Json.Options));
        return path;
    }

    [Fact]
    public void Create_each_owner_directly_from_real_manifests_and_portable_children()
    {
        string source = Sample("hardware.cbk");
        using var book = CookBookArchive.ReadForNativeItems(source);
        using var recipe = PortableAssetEdits.ExtractRecipe(book, "gpu");
        foreach (var id in recipe.Manifest.LayerOrder)
        {
            using var part = PortableAssetEdits.ExtractIngredient(book, "gpu", id);
            string pngs = Directory.CreateDirectory(PathOf(id)).FullName;
            foreach (var (variant, image) in part.VariantImages)
                image.SaveAsPng(Path.Combine(pngs, variant + ".png"));
            Run(0, "new", "ingredient", PathOf(id + ".igt"), "--images", pngs,
                "--manifest", Document(id + ".json", part.Manifest));
        }
        string recipeFile = PathOf("gpu.rcp");
        Run(0, "new", "recipe", recipeFile, "--ingredients", temp.FullName,
            "--manifest", Document("recipe.json", recipe.Manifest));
        string composed = PathOf("composed.cbk");
        var manifest = book.Manifest with { RecipeWeights = new Dictionary<string, double> { ["gpu"] = 1 } };
        Run(0, "new", "cookbook", composed, "--recipes", temp.FullName, "--manifest", Document("book.json", manifest));
        Run(0, "validate", composed);
        var originalOwners = Run(0, "inspect", source, "--metadata").GetProperty("edits");
        var builtOwners = Run(0, "inspect", composed, "--metadata").GetProperty("edits");
        foreach (var actual in builtOwners.EnumerateArray())
            Assert.Contains(originalOwners.EnumerateArray(), expected => JsonElement.DeepEquals(expected, actual));
        Assert.Contains("lengthMm", builtOwners.GetRawText());
        byte[] before = File.ReadAllBytes(composed);
        Run(1, "new", "cookbook", composed, "--recipes", temp.FullName,
            "--manifest", Document("unapproved.json", manifest with { ItemMetadata = null }));
        Assert.Equal(before, File.ReadAllBytes(composed));
    }

    [Fact]
    public void Replay_owner_batch_on_art_and_reset_the_gpu_override_without_losing_declarations()
    {
        string art = Sample("art.cbk"), source = Sample("hardware.cbk"), dest = PathOf("edited.cbk");
        var batch = Run(0, "inspect", source, "--metadata");
        using var book = CookBookArchive.ReadForNativeItems(source);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(MetadataOwners.Inspect(book), Json.Options), batch));
        string changes = Document("changes.json", batch);
        Run(0, "set", "metadata", art, "--from", changes, "--out", dest, "--dry-run");
        Assert.False(File.Exists(dest));
        Run(0, "set", "metadata", art, "--from", changes, "--out", dest);
        Assert.True(JsonElement.DeepEquals(batch, Run(0, "inspect", dest, "--metadata")));
        string LengthRequest(string variant, int expected)
        {
            string hash = Run(0, "validate", dest).GetProperty("bookDigest").GetString()!;
            var input = new ItemSelectionRequest(1, hash, "gpu", [new("cooler", variant), new("badge", null)]);
            string file = Document("input.json", input);
            var resolved = Run(0, "inspect", dest, "--selection", file, "--explain").GetProperty("result");
            var winner = resolved.GetProperty("trace").EnumerateArray().Last(t => t.GetProperty("path").GetString() == "/pc:gpu/lengthMm");
            Assert.Equal(expected, winner.GetProperty("current").GetInt32());
            Assert.Equal(expected == 285 ? LongOwner : "/recipes/gpu/ingredients/cooler", winner.GetProperty("owner").GetString());
            return file;
        }
        LengthRequest("short", 199);
        string old = LengthRequest("long", 285);
        Run(0, "set", "metadata", dest, "--target", LongOwner, "--clear");
        var rejected = Run(1, "inspect", dest, "--selection", old, "--explain");
        Assert.Equal("selection.source", rejected.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        LengthRequest("long", 199);

        byte[] before = File.ReadAllBytes(dest);
        var invalid = new ItemEditRequest(1, [new(LongOwner, null), new("/recipes/missing", null)]);
        using var current = CookBookArchive.ReadForNativeItems(dest);
        var expected = MetadataEdits.TryApply(current, invalid).Diagnostics;
        var diagnostic = Run(1, "set", "metadata", dest, "--from", Document("bad.json", invalid)).GetProperty("diagnostics");
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected, Json.Options), diagnostic));
        Assert.Equal(before, File.ReadAllBytes(dest));
    }

    [Fact]
    public void Reuse_an_extracted_ingredient_only_after_approving_its_missing_schema()
    {
        string part = PathOf("copy.igt"), empty = PathOf("without-cooler.cbk"), dest = PathOf("restored.cbk");
        using var art = CookBookArchive.ReadForNativeItems(Sample("art.cbk"));
        CookBookArchive.WriteForNativeItems(empty, CookBookEdits.RemoveIngredient(art, "gpu", "cooler"));
        Run(0, "export", Sample("hardware.cbk"), "--recipe", "gpu", "--ingredient", "cooler", "--out", part);
        var owners = Run(0, "inspect", part, "--metadata");
        Assert.True(JsonElement.DeepEquals(Run(0, "inspect", Sample("cooler.igt"), "--metadata"), owners));

        string[] args = ["add", "ingredient", empty, "--recipe", "gpu", "--igt", part, "--out", dest];
        Run(1, [.. args, "--approve-schema", "pc:gpu"]);
        Assert.False(File.Exists(dest));
        // The receiving recipe has art only. Supply the two required defaults previously owned by the GPU recipe.
        var batch = owners.Deserialize<ItemEditRequest>(Json.Options)!;
        var root = JsonSerializer.SerializeToNode(batch.Edits.Single(e => e.Owner == "/").Block, Json.Options)!;
        var values = root["values"]!["pc:gpu"]!;
        values["boardW"] = 115;
        values["memoryGB"] = 8;
        Run(0, "set", "metadata", part, "--target", "/", "--from", Document("complete.json", root));
        owners = Run(0, "inspect", part, "--metadata");
        var review = Run(0, [.. args, "--dry-run"]);
        Assert.Equal("pc:gpu", Assert.Single(review.GetProperty("missingSchemas").EnumerateArray()).GetString());
        Assert.False(File.Exists(dest));
        Run(1, args);
        Assert.False(File.Exists(dest));
        Run(1, [.. args, "--approve-schema", "pc:gpu"]);
        Assert.False(File.Exists(dest));
        Run(0, [.. args, "--approve-schema", "pc:gpu", "--approve-import", review.GetProperty("approvalDigest").GetString()!]);
        string copy = PathOf("roundtrip.igt");
        Run(0, "export", dest, "--recipe", "gpu", "--ingredient", "cooler", "--out", copy);
        Assert.True(JsonElement.DeepEquals(owners, Run(0, "inspect", copy, "--metadata")));
    }

    [Fact]
    public void Exact_gpu_preview_matches_the_rendered_pixels_and_private_record_under_a_comma_locale()
    {
        var item = NativeItem.Read(Sample("gpu.json"));
        string path = Sample("hardware.cbk");
        using var source = CookBookArchive.ReadForNativeItems(path);
        var input = new ItemSelectionRequest(1, item.BookDigest, item.RecipeId, item.Selection);
        string file = Document("input.json", input);
        string png = PathOf("preview.png"), facts = PathOf("facts.json");
        var expected = ItemResolver.Preview(source, input, localInspection: true);
        var actual = Run(0, "preview", path, "--selection", file, "--out", png, "--resolved", facts);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected, Json.Options), actual));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, Json.Options), File.ReadAllBytes(facts));
        using var asset = Generator.RenderSelection(source, input);
        using var rendered = ImageFormats.Load(png);
        Assert.Equal(asset.Image.Size, rendered.Size);
        var left = new Rgba32[rendered.Width * rendered.Height];
        var right = new Rgba32[left.Length];
        asset.Image.CopyPixelDataTo(left);
        rendered.CopyPixelDataTo(right);
        Assert.Equal(left, right);
        var probability = Run(0, "stats", path, "--selection", file).GetProperty("generation").GetProperty("probability");
        Assert.Equal(0.0625, probability.GetDouble());
    }

    [Fact]
    public void Seeded_native_cook_matches_core_and_distinguishes_observation_from_the_constructed_example()
    {
        string path = Sample("hardware.cbk"), rates = Sample("rates.json"), output = PathOf("cli");
        Run(0, "generate", path, "--native", "--out", output, "--seed", "native-event-v1", "--count", "20",
            "--unlimited", "--set-id", "test:clockout", "--rates", rates);
        using var book = CookBookArchive.ReadForNativeItems(path);
        string control = PathOf("control");
        SetWriter.CookNative(book, new GenerateOptions(20, "native-event-v1", EnforceUniqueDna: false),
            control, "test:clockout", BookRateTargets.Read(book, rates));
        Assert.False(Directory.Exists(Path.Combine(output, "metadata")));
        for (int n = 1; n <= 20; n++)
        {
            string stem = SetLayout.Stem(n);
            foreach (string relative in new[] { "nfty/" + stem + ".json", "images/" + stem + ".png" })
                Assert.Equal(File.ReadAllBytes(Path.Combine(control, relative)), File.ReadAllBytes(Path.Combine(output, relative)));
        }
        var gpu = NativeItem.Read(Path.Combine(output, "nfty", "0002.json"));
        Assert.Equal(1, gpu.DropRates.Observed.Count);
        Assert.Equal(20, gpu.DropRates.Observed.SetSize);
        Assert.Equal(0.05m, Assert.Single(gpu.DropRates.Game).Probability);
        Assert.Equal(0.0625, gpu.DropRates.Generation.Probability);
        var stats = Run(0, "stats", output, "--item", "2");
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(gpu.DropRates, Json.Options),
            stats.GetProperty("dropRates")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Public_export_matches_the_approved_bytes_and_refuses_changed_options(bool packed)
    {
        string source = PathOf("clockout"), dest = PathOf(packed ? "public.zip" : "public");
        Run(0, "generate", Sample("hardware.cbk"), "--native", "--out", source, "--seed", "native-event-v1",
            "--count", "20", "--unlimited", "--set-id", "clockout", "--rates", Sample("rates.json"));
        Directory.CreateDirectory(Path.Combine(source, "metadata"));
        File.WriteAllText(Path.Combine(source, "metadata", "0002.json"), "STALE_PRIVATE");
        var expected = await SetExporter.PlanNativeAsync(source,
            new NativePublishRequest(NativePackage.Marketplace, new(PublicTarget.OpenSea), dest)
            { LogicalNumber = 2, Packed = packed });
        string[] args = ["export", source, "--native", "--preset", "marketplace", "--token-names", "padded", "--out", dest,
            "--item", "2", packed ? "--pack" : "--folder"];
        var preview = Run(0, [.. args, "--dry-run"]);
        Assert.False(Path.Exists(dest));
        Assert.Equal(expected.DisclosureDigest, preview.GetProperty("disclosureDigest").GetString());
        Assert.Equal(expected.Summary, preview.GetProperty("summary").GetString());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected.Entries, Json.Options),
            preview.GetProperty("entries")));
        var token = Assert.Single(preview.GetProperty("tokens").EnumerateArray());
        Assert.Equal("metadata/0002.json", token.GetProperty("name").GetString());
        string json = token.GetProperty("json").GetString()!;
        Assert.Equal(expected.ReadEntry("metadata/0002.json"), Encoding.UTF8.GetBytes(json));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(8, doc.RootElement.GetProperty("attributes")[4].GetProperty("value").GetInt32());
        foreach (string key in new[] { "STALE_PRIVATE", "lengthMm", "dropRates", "componentDigest", "seed" })
            Assert.DoesNotContain(key, json);

        var refused = Run(1, [.. args, "--no-collection", "--approve", expected.DisclosureDigest]);
        Assert.Equal("request.invalid", refused.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.False(Path.Exists(dest));
        Run(0, [.. args, "--approve", expected.DisclosureDigest]);
        string folder = dest;
        if (packed)
        {
            folder = PathOf("unpacked");
            ZipFile.ExtractToDirectory(dest, folder);
        }
        Assert.Equal(expected.Entries.Select(e => e.Name), Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(folder, p).Replace('\\', '/')).Order(StringComparer.Ordinal));
        foreach (var entry in expected.Entries)
            Assert.Equal(expected.ReadEntry(entry.Name), File.ReadAllBytes(Path.Combine(folder, entry.Name)));
    }
}
