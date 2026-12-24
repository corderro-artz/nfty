using System.Text.Json;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public class RichMetadataEditingTests
{
    private const string Cooler = "/recipes/gpu/ingredients/cooler";
    private const string Long = Cooler + "/variants/long";
    private static readonly Dimensions Canvas = new(3, 2);

    private static ItemMetadataBlock Auth(string owner)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "nfty.sln"))) d = d.Parent;
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(d!.FullName, "tests", "contracts", "rich-items-v1", "hardware.authored.json")));
        return json.RootElement.GetProperty(owner).Deserialize<ItemMetadataBlock>(Json.Options)!;
    }
    private static ItemMetadataBlock Block(string s) => JsonSerializer.Deserialize<ItemMetadataBlock>(s, Json.Options)!;
    private static string JsonOf<T>(T obj) => JsonSerializer.Serialize(obj, Json.Options);
    private static Variant V(string id, ItemMetadataBlock? b = null) => new(id, id, 1) { ItemMetadata = b };
    private static LoadedIngredient Layer(string id, string name, ItemMetadataBlock? block, params Variant[] vs) => new()
    {
        Manifest = new(id, name, LayerKind.Custom, null, vs) { ItemMetadata = block },
        VariantImages = vs.ToDictionary(v => v.Id, _ => new Image<Rgba32>(3, 2, new Rgba32(42, 17, 5, 255)), StringComparer.Ordinal),
        Depths = vs.ToDictionary(v => v.Id, _ => DepthMap.Flat(3, 2).With(1, 1, 4, 9), StringComparer.Ordinal)
    };
    private static LoadedCookBook Hardware()
    {
        var r = new LoadedRecipe
        {
            Manifest = new("gpu", "GPU", ["cooler", "badge"], [], Canvas: Canvas,
                AbsentPercent: new Dictionary<string,double> { ["badge"] = 50 }) { ItemMetadata = Auth("gpu") },
            Ingredients = [Layer("cooler","Cooler", Auth("cooler"),V("short"),V("long", Auth("long"))),
                Layer("badge","Badge", Auth("badge"),V("on"))]
        };
        return new() { Manifest = new("box", "Box", new(8, 8), new("Parts", "PC", "NFT"), new Dictionary<string,double> { ["gpu"] = 1 })
            { ItemMetadata = Auth("book") }, Recipes = [r], SourceSha256 = new string('a',64) };
    }
    private static ItemEditRequest Set(params ItemBlockEdit[] list) => new(1, list);
    private static LoadedCookBook Empty(CookBookManifest m, ItemMetadataBlock? b) => new()
    { Manifest = m with { RecipeWeights = new Dictionary<string,double>(), ItemMetadata = b }, Recipes = [] };
    private static ItemResolution Resolve(LoadedCookBook book)
    {
        var prep = ItemResolver.Prepare(PeekedCookBook.Of(book));
        Assert.True(prep.Result is not null, JsonOf(prep.Diagnostics));
        var outp = prep.Result.Resolve("gpu", [new("cooler", "long"), new("badge", null)]);
        Assert.True(outp.Result is not null, JsonOf(outp.Diagnostics));
        return outp.Result;
    }
    private static long Length(LoadedCookBook b) => ((MetadataValue.Integer)((MetadataValue.Object)
        Resolve(b).Item.Components["pc:gpu"].Value).Fields["lengthMm"]).Value;

    [Fact]
    public void Frozen_gpu_clear_and_undo_redo_restore_exact_typed_block_and_do_not_reuse_a_stale_pin()
    {
        using var book = Hardware();
        // Issued by the real reader in production; emulate that internal seam for this unit test.
        var registered = SelectionValidator.RegisterArchive(book);
        var history = new MetadataEditHistory(registered);
        Assert.Equal(285, Length(registered));
        history.Apply(Set(new ItemBlockEdit(Long, null)));
        Assert.Equal(199, Length(history.Current));
        Assert.Same(registered.Recipe("gpu").Ingredient("badge"),history.Current.Recipe("gpu").Ingredient("badge"));
        Assert.Same(registered.Recipe("gpu").Ingredient("cooler").VariantImages, history.Current.Recipe("gpu").Ingredient("cooler").VariantImages);
        Assert.Equal(registered.SourceSha256, history.Current.SourceSha256);
        Assert.Contains(ItemResolver.Preview(history.Current,new(1,registered.SourceSha256!, "gpu", [])).Diagnostics, e => e.Code == "selection.source");
        Assert.True(history.Undo());
        Assert.Equal(285, Length(history.Current));
        Assert.False(history.Undo());
        Assert.Throws<InvalidDataException>(() => history.Apply(Set(new ItemBlockEdit("/", null))));
        Assert.True(history.Redo());
        Assert.Equal(199, Length(history.Current));
        Assert.False(history.Redo());
        Assert.Equal(285, Length(registered));
    }

    [Fact]
    public void Correlated_registries_and_new_variant_edit_validate_together_in_either_order()
    {
        using var b = Hardware();
        var old = b.Manifest.ItemMetadata!;
        var schemas = old.Schemas!.ToDictionary(StringComparer.Ordinal);
        schemas["loot:medical"] = new(1, new Dictionary<string, ComponentField> { ["healHP"] = new("int") });
        var a = new ItemBlockEdit("/", old with { Schemas = schemas });
        var v = new ItemBlockEdit(Long, Block("""{"values":{"loot:medical":{"healHP":80}}}"""));
        Assert.Throws<InvalidDataException>(() => MetadataEdits.Apply(b, Set(v)));
        var forward = MetadataEdits.Apply(b, Set(a,v));
        var reverse = MetadataEdits.Apply(b, Set(v,a));
        Assert.Equal(JsonOf(PeekedCookBook.Of(forward)), JsonOf(PeekedCookBook.Of(reverse)));
        using var extracted = PortableAssetEdits.ExtractIngredient(forward,"gpu","cooler");
        Assert.Equal(["loot:medical","pc:gpu"], extracted.Manifest.ItemMetadata!.Schemas!.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("game:item", extracted.Manifest.ItemMetadata.Schemas.Keys);
        Assert.Equal(80, ((MetadataValue.Integer)((MetadataValue.Object)Resolve(reverse).Item.Components["loot:medical"].Value).Fields["healHP"]).Value);
    }

    [Theory]
    [InlineData("/recipes/GPU")]
    [InlineData("/recipes/gpu/ingredients/Cooler")]
    [InlineData("/recipes/gpu/ingredients/cooler/variants/absent")]
    [InlineData("/recipes/gpu/ingredients/cooler/variants/long/")]
    [InlineData("/recipes/gpu/ingredients/cooler/variants/long/values")]
    public void Bad_owner_never_applies_an_earlier_valid_edit(string path)
    {
        using var b = Hardware();
        var before = JsonOf(PeekedCookBook.Of(b));
        var failed = MetadataEdits.TryApply(b, Set(new(Long,null), new(path,null)));
        Assert.Null(failed.Result);
        Assert.Equal("edit.unknown", Assert.Single(failed.Diagnostics).Code);
        Assert.Equal(before, JsonOf(PeekedCookBook.Of(b)));
    }

    [Fact]
    public void Duplicate_unsupported_version_and_same_pin_with_changed_unit_fail_atomically()
    {
        using var b = Hardware();
        Assert.Null(MetadataEdits.TryApply(b, Set(new(Long,null),new(Long,Auth("long")))).Result);
        Assert.Null(MetadataEdits.TryApply(b, new(9,[new(Long,null)])).Result);
        Assert.Null(MetadataEdits.TryApply(b, new(1,[])).Result);
        var forged = Block(JsonOf(Auth("book")).Replace("\"mm\"","\"inches\"",StringComparison.Ordinal));
        var outcome = MetadataEdits.TryApply(b, Set(new ItemBlockEdit("/", forged)));
        Assert.Null(outcome.Result);
        Assert.Contains(outcome.Diagnostics, x => x.Code == "schema.conflict");
        var next = new LoadedCookBook { Manifest = b.Manifest with { ItemMetadata = new() { Format = 2 } }, Recipes = b.Recipes };
        Assert.Null(MetadataEdits.TryApply(next, Set(new ItemBlockEdit("/",Auth("book")))).Result);
        Assert.Equal(285,Length(b));
    }

    [Fact]
    public void Ingredient_clone_isolates_pixels_and_shares_only_immutable_variant_declarations_and_depth()
    {
        using var b = Hardware();
        var source = b.Recipe("gpu").Ingredient("cooler");
        var draft = IngredientDraft.FromLoaded(source,Canvas);
        var copy = draft.DuplicateVariant("long","backup","Backup");
        var old = draft.Variants.Single(v => v.Id == "long");
        copy.Color!.Set(0,0,new Rgba32(1,2,3,255));
        copy.Depth = copy.Depth!.With(1,1,42,33);
        copy.Name = "Long reissue";
        copy.ItemMetadata = null;
        Assert.NotEqual(old.Color!.Get(0,0), copy.Color.Get(0,0));
        Assert.NotSame(copy.Depth, old.Depth);
        Assert.NotNull(old.ItemMetadata);
        draft.RemoveVariant("short");
        draft.Name = "Radiator";
        using var result = IngredientDraftExporter.ExportLoaded(draft);
        Assert.Equal(JsonOf(source.Manifest.ItemMetadata), JsonOf(result.Manifest.ItemMetadata));
        Assert.Equal(JsonOf(source.Manifest.Variants[1].ItemMetadata),JsonOf(result.Manifest.Variants[0].ItemMetadata));
        Assert.Same(source.Depths["long"], result.Depths["long"]);
        Assert.NotSame(source.VariantImages["long"],result.VariantImages["long"]);
        Assert.Equal(source.VariantImages["long"][1,1],result.VariantImages["long"][1,1]);
        Assert.DoesNotContain("short",result.Depths.Keys);
        Assert.DoesNotContain("short",result.VariantImages.Keys);
        Assert.Equal("Radiator",result.Manifest.Name);
    }

    [Fact]
    public void Display_rename_and_optional_removal_preserve_family_while_invalid_required_removal_is_refused()
    {
        using var b = Hardware();
        var x = CookBookEdits.EditRecipeManifest(b,"gpu",m=>m with { Name = "Graphics Card" });
        Assert.Equal(b.Recipe("gpu").Manifest.ItemMetadata, x.Recipe("gpu").Manifest.ItemMetadata);
        Assert.Equal(Resolve(b).Item.Key,Resolve(x).Item.Key);
        Assert.Throws<InvalidDataException>(()=>CookBookEdits.EditRecipeManifest(x,"gpu",m=>m with { ItemMetadata = null }));
        var shortOnly = CookBookEdits.RemoveVariant(x,"gpu","cooler","long");
        Assert.Same(x.Recipe("gpu").Ingredient("badge"),shortOnly.Recipe("gpu").Ingredient("badge"));
        Assert.Throws<InvalidDataException>(()=> CookBookEdits.RemoveIngredient(x,"gpu","cooler"));
        var simpler = CookBookEdits.RemoveIngredient(x,"gpu","badge");
        Assert.Equal(["cooler"],simpler.Recipe("gpu").Manifest.LayerOrder);
        Assert.Null(simpler.Recipe("gpu").Manifest.AbsentPercent);
        var source = b.Recipe("gpu").Ingredient("cooler");
        var stripped = MetadataEdits.Layer(source,source.Manifest with { ItemMetadata = null });
        Assert.Throws<InvalidDataException>(()=> CookBookEdits.UpsertIngredient(b,"gpu",stripped));
    }

    [Fact]
    public void Ingredient_portable_agreement_requires_exact_consent_and_preserves_local_blocks_and_media()
    {
        using var b = Hardware();
        using var portable = PortableAssetEdits.ExtractIngredient(b,"gpu","cooler");
        Assert.Equal(["pc:gpu"],portable.Manifest.ItemMetadata!.Schemas!.Keys);
        var draft = IngredientDraft.FromLoaded(portable,Canvas);
        using var roundtrip = IngredientDraftExporter.ExportLoaded(draft);
        Assert.Equal(JsonOf(portable.Manifest),JsonOf(roundtrip.Manifest));
        var target = new LoadedCookBook { Manifest = b.Manifest with { ItemMetadata = null, Canvas = Canvas },
            Recipes = [LoadedRecipe.Empty("gpu","GPU")] };
        Assert.Equal(["pc:gpu"],PortableAssetEdits.MissingSchemas(target,portable));
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportIngredient(target,"gpu",portable,[]));
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportIngredient(target,"gpu",portable,["pc:gpu","other:x"]));
        // This layer contributes partial GPU values, so the destination also needs the recipe defaults.
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportIngredient(target,"gpu",portable,["pc:gpu"]));
        var defaults = b.Recipe("gpu").Manifest.ItemMetadata!;
        var r = new LoadedRecipe { Manifest = target.Recipes[0].Manifest with { ItemMetadata = defaults }, Ingredients = [] };
        var compatible = new LoadedCookBook { Manifest = target.Manifest, Recipes = [r] };
        var joined = PortableAssetEdits.ImportIngredient(compatible,"gpu",portable,["pc:gpu"]);
        Assert.Null(joined.Recipes[0].Ingredients[0].Manifest.ItemMetadata!.Schemas);
        Assert.Equal(JsonOf(Auth("cooler")), JsonOf(joined.Recipes[0].Ingredients[0].Manifest.ItemMetadata));
        Assert.Equal(JsonOf(Auth("long")),JsonOf(joined.Recipes[0].Ingredients[0].Manifest.Variants[1].ItemMetadata));
        Assert.Null(compatible.Manifest.ItemMetadata);
        Assert.Empty(compatible.Recipes[0].Ingredients);
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportIngredient(joined,"gpu",portable,[]));
    }

    [Fact]
    public void Recipe_import_accepts_matching_declarations_but_never_replaces_an_incompatible_pin()
    {
        using var b = Hardware();
        using var p = PortableAssetEdits.ExtractRecipe(b,"gpu");
        Assert.Equal(["game:item","pc:gpu"],p.Manifest.ItemMetadata!.Schemas!.Keys);
        var equal = Empty(b.Manifest, Auth("book"));
        Assert.Empty(PortableAssetEdits.MissingSchemas(equal,p));
        var joined = PortableAssetEdits.ImportRecipe(equal,p,3,[]);
        Assert.Null(joined.Recipe("gpu").Manifest.ItemMetadata!.Format);
        Assert.Equal(3,joined.Manifest.RecipeWeights["gpu"]);
        Assert.Equal(Canvas,joined.Recipe("gpu").Manifest.Canvas);
        Assert.Equal(Resolve(b).Item.Key,Resolve(joined).Item.Key);
        var different = Empty(b.Manifest,Block(JsonOf(Auth("book")).Replace("\"mm\"","\"cm\"",StringComparison.Ordinal)));
        var old = JsonOf(different.Manifest);
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.MissingSchemas(different,p));
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportRecipe(different,p,1,["pc:gpu"]));
        Assert.Equal(old,JsonOf(different.Manifest));
        Assert.Empty(different.Recipes);
    }

    [Fact]
    public void Portable_relative_edits_use_local_ids_and_remain_typed_after_json_wire_round_trip()
    {
        using var b = Hardware();
        using var p = PortableAssetEdits.ExtractRecipe(b,"gpu");
        var edited = MetadataEdits.Apply(p,Set(new ItemBlockEdit("/ingredients/cooler/variants/long",null)));
        Assert.NotNull(p.Ingredient("cooler").Manifest.Variants[1].ItemMetadata);
        Assert.Null(edited.Ingredient("cooler").Manifest.Variants[1].ItemMetadata);
        using var layer = PortableAssetEdits.ExtractIngredient(b,"gpu","cooler");
        var changed = MetadataEdits.Apply(layer, Set(new ItemBlockEdit("/variants/long",null)));
        var restored = JsonSerializer.Deserialize<IngredientManifest>(JsonOf(changed.Manifest),Json.Options)!;
        Assert.Equal(JsonOf(changed.Manifest),JsonOf(restored));
        Assert.Empty(ItemSchemaValidator.ValidateStandalone(restored));
        Assert.Throws<InvalidDataException>(()=>MetadataEdits.Apply(layer,Set(new ItemBlockEdit(Long,null))));
    }

    [Fact]
    public void Art_only_stays_metadata_free_and_mixed_canvas_recipe_adopts_its_actual_size()
    {
        using var art = Layer("ink","Ink",null,V("art"));
        var source = new LoadedRecipe { Manifest = new("paint","Paint",["ink"],[]), Ingredients = [art] };
        var target = Empty(new CookBookManifest("box","Box",new(8,8),new("Box","Art","BOX"),new Dictionary<string,double>()),null);
        var added = PortableAssetEdits.ImportRecipe(target,source,1,[]);
        Assert.Null(added.Manifest.ItemMetadata);
        Assert.Equal(Canvas,added.Recipe("paint").Manifest.Canvas);
        using var p = PortableAssetEdits.ExtractIngredient(added,"paint","ink");
        Assert.Null(p.Manifest.ItemMetadata);
        Assert.NotSame(art.VariantImages["art"],p.VariantImages["art"]);
    }

    [Fact]
    public void Extracted_artwork_survives_disposal_of_book_and_cannot_write_through_to_source()
    {
        using var book = Hardware();
        using var p = PortableAssetEdits.ExtractRecipe(book,"gpu");
        var original = book.Recipe("gpu").Ingredient("cooler");
        var copy = p.Ingredient("cooler");
        Assert.NotSame(original.VariantImages["long"],copy.VariantImages["long"]);
        Assert.Same(original.Depths["long"],copy.Depths["long"]); // immutable payload
        copy.VariantImages["long"][0,0] = new Rgba32(91,9,7,255);
        Assert.NotEqual(original.VariantImages["long"][0,0],copy.VariantImages["long"][0,0]);
        book.Dispose();
        Assert.Equal(new Rgba32(91,9,7,255),copy.VariantImages["long"][0,0]);
    }

    [Fact]
    public void Variant_only_extraction_creates_a_root_envelope_and_reembedding_does_not_manufacture_a_local_write()
    {
        using var art = Layer("field","Field",null,V("spare~field",Block("""{"values":{"loot:medical":{"healHP":80}}}""")));
        var book = new LoadedCookBook { Manifest = new("med","Med",Canvas,new("Med","Kit","MED"), new Dictionary<string,double> { ["kit"]=1 })
            { ItemMetadata = Block("""{"format":1,"schemas":{"loot:medical":{"version":1,"fields":{"healHP":{"type":"int"}}},"example:spare":{"version":1,"fields":{"unused":{"type":"string"}}}}}""") },
            Recipes = [new() { Manifest = new("kit","Kit",["field"],[]), Ingredients = [art] }] };
        using var p = PortableAssetEdits.ExtractIngredient(book,"kit","field");
        Assert.NotNull(p.Manifest.ItemMetadata);
        Assert.Equal(1, p.Manifest.ItemMetadata.Format);
        Assert.Single(p.Manifest.ItemMetadata.Schemas!);
        Assert.Null(p.Manifest.ItemMetadata.Values);
        var dest = new LoadedCookBook { Manifest = book.Manifest, Recipes = [LoadedRecipe.Empty("kit","Kit")] };
        var result = PortableAssetEdits.ImportIngredient(dest,"kit",p,[]);
        Assert.Null(result.Recipe("kit").Ingredient("field").Manifest.ItemMetadata);
        var owner = "/recipes/kit/ingredients/field/variants/spare~0field";
        Assert.Null(MetadataEdits.Apply(result, Set(new ItemBlockEdit(owner,null))).Recipe("kit").Ingredient("field").Manifest.Variants[0].ItemMetadata);
        Assert.Throws<InvalidDataException>(()=>MetadataEdits.Apply(result, Set(new ItemBlockEdit(owner.Replace("~0","~"),null))));
    }

    [Fact]
    public void Recipe_portable_schema_slice_includes_trait_and_requires_only_dependencies_but_not_book_defaults()
    {
        var b = Empty(new CookBookManifest("parts","Parts",Canvas,new("Parts","Parts","P"), new Dictionary<string,double>()),
            Block("""{"format":1,"schemas":{"d:req":{"version":1,"fields":{"m":{"type":"int"}}},"d:trait":{"version":1,"fields":{"metal":{"type":"string","public":true}}},"d:unrelated":{"version":1,"fields":{"other":{"type":"int"}}}},"values":{"d:req":{"m":1},"d:trait":{"metal":"Gold"}}}"""));
        using var art = Layer("base","Base",null,V("one"));
        var recipe = new LoadedRecipe { Manifest = new("kit","Kit",["base"],[]) { ItemMetadata =
            Block("""{"requires":["d:req"],"traits":[{"name":"Metal","path":"/d:trait/metal","required":true}]}""") }, Ingredients=[art] };
        var assembled = CookBookEdits.UpsertRecipe(b,recipe,1);
        using var p = PortableAssetEdits.ExtractRecipe(assembled,"kit");
        Assert.Equal(["d:req","d:trait"],p.Manifest.ItemMetadata!.Schemas!.Keys);
        Assert.Null(p.Manifest.ItemMetadata.Values);
        Assert.Null(art.Manifest.ItemMetadata);
    }

    [Fact]
    public void A_future_or_wrong_wire_format_cannot_be_silently_rewritten_as_current()
    {
        using var b = Hardware();
        var src = b.Recipe("gpu").Ingredient("cooler");
        var unknown = MetadataEdits.Layer(src,src.Manifest with { SchemaVersion = 100 });
        Assert.Throws<UnsupportedSchemaVersionException>(()=>IngredientDraft.FromLoaded(unknown,Canvas));
        Assert.Throws<InvalidDataException>(()=>MetadataEdits.Apply(unknown,Set(new ItemBlockEdit("/",null))));
        var draft = IngredientDraft.FromLoaded(src,Canvas);
        draft.ItemMetadata = new() { Format = 100 };
        Assert.Throws<InvalidDataException>(()=>draft.RemoveVariant("long"));
        Assert.Throws<InvalidDataException>(()=>draft.DuplicateVariant("long","mk2","Mk2"));
        draft.Variants.Clear();
        Assert.Throws<InvalidDataException>(()=>IngredientDraftExporter.ExportLoaded(draft));
    }

    [Fact]
    public void Editing_variant_labels_retains_nonopaque_pixels_and_recomputes_alpha_cache()
    {
        using var src = Layer("ink","Ink",null,V("base"));
        src.VariantImages["base"][0,0] = new Rgba32(18,99,3,53);
        var draft = IngredientDraft.FromLoaded(src, Canvas);
        draft.Variants[0].Name = "Label";
        using var edited = IngredientDraftExporter.ExportLoaded(draft);
        Assert.Equal(src.VariantImages["base"][0,0], edited.VariantImages["base"][0,0]);
        Assert.True(edited.Manifest.PartialAlpha);
        Assert.Equal("base",edited.Manifest.Variants[0].Id);
    }


    [Theory]
    [InlineData(LayerKind.Static)]
    [InlineData(LayerKind.Dynamic)]
    public void Value_map_rename_refuses_colored_source_before_conversion_but_exact_gray_and_alpha_roundtrip(LayerKind kind)
    {
        using var raw = Layer("map", "Map", null, V("one"));
        var src = MetadataEdits.Layer(raw, raw.Manifest with { Kind = kind });
        var pixel = new Rgba32(5,77,203,90);
        raw.VariantImages["one"][0,0] = pixel;
        Assert.Throws<InvalidDataException>(()=>IngredientDraft.FromLoaded(src,Canvas));
        Assert.Equal(pixel,raw.VariantImages["one"][0,0]);
        // A transparent RGB payload is still part of the source bytes.
        raw.VariantImages["one"][0,0] = new Rgba32(5,77,203,0);
        Assert.Throws<InvalidDataException>(()=>IngredientDraft.FromLoaded(src,Canvas));
        var gray = new Rgba32(77,77,77,90);
        for (int y=0; y<Canvas.Height; y++)
            for (int x=0; x<Canvas.Width; x++) raw.VariantImages["one"][x,y] = gray;
        var draft = IngredientDraft.FromLoaded(src,Canvas);
        draft.Name = "Relabeled";
        using var renamed = IngredientDraftExporter.ExportLoaded(draft);
        Assert.Equal(gray,renamed.VariantImages["one"][0,0]);
        Assert.Equal("Relabeled",renamed.Manifest.Name);
        Assert.Equal("map",renamed.Manifest.Id);
        Assert.Same(src.Depths["one"],renamed.Depths["one"]);
    }

    [Fact]
    public void Adding_to_a_future_draft_refuses_before_allocating_or_mutating()
    {
        using var book = Hardware();
        var draft = IngredientDraft.FromLoaded(book.Recipe("gpu").Ingredient("cooler"),Canvas);
        draft.ItemMetadata = new() { Format = 72 };
        int before = draft.Variants.Count;
        Assert.Throws<InvalidDataException>(()=>draft.AddVariant("new","New",1));
        Assert.Equal(before,draft.Variants.Count);
        draft.ItemMetadata = Auth("cooler");
        draft.Variants[1].ItemMetadata = new() { Format = 72 };
        Assert.Throws<InvalidDataException>(()=>draft.AddVariant("new","New",1));
        Assert.Equal(before,draft.Variants.Count);
        draft.Variants[1].ItemMetadata = Auth("long");
        Assert.Equal("new",draft.AddVariant("new","New",1).Id);
        Assert.Equal(before+1,draft.Variants.Count);
    }

    [Fact]
    public void Removing_or_replacing_future_archive_descendant_refuses_before_returning_any_edited_graph()
    {
        using var b = Hardware();
        var r = b.Recipe("gpu");
        var badge = r.Ingredient("badge");
        var future = MetadataEdits.Layer(badge,badge.Manifest with { SchemaVersion=72 });
        var nested = new LoadedRecipe { Manifest = r.Manifest, Ingredients = [r.Ingredient("cooler"), future] };
        var input = new LoadedCookBook { Manifest=b.Manifest,Recipes=[nested] };
        Assert.Throws<UnsupportedSchemaVersionException>(()=>CookBookEdits.RemoveIngredient(input,"gpu","badge"));
        Assert.Throws<UnsupportedSchemaVersionException>(()=>CookBookEdits.UpsertIngredient(input,"gpu",badge));
        Assert.Throws<UnsupportedSchemaVersionException>(()=>CookBookEdits.RemoveRecipe(input,"gpu"));
        Assert.Throws<UnsupportedSchemaVersionException>(()=>CookBookEdits.UpsertRecipe(input,r,1));
        Assert.Throws<UnsupportedSchemaVersionException>(()=>CookBookEdits.UpsertIngredient(b,"gpu",future));
        Assert.Equal(72,input.Recipes.Single().Ingredient("badge").Manifest.SchemaVersion);
        Assert.Equal(["cooler","badge"],input.Recipes[0].Manifest.LayerOrder);
        Assert.Equal(["cooler"], CookBookEdits.RemoveIngredient(b,"gpu","badge").Recipes[0].Manifest.LayerOrder);
        var unknownRoot = new LoadedCookBook { Manifest = b.Manifest with { SchemaVersion=72 }, Recipes=b.Recipes };
        Assert.Throws<UnsupportedSchemaVersionException>(()=>CookBookEdits.RemoveRecipe(unknownRoot,"gpu"));
    }

    [Theory]
    [InlineData("LONG")]
    [InlineData("long")]
    public void Sibling_id_collisions_are_refused_at_add_duplicate_export_and_assembled_graph_boundaries(string colliding)
    {
        using var book = Hardware();
        var src = book.Recipe("gpu").Ingredient("cooler");
        var draft = IngredientDraft.FromLoaded(src,Canvas);
        Assert.Throws<InvalidOperationException>(()=>draft.AddVariant(colliding,"Other",1));
        Assert.Throws<InvalidOperationException>(()=>draft.DuplicateVariant("short",colliding,"Other"));
        Assert.Equal(2,draft.Variants.Count);
        draft.Variants.Add(new(colliding,"Other",1,ValueMap.ForCanvas(Canvas),ColorMap.ForCanvas(Canvas)));
        Assert.Throws<InvalidOperationException>(()=>IngredientDraftExporter.Export(draft));
        var malformed = MetadataEdits.Layer(src,src.Manifest with { Variants = [..src.Manifest.Variants, V(colliding)] });
        Assert.Throws<InvalidDataException>(()=>CookBookEdits.UpsertIngredient(book,"gpu",malformed));
        Assert.Throws<InvalidDataException>(()=>IngredientDraft.FromLoaded(malformed,Canvas));
        Assert.Equal(2,src.Manifest.Variants.Count);
    }

    [Fact]
    public void Generated_zip_name_policy_rejects_malformed_utf16_and_byte_overflow_but_keeps_mixed_unicode_unmodified()
    {
        using var book = Hardware();
        var src=book.Recipe("gpu").Ingredient("cooler");
        foreach (var bad in new[] {"bad\uD800id","../bad",new string('é',32_762)})
        {
            var draft = IngredientDraft.FromLoaded(src,Canvas);
            Assert.Throws<InvalidDataException>(()=>draft.AddVariant(bad,"New",1));
            Assert.Throws<InvalidDataException>(()=>draft.DuplicateVariant("short",bad,"New"));
            Assert.Equal(2,draft.Variants.Count);
            draft.Variants.Add(new(bad,"New",1,ValueMap.ForCanvas(Canvas),ColorMap.ForCanvas(Canvas)));
            Assert.Throws<InvalidDataException>(()=>IngredientDraftExporter.Export(draft));
            var malformed=MetadataEdits.Layer(src,src.Manifest with { Variants = [V(bad)] });
            Assert.Throws<InvalidDataException>(()=>CookBookEdits.UpsertIngredient(book,"gpu",malformed));
        }
        var validDraft=IngredientDraft.FromLoaded(src,Canvas);
        const string id="été界🦊";
        validDraft.DuplicateVariant("long",id,"Unicode");
        using var output=IngredientDraftExporter.ExportLoaded(validDraft);
        Assert.Contains(id,output.VariantImages.Keys);
        Assert.Equal(id,output.Manifest.Variants.Last().Id);
        Assert.Equal(3,CookBookEdits.UpsertIngredient(book,"gpu",output).Recipe("gpu").Ingredient("cooler").Manifest.Variants.Count);
    }

    [Fact]
    public void Portable_import_rejects_case_colliding_archive_entries_without_adding_registry_or_owner()
    {
        using var a = Layer("asset","Asset",null,V("long"),V("LONG"));
        using var b = Hardware();
        var target = new LoadedCookBook { Manifest = b.Manifest with { ItemMetadata=null, Canvas=Canvas },
            Recipes = [LoadedRecipe.Empty("gpu","GPU")] };
        Assert.Throws<InvalidDataException>(()=>PortableAssetEdits.ImportIngredient(target,"gpu",a,[]));
        Assert.Empty(target.Recipe("gpu").Ingredients);
        Assert.Null(target.Manifest.ItemMetadata);
    }


    [Theory]
    [InlineData(LayerKind.Static)]
    [InlineData(LayerKind.Dynamic)]
    [InlineData(LayerKind.Custom)]
    public void Single_frame_draft_never_flattens_a_non_still_source(LayerKind kind)
    {
        using var raw = Layer("image","Image",null,V("multi"));
        var src = MetadataEdits.Layer(raw,raw.Manifest with { Kind = kind });
        var image = raw.VariantImages["multi"];
        image.Frames.AddFrame(image.Frames.RootFrame);
        Assert.Throws<InvalidDataException>(()=>IngredientDraft.FromLoaded(src,Canvas));
        Assert.Equal(2,image.Frames.Count);
    }

}
