using System.IO.Compression;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Nfty.Core.Formats;
using Nfty.Core.Model;

namespace Nfty.Core.Tests;

public sealed class RichArchiveGateTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    public void Dispose() => temp.Delete(true);

    private static CookBookManifest Book(ItemMetadataBlock? block = null) =>
        new("b", "Book", new(1, 1), new("Collection", "Demo", "D"),
            new Dictionary<string, double> { ["r"] = 1 }) { ItemMetadata = block };
    private static RecipeManifest Recipe(ItemMetadataBlock? block = null) =>
        new("r", "Recipe", ["i"], []) { ItemMetadata = block };
    private static IngredientManifest Ingredient(ItemMetadataBlock? block = null, ItemMetadataBlock? variant = null) =>
        new("i", "Ingredient", LayerKind.Custom, null, [new Variant("v", "Art", 1) { ItemMetadata = variant }])
        { ItemMetadata = block };

    // Ordinary small native ZIPs, without any art payload. A pixel-decoding path cannot pass.
    private static byte[] Container<T>(T manifest, params (string Name, byte[] Data)[] children)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var entry = zip.CreateEntry("manifest.json").Open())
                JsonSerializer.Serialize(entry, manifest, Json.Options);
            foreach (var (name, data) in children)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
        }
        return bytes.ToArray();
    }

    private string Save(string name, byte[] bytes)
    {
        string path = Path.Combine(temp.FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Tree(CookBookManifest book, RecipeManifest recipe, IngredientManifest ingredient) =>
        Save("book.cbk", Container(book, ("recipes/r.rcp", Container(recipe, ("ingredients/i.igt", Container(ingredient))))));

    [Fact]
    public void Pure_tree_inherits_root_format_without_reading_any_art_or_enabling_user_routes()
    {
        var path = Tree(Book(new() { Format = 1 }), Recipe(new() { Family = "demo.parts", Revision = 1 }),
            Ingredient(variant: new() { Overrides = [] }));
        byte[] before = File.ReadAllBytes(path);
        var tree = ArchivePeek.InspectCookBookTree(path, true);
        Assert.Equal("demo.parts", Assert.Single(tree.Recipes).Manifest.ItemMetadata!.Family);
        var variant = Assert.Single(Assert.Single(tree.Recipes[0].Ingredients).Variants);
        Assert.Equal("v", variant.Id);
        Assert.NotNull(variant.ItemMetadata!.Overrides);
        Assert.Contains(AuthoringContract.Pending, Assert.Throws<InvalidDataException>(() => ArchivePeek.CookBookTree(path)).Message);
        Assert.Contains(AuthoringContract.Pending, Assert.Throws<InvalidDataException>(() => ArchivePeek.VariantPng(path, "r", "i", "v")).Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Standalone_root_and_embedded_child_have_distinct_grammar_ownership()
    {
        var portable = Ingredient(new() { Format = 1, Schemas = new Dictionary<string, ComponentSchema>() });
        string standalone = Save("part.igt", Container(portable));
        Assert.NotNull(ArchivePeek.Peek<IngredientManifest>(standalone, true).ItemMetadata!.Schemas);
        string path = Tree(Book(new() { Format = 1 }), Recipe(), portable);
        var refusal = Assert.Throws<InvalidDataException>(() => ArchivePeek.InspectCookBookTree(path, true));
        Assert.Contains("recipes/r.rcp!ingredients/i.igt!manifest.json", refusal.Message);
        Assert.Contains("inherit", refusal.Message);
        path = Tree(Book(), Recipe(), Ingredient(variant: new() { Overrides = [] }));
        Assert.Contains("unresolved", Assert.Throws<InvalidDataException>(() => ArchivePeek.InspectCookBookTree(path, true)).Message, StringComparison.OrdinalIgnoreCase);
        var recipe = Save("part.rcp", Container(Recipe(new() { Format = 1, Family = "demo.parts", Revision = 1 }),
            ("ingredients/i.igt", Container(Ingredient(variant: new() { Values = new Dictionary<string, MetadataValue>() })))));
        Assert.NotNull(Assert.Single(ArchivePeek.InspectRecipeTree(recipe, true).Ingredients).Variants[0].ItemMetadata);
    }

    [Fact]
    public void Unknown_grammar_and_historical_child_schema_report_declared_and_supported_versions()
    {
        var future = Save("future.igt", Container(Ingredient(new() { Format = 2 })));
        string message = Assert.Throws<InvalidDataException>(() => ArchivePeek.Peek<IngredientManifest>(future, true)).Message;
        Assert.Contains(future, message);
        Assert.Contains("requires 1; found 2", message);
        var path = Tree(Book(), Recipe(), Ingredient() with { SchemaVersion = 3 });
        var error = Assert.Throws<UnsupportedSchemaVersionException>(() => ArchivePeek.CookBookTree(path));
        Assert.Equal(3, error.Found);
        Assert.Equal(4, error.Supported);
        Assert.Contains("recipes/r.rcp!ingredients/i.igt", error.Message);
        Assert.Throws<UnsupportedSchemaVersionException>(() => ArchivePeek.VariantPng(path, "r", "i", "v"));
    }

    [Fact]
    public async Task Full_sync_and_async_reads_stop_at_the_same_nested_unsupported_version()
    {
        var path = Tree(Book(), Recipe(), Ingredient() with { SchemaVersion = 5 });
        var sync = Assert.Throws<UnsupportedSchemaVersionException>(() => CookBookArchive.Read(path));
        var asyncError = await Assert.ThrowsAsync<UnsupportedSchemaVersionException>(() => CookBookArchive.ReadAsync(path));
        Assert.Equal(sync.Message, asyncError.Message);
        Assert.Contains("recipes/r.rcp!ingredients/i.igt!manifest.json", sync.Message);
    }

    [Fact]
    public void Actual_bytes_entries_and_depth_accumulate_across_normal_containers()
    {
        var book = Book(); var recipe = Recipe(); var ingredient = Ingredient();
        byte[] i = Container(ingredient), r = Container(recipe, ("ingredients/i.igt", i));
        string path = Save("budget.cbk", Container(book, ("recipes/r.rcp", r)));
        long metadata = JsonSerializer.SerializeToUtf8Bytes(book, Json.Options).Length
            + JsonSerializer.SerializeToUtf8Bytes(recipe, Json.Options).Length
            + JsonSerializer.SerializeToUtf8Bytes(ingredient, Json.Options).Length;
        long expanded = metadata + r.Length + i.Length;
        var exact = new ArchiveReadLimits(3, 5, expanded, metadata);
        Assert.Single(ArchivePeek.InspectCookBookTree(path, true, exact).Recipes);
        foreach (var (limits, reason) in new[] {
            (exact with { Levels = 2 }, "container depth"), (exact with { Entries = 4 }, "entry count"),
            (exact with { ExpandedBytes = expanded - 1 }, "expanded bytes"),
            (exact with { ManifestBytes = metadata - 1 }, "manifest bytes") })
        {
            var error = Assert.Throws<InvalidDataException>(() => ArchivePeek.InspectCookBookTree(path, true, limits));
            Assert.Contains(reason, error.Message);
            Assert.Contains("recipes/r.rcp", error.Message);
        }
        Assert.Contains("directory bytes", Assert.Throws<InvalidDataException>(() =>
            ArchivePeek.InspectCookBookTree(path, true, exact with { DirectoryBytes = 10 })).Message);
        Assert.Throws<OperationCanceledException>(() => ArchivePeek.InspectCookBookTree(path, true, ct: new(true)));
    }

    [Fact]
    public void Validator_binds_nested_manifests_without_images_and_preserves_its_diagnostics()
    {
        var recipe = Recipe(new() { Requires = ["demo:missing"] });
        var path = Tree(Book(new() { Format = 1 }), recipe, Ingredient());
        var actual = Assert.Single(Validator.ValidateItemDeclarations(path));
        Assert.Equal("schema.unresolved", actual.Code);
        Assert.Equal("/recipes/r", actual.Owner);
        Assert.Equal("/demo:missing", actual.Path);
        Assert.Equal(Assert.Single(Nfty.Core.Items.ItemSchemaValidator.ValidateBook(ArchivePeek.InspectCookBookTree(path, true))), actual);
        Assert.Throws<OperationCanceledException>(() => Validator.ValidateItemDeclarations(path, new(true)));
    }

    [Fact]
    public void Normal_directory_entries_and_an_archive_comment_are_accepted()
    {
        var path = Save("commented.igt", Container(Ingredient(), ("variants/", [])));
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update)) zip.Comment = "An ordinary artist note.";
        Assert.Equal("i", ArchivePeek.Ingredient(path).Id);
    }

    [Theory]
    [InlineData("variants/ice.png", true)]
    [InlineData("variants/", true)]
    [InlineData("../outside", false)]
    [InlineData("parts/./image", false)]
    [InlineData("parts//image", false)]
    [InlineData("C:/parts/image", false)]
    public void Member_names_must_be_relative_and_unambiguous(string name, bool allowed) =>
        Assert.Equal(allowed, ArchiveInputBudget.IsRelativeName(name));

    private string RawDocument(string name, string json)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("manifest.json").Open()) entry.Write(Encoding.UTF8.GetBytes(json));
        return Save(name, output.ToArray());
    }

    [Theory]
    [InlineData("""{"schemaVersion":5,"displayName":"Next"}""")]
    [InlineData("""{"displayName":"Next","schemaVersion":5}""")]
    public async Task Version_precedes_binding_unfamiliar_future_shape_in_all_reader_paths(string json)
    {
        string path = RawDocument("future.igt", json);
        var a = Assert.Throws<UnsupportedSchemaVersionException>(() => ArchivePeek.Ingredient(path));
        var b = Assert.Throws<UnsupportedSchemaVersionException>(() => IngredientArchive.Read(path));
        var c = await Assert.ThrowsAsync<UnsupportedSchemaVersionException>(() => IngredientArchive.ReadAsync(path));
        Assert.Equal(5, a.Found); Assert.Equal(4, a.Supported); Assert.Contains(path, a.Message);
        Assert.Equal(a.Message, b.Message); Assert.Equal(a.Message, c.Message);
    }

    [Theory]
    [InlineData("""{"format":2,"labels":[]}""", "found 2")]
    [InlineData("""{"labels":[],"format":2}""", "found 2")]
    [InlineData("""{"format":1,"format":2}""", "Duplicate")]
    [InlineData("""{"labels":[]}""", "(missing)")]
    public async Task Metadata_discriminator_precedes_current_members_in_all_wire_readers(string block, string reason)
    {
        string path = RawDocument("future.igt", """{"schemaVersion":4,"itemMetadata":""" + block + "}");
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => ArchivePeek.Peek<IngredientManifest>(path, true)).Message);
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => IngredientArchive.Read(path)).Message);
        Assert.Contains(reason, (await Assert.ThrowsAsync<InvalidDataException>(() => IngredientArchive.ReadAsync(path))).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Writers_preflight_member_names_recursively_before_touching_the_destination(bool asynchronous)
    {
        using var red = new Image<Rgba32>(1, 1);
        var manifest = Ingredient() with { Variants = [new("Red", "Red", 1), new("red", "Also red", 1)] };
        var images = new Dictionary<string, Image<Rgba32>> { ["Red"] = red, ["red"] = red };
        var empty = new Dictionary<string, DepthMap>();
        var duplicate = new LoadedIngredient { Manifest = manifest, VariantImages = images };
        var raw = Save("ambiguous.igt", Container(manifest));
        Assert.Contains("duplicate variant id", Assert.Throws<InvalidDataException>(() => ArchivePeek.Ingredient(raw)).Message);
        var invalidIngredient = new LoadedIngredient { Manifest = Ingredient() with { Id = "folder/part" }, VariantImages = images };
        var badRecipe = new LoadedRecipe { Manifest = Recipe() with { Id = "folder/recipe" }, Ingredients = [] };
        var nested = new LoadedRecipe { Manifest = Recipe(), Ingredients = [duplicate] };
        string path = Path.Combine(temp.FullName, "destination");
        byte[] existing = [7, 3, 9];
        async Task Reject(Func<Task> op)
        {
            await Assert.ThrowsAsync<InvalidDataException>(op);
            Assert.False(File.Exists(path));
            File.WriteAllBytes(path, existing);
            await Assert.ThrowsAsync<InvalidDataException>(op);
            Assert.Equal(existing, File.ReadAllBytes(path));
            File.Delete(path);
        }
        await Reject(async () =>
        {
            if (asynchronous) await IngredientArchive.WriteAsync(path, manifest, images, empty);
            else IngredientArchive.Write(path, manifest, images, empty);
        });
        await Reject(async () =>
        {
            if (asynchronous) await RecipeArchive.WriteAsync(path, Recipe(), [invalidIngredient]);
            else RecipeArchive.Write(path, Recipe(), [invalidIngredient]);
        });
        foreach (var candidate in new[] { badRecipe, nested })
            await Reject(async () =>
            {
                if (asynchronous) await CookBookArchive.WriteAsync(path, Book(), [candidate]);
                else CookBookArchive.Write(path, Book(), [candidate]);
            });
        var valid = manifest with { Variants = [new("Red", "Red", 1), new("blue", "Blue", 1)] };
        images["blue"] = red;
        if (asynchronous) await IngredientArchive.WriteAsync(path, valid, images, empty);
        else IngredientArchive.Write(path, valid, images, empty);
        using var read = asynchronous ? await IngredientArchive.ReadAsync(path) : IngredientArchive.Read(path);
        Assert.Equal(new[] { "Red", "blue" }, read.Manifest.Variants.Select(v => v.Id));
        Assert.Equal(2, read.VariantImages.Count);
    }

    [Theory]
    [InlineData("variant", false)]
    [InlineData("variant", true)]
    [InlineData("ingredient", false)]
    [InlineData("ingredient", true)]
    [InlineData("recipe", false)]
    [InlineData("recipe", true)]
    public async Task Complete_generated_member_names_are_lossless_utf8_and_fit_the_zip_length(string kind, bool asynchronous)
    {
        using var pixel = new Image<Rgba32>(1, 1);
        string path = Path.Combine(temp.FullName, "output");
        async Task Write(string id)
        {
            string v = kind == "variant" ? id : "art";
            string i = kind == "ingredient" ? id : "part";
            string r = kind == "recipe" ? id : "recipe";
            var ingredient = new LoadedIngredient
            {
                Manifest = Ingredient() with { Id = i, Variants = [new Variant(v, "Art", 1)] },
                VariantImages = new Dictionary<string, Image<Rgba32>> { [v] = pixel }
            };
            var recipe = new LoadedRecipe { Manifest = Recipe() with { Id = r, LayerOrder = [i] }, Ingredients = [ingredient] };
            if (kind == "variant")
            {
                if (asynchronous) await IngredientArchive.WriteAsync(path, ingredient.Manifest, ingredient.VariantImages, DepthMaps.None);
                else IngredientArchive.Write(path, ingredient.Manifest, ingredient.VariantImages, DepthMaps.None);
            }
            else if (kind == "ingredient")
            {
                if (asynchronous) await RecipeArchive.WriteAsync(path, recipe.Manifest, recipe.Ingredients);
                else RecipeArchive.Write(path, recipe.Manifest, recipe.Ingredients);
            }
            else
            {
                var book = Book() with { RecipeWeights = new Dictionary<string, double> { [r] = 1 } };
                if (asynchronous) await CookBookArchive.WriteAsync(path, book, [recipe]); else CookBookArchive.Write(path, book, [recipe]);
            }
        }
        string wrapper = kind switch { "variant" => "variants/.png", "ingredient" => "ingredients/.igt", _ => "recipes/.rcp" };
        const string unicode = "\u96ea\U0001f308";
        string exact = unicode + new string('a', ushort.MaxValue - Encoding.UTF8.GetByteCount(wrapper + unicode));
        foreach (string bad in new[] { "A\ud800B", exact + "x", new string('a', 1 + ushort.MaxValue - wrapper.Length) })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Write(bad));
            Assert.False(File.Exists(path));
            byte[] previous = [0, 9, 4]; File.WriteAllBytes(path, previous);
            await Assert.ThrowsAsync<InvalidDataException>(() => Write(bad));
            Assert.Equal(previous, File.ReadAllBytes(path));
            File.Delete(path);
        }
        await Write(exact);
        using (var zip = ZipFile.OpenRead(path))
        {
            var member = Assert.Single(zip.Entries, e => e.FullName != "manifest.json");
            Assert.Equal((int)ushort.MaxValue, Encoding.UTF8.GetByteCount(member.FullName));
        }
        string reopened;
        if (kind == "variant")
        {
            using var read = asynchronous ? await IngredientArchive.ReadAsync(path) : IngredientArchive.Read(path);
            reopened = Assert.Single(read.VariantImages.Keys);
        }
        else if (kind == "ingredient")
        {
            using var read = asynchronous ? await RecipeArchive.ReadAsync(path) : RecipeArchive.Read(path);
            reopened = Assert.Single(read.Ingredients).Manifest.Id;
        }
        else
        {
            using var read = asynchronous ? await CookBookArchive.ReadAsync(path) : CookBookArchive.Read(path);
            reopened = Assert.Single(read.Recipes).Manifest.Id;
        }
        Assert.Equal(exact, reopened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_later_unsupported_declaration_precedes_any_earlier_pixel_work(bool book)
    {
        var first = Container(Ingredient()); // Declares v.png; no PNG exists.
        var future = Container(Ingredient() with { Id = "z", SchemaVersion = 5 });
        byte[] body = book
            ? Container(Book(), ("recipes/a.rcp", Container(Recipe(), ("ingredients/i.igt", first))),
                ("recipes/z.rcp", Container(Recipe() with { SchemaVersion = 5 })))
            : Container(Recipe(), ("ingredients/a.igt", first), ("ingredients/z.igt", future));
        string path = Save(book ? "two.cbk" : "two.rcp", body);
        if (book)
        {
            Assert.Equal(5, Assert.Throws<UnsupportedSchemaVersionException>(() => CookBookArchive.Read(path)).Found);
            Assert.Equal(5, (await Assert.ThrowsAsync<UnsupportedSchemaVersionException>(() => CookBookArchive.ReadAsync(path))).Found);
        }
        else
        {
            Assert.Equal(5, Assert.Throws<UnsupportedSchemaVersionException>(() => RecipeArchive.Read(path)).Found);
            Assert.Equal(5, (await Assert.ThrowsAsync<UnsupportedSchemaVersionException>(() => RecipeArchive.ReadAsync(path))).Found);
            using var supplied = ZipFile.OpenRead(path);
            Assert.Equal(5, Assert.Throws<UnsupportedSchemaVersionException>(() => RecipeArchive.Read(supplied)).Found);
            Assert.Equal(5, (await Assert.ThrowsAsync<UnsupportedSchemaVersionException>(() => RecipeArchive.ReadAsync(supplied))).Found);
        }
    }

    [Fact]
    public async Task Hash_and_decode_use_the_same_held_bytes_even_when_the_filename_has_other_contents()
    {
        byte[] original = Container(Book() with { Name = "Captured" });
        byte[] replacement = Container(Book() with { Name = "Different document" });
        string path = Save("source.cbk", replacement);
        using var held = new MemoryStream(original, writable: false);
        using var sync = CookBookArchive.ReadSnapshot(held, path);
        using var asyncResult = await CookBookArchive.ReadSnapshotAsync(held, path, default);
        foreach (var actual in new[] { sync, asyncResult })
        {
            Assert.Equal("Captured", actual.Manifest.Name);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original)), actual.SourceSha256);
            Assert.NotEqual(CookBookArchive.HashOf(path), actual.SourceSha256);
        }
    }

    [Fact]
    public void Variant_cannot_declare_a_registry_or_recipe_identity()
    {
        var path = Tree(Book(new() { Format = 1 }), Recipe(), Ingredient(variant: new() { Family = "wrong.owner", Format = 1 }));
        var error = Assert.Throws<InvalidDataException>(() => ArchivePeek.InspectCookBookTree(path, true));
        Assert.Contains("variants[0].itemMetadata", error.Message);
        Assert.Contains("only a recipe", error.Message);
    }
}
