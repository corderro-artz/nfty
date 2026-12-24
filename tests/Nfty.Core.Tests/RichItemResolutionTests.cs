using System.Globalization;
using System.Text;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Ticket;

namespace Nfty.Core.Tests;

public class RichItemResolutionTests
{
    // Only for manifest-only synthetic tests. The archive/reader test below independently hashes actual .cbk bytes.
    private static string SyntheticPin(PeekedCookBook b) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(b, Json.Options)));
    private static JsonElement Fixture(string filename)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "nfty.sln"))) dir = dir.Parent;
        string file = Path.Combine(dir!.FullName, "tests", "contracts", "rich-items-v1", filename);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        return doc.RootElement.Clone();
    }
    private static ItemMetadataBlock Block(string json) => JsonSerializer.Deserialize<ItemMetadataBlock>(json, Json.Options)!;
    private static ItemMetadataBlock Auth(string part) => Fixture("hardware.authored.json").GetProperty(part).Deserialize<ItemMetadataBlock>(Json.Options)!;
    private static Variant V(string id, ItemMetadataBlock? block = null, double w = 1) => new(id, id, w) { ItemMetadata = block };
    private static IngredientManifest I(string id, ItemMetadataBlock? block, params Variant[] variants) =>
        new(id, char.ToUpperInvariant(id[0]) + id[1..], LayerKind.Custom, null, variants) { ItemMetadata = block };
    private static PeekedCookBook Hardware() =>
        Book(Auth("book"), Auth("gpu"), [I("cooler", Auth("cooler"), V("short"), V("long", Auth("long"))), I("badge", Auth("badge"), V("on"))],
            new Dictionary<string, double> { ["badge"] = 50 });
    private static PeekedCookBook Book(ItemMetadataBlock? book, ItemMetadataBlock? recipe, IReadOnlyList<IngredientManifest> layers,
        IReadOnlyDictionary<string, double>? absent = null, IReadOnlyList<IncompatibilityRule>? rules = null) =>
        new(new CookBookManifest("box", "Box", new(32, 32), new("Parts", "Synthetic", "PC"), new Dictionary<string, double> { ["gpu"] = 1 }) { ItemMetadata = book },
            [new(new RecipeManifest("gpu", "GPU", layers.Select(i => i.Id).ToArray(), rules ?? [], AbsentPercent: absent, Canvas: new(64, 32)) { ItemMetadata = recipe }, layers)]);
    // This pure resolver-only fixture simulates the internal reader handoff; the genuine
    // sync/async archive tests below verify the boundary and reject unregistered graphs.
    private static LoadedCookBook Loaded(PeekedCookBook book) => SelectionValidator.RegisterArchive(new LoadedCookBook()
    {
        SourceSha256 = SyntheticPin(book), Manifest = book.Manifest,
        Recipes = book.Recipes.Select(r => new LoadedRecipe { Manifest = r.Manifest, Ingredients = r.Ingredients.Select(i =>
            new LoadedIngredient { Manifest = i, VariantImages = new Dictionary<string, SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>>() }).ToArray() }).ToArray()
    });
    private static ExactLayerSelection[] Rows(string which = "long", string? badge = null) => [new("cooler", which), new("badge", badge)];
    private static ItemResolution Get(PeekedCookBook b, ExactLayerSelection[] rows, bool local = false)
    {
        var plan = ItemResolver.Prepare(b);
        Assert.True(plan.Result is not null, string.Join("; ", plan.Diagnostics));
        var output = plan.Result.Resolve("gpu", rows, localInspection: local);
        Assert.True(output.Result is not null, string.Join("; ", output.Diagnostics));
        return output.Result;
    }
    private static MetadataValue? Value(ResolvedItemComponents value, string component, string field) =>
        ((MetadataValue.Object)value.Components[component].Value).Fields.GetValueOrDefault(field);

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    public void All_frozen_vectors_match_exact_bytes_and_sha_in_every_culture(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            foreach (var vector in Fixture("canonical.vectors.json").EnumerateArray())
            {
                string raw = vector.GetProperty("bytesUtf8").GetString()!;
                using var input = JsonDocument.Parse(raw);
                var c = input.RootElement.GetProperty("components").Deserialize<Dictionary<string, ResolvedComponent>>(Json.Options)!;
                Assert.Equal(raw, Encoding.UTF8.GetString(ComponentCanonicalizer.Encode(c.Reverse().ToDictionary())));
                Assert.Equal(vector.GetProperty("sha256").GetString(), ComponentCanonicalizer.Digest(c));
            }
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Real_hardware_blocks_resolve_to_frozen_gpu_digest_short_variant_and_private_badge()
    {
        var b = Hardware();
        var gpu = Get(b, Rows());
        Assert.Equal(new DefinitionKey("clockout:gpu", 1, Fixture("canonical.vectors.json")[2].GetProperty("sha256").GetString()!), gpu.Item.Key);
        Assert.Equal(new MetadataValue.Integer(285), Value(gpu.Item, "pc:gpu", "lengthMm"));
        Assert.Equal(new MetadataValue.Integer(3), Value(gpu.Item, "pc:gpu", "fans"));
        Assert.Null(Value(gpu.Item, "game:item", "badge"));
        Assert.Equal(["Tier", "VRAM (GB)"], gpu.Item.Traits.Select(t => t.Name).ToArray());
        Assert.Contains(gpu.Trace, t => t.Reason == "omitted");
        Assert.All(gpu.Trace, t => { Assert.Null(t.Previous); Assert.Null(t.Current); });
        var shortCard = Get(b, Rows("short", "on"));
        Assert.NotEqual(gpu.Item.Key, shortCard.Item.Key);
        Assert.Equal(new MetadataValue.Integer(199), Value(shortCard.Item, "pc:gpu", "lengthMm"));
        Assert.Equal(new MetadataValue.Text("PRIVATE_OPTIONAL_BADGE"), Value(shortCard.Item, "game:item", "badge"));
        var detailed = Get(b, Rows(), true);
        Assert.Contains(detailed.Trace, t => t.Owner.EndsWith("/long", StringComparison.Ordinal) && t.Path == "/pc:gpu/fans" &&
            t.Previous == new MetadataValue.Integer(2) && t.Current == new MetadataValue.Integer(3));
    }

    [Theory]
    [InlineData("Cooler")]
    [InlineData("type")]
    [InlineData("Tier")]
    public void All_possible_visual_and_inherited_trait_names_are_reserved(string name)
    {
        var b = Hardware(); var r = b.Recipes[0];
        var x = r.Manifest.ItemMetadata! with { Traits = [new(name, "/pc:gpu/memoryGB")] };
        var edited = b with { Recipes = [r with { Manifest = r.Manifest with { ItemMetadata = x } }] };
        Assert.Contains(ItemSchemaValidator.ValidateBook(edited), d => d.Code == "trait.collision");
    }

    [Fact]
    public void Color_name_is_reserved_even_if_ingredient_can_be_omitted()
    {
        var b = Hardware(); var r = b.Recipes[0];
        var color = Colorization.Starter(LayerKind.Dynamic, ColorModel.Hsv, new(10, 20, 0, 20), "hex:aaaaaa");
        var changed = r.Ingredients[1] with { Kind = LayerKind.Dynamic, Colorization = color };
        var recipe = r.Manifest with { ItemMetadata = r.Manifest.ItemMetadata! with { Traits = [new("Badge Color", "/pc:gpu/memoryGB")] } };
        Assert.Contains(ItemSchemaValidator.ValidateBook(b with { Recipes = [new(recipe, [r.Ingredients[0], changed])] }), d => d.Code == "trait.collision");
    }

    [Theory]
    [InlineData("""{"schema":"bad"}""")]
    [InlineData("""{"values":{"bad:id":{"a":null}}}""")]
    [InlineData("""{"format":1,"format":1}""")]
    public void Malformed_or_ambiguous_blocks_fail_before_binding(string json) =>
        Assert.Throws<JsonException>(() => Block(json));

    [Fact]
    public void Lists_replace_as_a_unit_nested_objects_merge_and_zero_false_empty_survive()
    {
        var block = Block("""{"format":1,"schemas":{"a:b":{"version":1,"fields":{"n":{"type":"object","fields":{"flag":{"type":"bool"},"text":{"type":"string"}}},"xs":{"type":"list","items":{"type":"int"}},"power":{"type":"decimal"}}}},"values":{"a:b":{"n":{"flag":true,"text":"old"},"xs":[1,2],"power":2.25}}}""");
        var recipe = Block("""{"values":{"a:b":{"n":{"flag":false,"text":""},"xs":[],"power":0}}}""");
        var r = Get(Book(block, recipe, [I("l", null, V("v"))]), [new("l", "v")]);
        var n = Assert.IsType<MetadataValue.Object>(Value(r.Item, "a:b", "n"));
        Assert.Equal(new MetadataValue.Boolean(false), n.Fields["flag"]);
        Assert.Equal(new MetadataValue.Text(""), n.Fields["text"]);
        Assert.Empty(Assert.IsType<MetadataValue.Sequence>(Value(r.Item, "a:b", "xs")).Items);
        Assert.Equal(new MetadataValue.Number(0), Value(r.Item, "a:b", "power"));
        Assert.Null(r.Item.Key);
    }

    [Fact]
    public void Definition_slices_include_optional_binding_even_when_component_absent()
    {
        var b = Block("""{"format":1,"schemas":{"a:b":{"version":1,"fields":{"x":{"type":"int","public":true}}},"a:unused":{"version":2,"fields":{}}},"traits":[{"name":"Maybe","path":"/a:b/x"}]}""");
        var r = Get(Book(b, null, [I("l", null, V("v"))]), [new("l", "v")]);
        Assert.Empty(r.Item.Components);
        Assert.Equal(["a:b"], r.Item.Schemas.Keys);
    }

    [Fact]
    public void Required_component_leaves_optional_parent_and_scalar_bindings_obey_context()
    {
        var block = Block("""{"format":1,"schemas":{"a:b":{"version":1,"fields":{"n":{"type":"object","fields":{"needed":{"type":"int","required":true}}}}}}}""");
        var recipe = Block("""{"requires":["a:b"]}""");
        var miss = Book(block, recipe, [I("l", null, V("v"))]);
        Assert.Contains(ItemSchemaValidator.ValidateBook(miss), d => d.Code == "component.required");
        var nested = Book(block, recipe, [I("l", Block("""{"values":{"a:b":{"n":{}}}}"""), V("v"))]);
        Assert.Contains(ItemSchemaValidator.ValidateBook(nested), d => d.Code == "field.required" && d.Path == "/a:b/n/needed");
    }

    [Theory]
    [InlineData("""{"type":"object","fields":{"x":{"type":"int","public":true}}}""", "/a:b/n/x", "trait.private")]
    [InlineData("""{"type":"object","public":true,"fields":{"x":{"type":"int"}}}""", "/a:b/n/x", "trait.private")]
    [InlineData("""{"type":"list","public":true,"items":{"type":"int","public":true}}""", "/a:b/n/0", "path.invalid")]
    [InlineData("""{"type":"bool","public":true}""", "/a:b/n", "trait.type")]
    [InlineData("""{"type":"ref","public":true}""", "/a:b/n", "trait.type")]
    public void Public_binding_needs_explicit_eligible_scalar_and_ancestors(string descriptor, string path, string code)
    {
        var owner = Block("{\"format\":1,\"schemas\":{\"a:b\":{\"version\":1,\"fields\":{\"n\":" + descriptor + "}}},\"traits\":[{\"name\":\"Public\",\"path\":\"" + path + "\"}]}");
        Assert.Contains(ItemSchemaValidator.ValidateOwner(owner, ItemOwnerKind.Book, "/"), d => d.Code == code);
    }

    [Fact]
    public void An_unselected_variant_must_have_permissions_and_cannot_declare_unused_ones()
    {
        var book = Auth("book");
        var recipe = Auth("gpu");
        var invalid = I("cooler", Auth("cooler"), V("long", Auth("long")), V("off", Block("""{"values":{"pc:gpu":{"boardW":99}}}"""), 0));
        Assert.Contains(ItemSchemaValidator.ValidateBook(Book(book, recipe, [invalid])), d => d.Code == "override.missing" && d.Owner.EndsWith("/off", StringComparison.Ordinal));
        invalid = invalid with { Variants = [V("long", Auth("long")), V("off", Block("""{"values":{"pc:gpu":{"boardW":100}},"overrides":["/pc:gpu/fans"]}"""), 0)] };
        Assert.Contains(ItemSchemaValidator.ValidateBook(Book(book, recipe, [invalid])), d => d.Code == "override.unused");
    }

    [Fact]
    public void Variant_inherits_ingredient_permission_without_copying_its_override_list()
    {
        var ing = Block("""{"values":{"pc:gpu":{"boardW":148,"fans":2,"lengthMm":200}},"overrides":["/pc:gpu/boardW"]}""");
        var variant = Block("""{"values":{"pc:gpu":{"boardW":122}}}""");
        var r = Get(Book(Auth("book"), Auth("gpu"), [I("cooler", ing, V("long", variant))]), [new("cooler", "long")]);
        Assert.Equal(new MetadataValue.Integer(122), Value(r.Item, "pc:gpu", "boardW"));
    }

    [Fact]
    public void Equal_values_from_two_present_layers_are_still_a_conflict()
    {
        var block = Block("""{"format":1,"schemas":{"a:b":{"version":1,"fields":{"x":{"type":"int"}}}}}""");
        var value = Block("""{"values":{"a:b":{"x":42}}}""");
        var book = Book(block, null, [I("one", value, V("v")), I("two", value, V("v"))]);
        Assert.Contains(ItemSchemaValidator.ValidateBook(book), d => d.Code == "value.collision" && d.Path == "/a:b/x");
        // An exclude rule makes the otherwise conflicting pair unreachable.
        var ruled = Book(block, null, book.Recipes[0].Ingredients, new Dictionary<string, double> { ["two"] = 50 },
            [new(RuleType.Exclude, new("one", "v"), [new("two", "v")])]);
        Assert.Empty(ItemSchemaValidator.ValidateBook(ruled));
        Assert.NotNull(Get(ruled, [new("one", "v"), new("two", null)]));
    }

    [Fact]
    public void Large_space_warns_and_actual_selected_collision_always_refuses_without_retry()
    {
        var block = Block("""{"format":1,"schemas":{"a:b":{"version":1,"fields":{"x":{"type":"int"}}}}}""");
        var value = Block("""{"values":{"a:b":{"x":42}}}""");
        var layers = Enumerable.Range(0, 9).Select(n => I("l" + n, null, V("a", n is 0 or 1 ? value : null), V("b"))).ToArray();
        var plan = ItemResolver.Prepare(Book(block, null, layers));
        Assert.Contains(plan.Diagnostics, d => d.Code == "warning.selectionCoverage");
        var conflict = plan.Result!.Resolve("gpu", layers.Select(l => new ExactLayerSelection(l.Id, "a")).ToArray());
        Assert.Null(conflict.Result);
        Assert.Contains(conflict.Diagnostics, d => d.Code == "value.collision");
    }

    [Fact]
    public void Portable_root_must_have_complete_matching_schema_closure()
    {
        var reg = Auth("book").Schemas!;
        var v = V("v", Auth("badge"));
        var x = I("part", new() { Format = 1, Schemas = new Dictionary<string, ComponentSchema> { ["game:item"] = reg["game:item"] } }, v);
        Assert.Empty(ItemSchemaValidator.ValidateStandalone(x));
        var bad = x with { ItemMetadata = new() { Format = 1 } };
        Assert.Contains(ItemSchemaValidator.ValidateStandalone(bad), d => d.Code == "schema.unresolved");
        Assert.Empty(ItemSchemaValidator.ValidateImport(x.ItemMetadata!.Schemas!, reg, "/import"));
        var other = new Dictionary<string, ComponentSchema> { ["game:item"] = new(2, reg["game:item"].Fields) };
        Assert.Contains(ItemSchemaValidator.ValidateImport(x.ItemMetadata.Schemas!, other, "/import"), d => d.Code == "schema.conflict");
    }

    [Fact]
    public void Explicit_ticket_and_preview_match_without_pixels_and_refuse_wrong_pin_or_mutated_selection()
    {
        using var loaded = Loaded(Hardware());
        string Pin = loaded.SourceSha256!;
        TicketLayer layer = new("cooler", "long", null, null, null, LayerKind.Custom, 0, 0);
        var valid = new AssetTicket(AssetTicket.ComputeDna("gpu", [layer]), "gpu", [layer]);
        var wire = AssetTicket.Parse(valid.ToWire());
        var ticket = ItemResolver.ResolveTicket(loaded, Pin, wire);
        var preview = ItemResolver.Preview(loaded, new(1, Pin, "gpu", Rows()));
        Assert.NotNull(ticket.Result);
        Assert.Equal(ticket.Result.Item.Key, preview.Result!.Item.Key);
        Assert.Contains(ItemResolver.ResolveTicket(loaded, new string('0', 64), wire).Diagnostics, d => d.Code == "selection.source");
        Assert.Contains(ItemResolver.ResolveTicket(loaded, Pin, wire with { Dna = new string('0', 64) }).Diagnostics, d => d.Code == "ticket.dna");
        Assert.Contains(ItemResolver.ResolveTicket(loaded, Pin, wire with { Layers = [layer with { Kind = LayerKind.Dynamic }] }).Diagnostics, d => d.Code == "ticket.appearance");
        Assert.Contains(ItemResolver.ResolveTicket(loaded, Pin, wire with { Layers = [layer, layer] }).Diagnostics, d => d.Code == "ticket.order");
        Assert.Contains(ItemResolver.Preview(loaded, new(1, Pin, "gpu", [new("badge", null), new("cooler", "long")])).Diagnostics, d => d.Code == "selection.order");
        Assert.Contains(ItemResolver.Preview(loaded, new(1, Pin, "gpu", Rows("not-a-variant"))).Diagnostics, d => d.Code == "selection.variant");
    }

    [Fact]
    public void Color_and_quantization_must_match_source_without_rolling_or_loading_png()
    {
        var ing = I("glass", null, V("v")) with { Kind = LayerKind.Dynamic,
            Colorization = new(ColorModel.Hsv, 10, 5, [new(1, new(10, 20, 33, 77), null)]) };
        using var b = Loaded(Book(null, null, [ing]));
        string Pin = b.SourceSha256!;
        TicketLayer legal = new("glass", "v", 15, 0.5, ColorModel.Hsv, LayerKind.Dynamic, 10, 5);
        AssetTicket Ticket(TicketLayer t) => new(AssetTicket.ComputeDna("gpu", [t]), "gpu", [t]);
        Assert.NotNull(ItemResolver.ResolveTicket(b, Pin, Ticket(legal)).Result);
        Assert.Null(ItemResolver.ResolveTicket(b, Pin, Ticket(legal with { Hue = 90 })).Result);
        Assert.Null(ItemResolver.ResolveTicket(b, Pin, Ticket(legal with { SatQuantize = 2 })).Result);
        Assert.Null(ItemResolver.ResolveTicket(b, Pin, Ticket(legal with { Model = ColorModel.Hsl })).Result);
        Assert.Null(ItemResolver.Preview(b, new(1, Pin, "gpu", [new("glass", "v")])).Result);
        Assert.NotNull(ItemResolver.Preview(b, new(1, Pin, "gpu", [new("glass", "v")]), requireExactColors: false).Result);
    }

    [Fact]
    public void Art_only_and_forced_shelved_recipe_need_no_game_fields()
    {
        var b = Book(null, null, [I("layer", null, V("v"))]);
        var plan = ItemResolver.Prepare(b with { Manifest = b.Manifest with { RecipeWeights = new Dictionary<string,double> { ["gpu"] = 0 } } }).Result!;
        ExactLayerSelection[] rows = [new("layer", "v")];
        Assert.Null(plan.Resolve("gpu", rows).Result);
        var forced = plan.Resolve("gpu", rows, forcedRecipe: true);
        Assert.Empty(forced.Result!.Item.Components);
        Assert.Null(forced.Result.Item.Key);
    }

    [Fact]
    public void Canonical_text_uses_literal_unicode_short_escapes_and_ordinal_no_normalization()
    {
        var values = new Dictionary<string,MetadataValue> { ["s"] = new MetadataValue.Text("雪😀é e\u0301 <>&/\n\"\u0001") };
        var c = new Dictionary<string,ResolvedComponent> { ["a:b"] = new(1, new MetadataValue.Object(values)) };
        string actual = Encoding.UTF8.GetString(ComponentCanonicalizer.Encode(c));
        Assert.Contains("雪😀é e\u0301 <>&/\\n\\\"\\u0001", actual, StringComparison.Ordinal);
        values["s"] = new MetadataValue.Text("\ud800");
        c["a:b"] = new(1, new MetadataValue.Object(values));
        Assert.Throws<EncoderFallbackException>(() => ComponentCanonicalizer.Encode(c));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_clean_archive_or_newly_reopened_save_qualifies_as_pinned(bool asyncRead)
    {
        var source = Path.Combine(AppContext.BaseDirectory,"fixtures","v4","VaporPets.cbk");
        using var saved = asyncRead ? await CookBookArchive.ReadAsync(source) : CookBookArchive.Read(source);
        string oldPin = CookBookArchive.HashOf(source);
        var menu = Ticketer.Prepare(MenuProjection.From(saved)); var rng = new SplitMix64Rng(5931);
        AssetTicket? ticket = null;
        for (int i=0; i<100 && ticket is null; i++) ticket = Ticketer.TryRoll(menu,rng);
        Assert.NotNull(ticket);
        var verified = SelectionValidator.FromTicket(saved,oldPin,ticket).Result!;
        var request = new ItemSelectionRequest(1,oldPin,ticket.RecipeId,verified);
        Assert.NotNull(ItemResolver.Preview(saved,request).Result);
        var renamed = Editing.CookBookEdits.EditRecipeManifest(saved,ticket.RecipeId,r => r with { Name = "Renamed" });
        var copy = new LoadedCookBook { Manifest=saved.Manifest, Recipes=saved.Recipes, SourceSha256=oldPin };
        Assert.Equal(oldPin,renamed.SourceSha256); // original provenance survives; saved-state identity does not
        foreach (var notPinned in new[]{renamed,copy})
        {
            Assert.Contains(ItemResolver.Preview(notPinned,request).Diagnostics,d=>d.Code=="selection.source");
            Assert.Contains(SelectionValidator.FromTicket(notPinned,oldPin,ticket).Diagnostics,d=>d.Code=="selection.source");
            Assert.Contains(ItemResolver.ResolveTicket(notPinned,oldPin,ticket).Diagnostics,d=>d.Code=="selection.source");
        }
        Assert.Throws<NotSupportedException>(() => ((IList<string>)saved.Recipe(ticket.RecipeId).Manifest.LayerOrder).Clear());
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string,double>)saved.Manifest.RecipeWeights).Clear());
        var path = Path.Combine(Path.GetTempPath(),"nfty-b-review-"+Guid.NewGuid().ToString("N")+".cbk");
        try
        {
            CookBookArchive.Write(path,renamed.Manifest,renamed.Recipes);
            using var reopened = asyncRead ? await CookBookArchive.ReadAsync(path) : CookBookArchive.Read(path);
            string newPin = CookBookArchive.HashOf(path);
            Assert.NotEqual(oldPin,newPin);
            Assert.Equal("Renamed",reopened.Recipe(ticket.RecipeId).Manifest.Name);
            Assert.Null(ItemResolver.Preview(reopened,request).Result);
            Assert.NotNull(ItemResolver.Preview(reopened,request with { BookDigest=newPin }).Result);
            Assert.Null(ItemResolver.ResolveTicket(reopened,oldPin,ticket).Result);
            Assert.NotNull(ItemResolver.ResolveTicket(reopened,newPin,ticket).Result);
            Assert.NotNull(ItemResolver.Preview(saved,request).Result); // editing never invalidates the independent original
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Current_book_actual_source_digest_and_deterministic_menu_tickets_resolve_in_core()
    {
        string file = Path.Combine(AppContext.BaseDirectory, "fixtures", "v4", "VaporPets.cbk");
        string independent = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
        using var book = CookBookArchive.Read(file);
        Assert.Equal(independent, book.SourceSha256);
        var menu = Ticketer.Prepare(MenuProjection.From(book));
        var rng = new SplitMix64Rng(SeedHash.ToUlong("wave2-b-native-ticket"));
        int accepted = 0;
        for (int n = 0; n < 64; n++)
        {
            var ticket = Ticketer.TryRoll(menu, rng);
            if (ticket is null) continue;
            var result = ItemResolver.ResolveTicket(book, independent, AssetTicket.Parse(ticket.ToWire()));
            Assert.True(result.Result is not null, string.Join("; ", result.Diagnostics));
            Assert.Empty(result.Result.Item.Components);
            accepted++;
        }
        Assert.InRange(accepted, 1, 64);
    }

    [Fact]
    public void Public_required_target_fails_if_omitted_and_no_private_value_appears_in_diagnostics()
    {
        var reg = Block("""{"format":1,"schemas":{"a:item":{"version":1,"fields":{"label":{"type":"string","public":true}}}},"traits":[{"name":"Name","path":"/a:item/label","required":true}]}""");
        var b = Book(reg, null, [I("one", Block("""{"values":{"a:item":{"label":"LOCAL_CANARY"}}}"""), V("on"))], new Dictionary<string,double> { ["one"] = 50 });
        var d = Assert.Single(ItemSchemaValidator.ValidateBook(b));
        Assert.Equal("trait.required", d.Code);
        Assert.DoesNotContain("LOCAL_CANARY", JsonSerializer.Serialize(d, Json.Options), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc", "schema.id")]
    [InlineData("nfty:odds", "schema.id")]
    [InlineData("A:b", "schema.id")]
    public void Undeclared_and_reserved_component_ids_never_bind_as_private_types(string id, string code)
    {
        var block = Block("{\"format\":1,\"values\":{\"" + id + "\":{}}}");
        Assert.Contains(ItemSchemaValidator.ValidateOwner(block, ItemOwnerKind.Book, "/"), d => d.Code == code);
    }

    [Theory]
    [InlineData("""{"type":"int","min":3,"max":2}""")]
    [InlineData("""{"type":"bool","unit":"kg"}""")]
    [InlineData("""{"type":"object"}""")]
    [InlineData("""{"type":"string","items":{"type":"string"}}""")]
    [InlineData("""{"type":"int","min":0.5}""")]
    public void Inconsistent_descriptors_refuse(string descriptor)
    {
        var b = Block("{\"format\":1,\"schemas\":{\"a:b\":{\"version\":1,\"fields\":{\"f\":" + descriptor + "}}}}");
        Assert.NotEmpty(ItemSchemaValidator.ValidateOwner(b, ItemOwnerKind.Book, "/"));
    }

    [Fact]
    public void Exact_value_changes_affect_definition_digest_without_touching_selection_dna()
    {
        var original = Hardware();
        var r = original.Recipes.Single();
        var modified = r.Manifest with { ItemMetadata = Block("""{"family":"clockout:gpu","revision":2,"requires":["pc:gpu"],"values":{"pc:gpu":{"boardW":177,"memoryGB":8}}}""") };
        var edited = original with { Recipes = [r with { Manifest = modified }] };
        Assert.NotEqual(Get(original, Rows()).Item.Key!.ComponentDigest, Get(edited, Rows()).Item.Key!.ComponentDigest);
        var rng1 = new SplitMix64Rng(91); var rng2 = new SplitMix64Rng(91);
        var t1 = Ticketer.TryRoll(Ticketer.Prepare(MenuProjection.From(original)), rng1)!;
        var t2 = Ticketer.TryRoll(Ticketer.Prepare(MenuProjection.From(edited)), rng2)!;
        Assert.Equal(t1.ToWire(), t2.ToWire());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Full_operation_response_round_trips_nullable_trace_values_and_keeps_strict_components(bool local)
    {
        var plan = ItemResolver.Prepare(Hardware()).Result!;
        var response = plan.Resolve("gpu", Rows(), localInspection: local);
        string json = JsonSerializer.Serialize(response, Json.Options);
        var copy = JsonSerializer.Deserialize<ItemOperationResponse<ItemResolution>>(json, Json.Options)!;
        Assert.Equal(response.Result!.Trace, copy.Result!.Trace);
        Assert.Equal(response.Result.Item.Key, copy.Result.Item.Key);
        Assert.Equal(ComponentCanonicalizer.Encode(response.Result.Item.Components), ComponentCanonicalizer.Encode(copy.Result.Item.Components));
        using var doc = JsonDocument.Parse(json);
        var traces = doc.RootElement.GetProperty("result").GetProperty("trace").EnumerateArray().ToArray();
        Assert.Contains(traces, t => t.GetProperty("reason").GetString() == "omitted" && t.GetProperty("current").ValueKind == JsonValueKind.Null);
        Assert.Equal(local, traces.Any(t => t.GetProperty("current").ValueKind != JsonValueKind.Null));
        var missing = JsonSerializer.Deserialize<ItemValueTrace>("""{"owner":"/","path":"","reason":"omitted"}""", Json.Options)!;
        Assert.Null(missing.Previous);
        Assert.Null(missing.Current);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ItemValueTrace>("""{"owner":"/","path":"","reason":"omitted","rawLeak":"not a field"}""", Json.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MetadataValue>("null", Json.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ItemValueTrace>("""{"owner":"/","path":"","reason":"x","previous":{"a":null},"current":null}""", Json.Options));
    }

    [Theory]
    [InlineData("unit")]
    [InlineData("trait")]
    public void Invalid_unicode_in_labels_fails_before_lossy_json_encoding(string kind)
    {
        var bad = "broken" + (char)0xd800 + "label";
        var b = new ItemMetadataBlock { Format = 1, Schemas = new Dictionary<string,ComponentSchema>
        { ["x:y"] = new(1, new Dictionary<string,ComponentField> { ["n"] = new("int") { Public = true, Unit = kind == "unit" ? bad : null } }) },
          Traits = kind == "trait" ? [new(bad,"/x:y/n")] : null };
        Assert.Contains(ItemSchemaValidator.ValidateOwner(b, ItemOwnerKind.Book, "/"), d => d.Code == (kind == "unit" ? "schema.unit" : "trait.name"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Trait_name_normalization_returns_redacted_diagnostics_without_rejecting_valid_supplementary_text(bool visual)
    {
        var b = Hardware(); var r = b.Recipes[0];
        foreach (var (label, rejected) in new[] { ("Label\ufffe", true), ("Label\U0001F49A", false) })
        {
            var owner = visual ? "/recipes/gpu/ingredients/cooler" : "/";
            var block = visual ? b.Manifest.ItemMetadata! : b.Manifest.ItemMetadata! with { Traits = [new(label,"/pc:gpu/memoryGB")] };
            if (!visual)
            {
                var issues = ItemSchemaValidator.ValidateOwner(block,ItemOwnerKind.Book,owner);
                if (rejected) Check(issues); else Assert.Empty(issues);
            }
            var layer = visual ? r.Ingredients[0] with { Name = label } : r.Ingredients[0];
            var plan = ItemResolver.Prepare(b with { Manifest = b.Manifest with { ItemMetadata = block },
                Recipes = [new(r.Manifest,[layer,r.Ingredients[1]])] });
            if (rejected) { Assert.Null(plan.Result); Check(plan.Diagnostics); }
            else Assert.NotNull(plan.Result);

            void Check(IReadOnlyList<ItemDiagnostic> issues)
            {
                var d = Assert.Single(issues);
                Assert.Equal("trait.name",d.Code);
                Assert.Equal(owner,d.Owner);
                Assert.Equal("/traits",d.Path);
                Assert.DoesNotContain("Label",d.Message,StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void All_authored_and_visual_names_use_the_same_normalized_uniqueness_check()
    {
        var b = Hardware(); var r = b.Recipes[0];
        var baseName = "Caf\u00e9";
        var ing = r.Ingredients[0] with { Name = baseName };
        var custom = r.Manifest.ItemMetadata! with { Traits = [new("CAFE\u0301", "/pc:gpu/memoryGB")] };
        Assert.Contains(ItemResolver.Prepare(b with { Recipes = [new(r.Manifest with { ItemMetadata = custom }, [ing,r.Ingredients[1]])] }).Diagnostics, d => d.Code == "trait.collision");
        Assert.Contains(ItemResolver.Prepare(b with { Recipes = [new(r.Manifest, [ing, r.Ingredients[1] with { Name = "cafe\u0301" }])] }).Diagnostics, d => d.Code == "trait.collision");
        var duplicated = b.Manifest.ItemMetadata! with { Traits = [new(baseName, "/pc:gpu/memoryGB"),new("Cafe\u0301", "/pc:gpu/memoryGB")] };
        Assert.Contains(ItemSchemaValidator.ValidateOwner(duplicated, ItemOwnerKind.Book, "/"), d => d.Code == "trait.name");
    }

    [Fact]
    public void Standalone_rejects_provable_writes_without_assuming_missing_parent_defaults()
    {
        var schema = Block("""{"format":1,"schemas":{"a:b":{"version":1,"fields":{"x":{"type":"int"}}}},"requires":["a:b"]}""");
        var writes = Block("""{"values":{"a:b":{"x":42}}}""");
        var portable = Book(null, schema, [I("one",writes,V("v")),I("two",null,V("v",writes))]).Recipes[0];
        Assert.Contains(ItemSchemaValidator.ValidateStandalone(portable), d => d.Code == "value.collision" && d.Path == "/a:b/x");
        var needsParent = portable with { Manifest = portable.Manifest with { LayerOrder = ["one"] }, Ingredients = [I("one",null,V("v"))] };
        Assert.Empty(ItemSchemaValidator.ValidateStandalone(needsParent));
        var mayOverrideParent = needsParent with { Ingredients = [I("one",writes with { Overrides = ["/a:b/x"] },V("v"))] };
        Assert.Empty(ItemSchemaValidator.ValidateStandalone(mayOverrideParent));
        var optional = portable with { Manifest = portable.Manifest with { AbsentPercent = new Dictionary<string,double> { ["two"]=50 } } };
        Assert.Contains(ItemSchemaValidator.ValidateStandalone(optional), d => d.Code == "value.collision");
        var ruled = optional with { Manifest = optional.Manifest with { Rules = [new(RuleType.Exclude,new("one","v"),[new("two","v")])] } };
        Assert.Empty(ItemSchemaValidator.ValidateStandalone(ruled));
    }

    [Fact]
    public void Actual_consumer_medical_fixture_is_not_hardware_specific()
    {
        var expected = Fixture("medical.expected.json");
        var registry = Block("""{"format":1,"schemas":{"loot:medical":{"version":1,"fields":{"healHP":{"type":"int"},"useTimeSeconds":{"type":"decimal"}}},"loot:inventory":{"version":1,"fields":{"width":{"type":"int"},"height":{"type":"int"},"baseSellCoins":{"type":"int"},"lootOnly":{"type":"bool"}}},"loot:pouch":{"version":1,"fields":{"closure":{"type":"string"}}}}}""");
        var recipe = Block("""{"family":"loot:trauma-kit","revision":1,"values":{"loot:medical":{"healHP":80,"useTimeSeconds":4.5},"loot:inventory":{"width":2,"height":1,"baseSellCoins":120,"lootOnly":true}}}""");
        var b = Book(registry, recipe, [I("pouch", null, V("zip", Block("""{"values":{"loot:pouch":{"closure":"Zip pulls"}}}""")))]);
        var result = Get(b, [new("pouch", "zip")]);
        var expectedValues = expected.GetProperty("components").Deserialize<Dictionary<string,ResolvedComponent>>(Json.Options)!;
        Assert.Equal(ComponentCanonicalizer.Encode(expectedValues), ComponentCanonicalizer.Encode(result.Item.Components));
        Assert.Equal("loot:trauma-kit", result.Item.Key!.Family);
        Assert.Empty(result.Item.Traits); // closure is visual; no second public copy
    }
}
