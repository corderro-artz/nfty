using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using Nfty.Ticket;

namespace Nfty.Core.Tests;

public sealed class IntegratedItemContractTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    public void Dispose() => temp.Delete(true);

    private static JsonElement Fixture(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "tests", "contracts", "rich-items-v1", name);
            if (!File.Exists(p)) continue;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(p));
            return doc.RootElement.Clone();
        }
        throw new FileNotFoundException(name);
    }

    // Hand-assembled native archive inputs: omitting pixels proves every operation here is pure.
    private static byte[] Zip<T>(T manifest, params (string Path, byte[] Data)[] entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = zip.CreateEntry("manifest.json").Open())
                JsonSerializer.Serialize(entry, manifest, Json.Options);
            foreach (var (path, data) in entries)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(data);
            }
        }
        return memory.ToArray();
    }
    private string Save(string file, byte[] bytes)
    {
        var path = Path.Combine(temp.FullName, file);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string FixtureArchive()
    {
        var input = Fixture("hardware.authored.json");
        ItemMetadataBlock Block(string k) => input.GetProperty(k).Deserialize<ItemMetadataBlock>(Json.Options)!;
        var cooler = new IngredientManifest("cooler", "Cooler", LayerKind.Custom, null,
            [new Variant("long", "Long", 1) { ItemMetadata = Block("long") }, new("short", "Short", 1)])
            { ItemMetadata = Block("cooler") };
        var badge = new IngredientManifest("badge", "Badge", LayerKind.Custom, null, [new("on", "On", 1)]) { ItemMetadata = Block("badge") };
        var plate = new IngredientManifest("plate", "Plate", LayerKind.Custom, null, [new("black", "Black", 1)]);
        var gpu = new RecipeManifest("gpu", "GPU", ["cooler", "badge"], [], AbsentPercent: new Dictionary<string,double> { ["badge"]=50 },
            Canvas: new(64,32)) { ItemMetadata = Block("gpu") };
        var chassis = new RecipeManifest("case", "Case", ["plate"], [], Canvas: new(64,64));
        var book = new CookBookManifest("clockout","Clockout",new(32,32),new("Clockout", "Modular PC parts", "CLK"),
            new Dictionary<string,double> { ["gpu"]=1, ["case"]=3 }) { ItemMetadata = Block("book") };
        return Save("clockout.cbk", Zip(book, ("recipes/gpu.rcp", Zip(gpu, ("ingredients/cooler.igt", Zip(cooler)),
            ("ingredients/badge.igt", Zip(badge)))), ("recipes/case.rcp", Zip(chassis, ("ingredients/plate.igt", Zip(plate))))));
    }

    [Fact]
    public void One_native_graph_produces_the_frozen_definition_public_token_and_three_distinct_rates()
    {
        var path = FixtureArchive();
        var original = File.ReadAllBytes(path);
        Assert.Empty(Validator.ValidateItemDeclarations(path));
        var graph = ArchivePeek.InspectCookBookTree(path, true);
        var prepared = Assert.IsType<PreparedItemResolver>(ItemResolver.Prepare(graph).Result);
        ExactLayerSelection[] bare = [new("cooler","long"), new("badge",null)];
        var resolved = Assert.IsType<ItemResolution>(prepared.Resolve("gpu", bare).Result);
        var key = Assert.IsType<DefinitionKey>(resolved.Item.Key);
        Assert.Equal(new("clockout:gpu",1,Fixture("canonical.vectors.json")[2].GetProperty("sha256").GetString()!),key);
        Assert.Contains(resolved.Trace, t => t.Reason == "omitted");
        var fields = Assert.IsType<MetadataValue.Object>(resolved.Item.Components["pc:gpu"].Value).Fields;
        Assert.Equal(new MetadataValue.Integer(285),fields["lengthMm"]);
        Assert.Equal(new MetadataValue.Integer(3),fields["fans"]);

        var frozen = Fixture("observed.expected.json");
        var observations = frozen.GetProperty("rows").EnumerateArray().SelectMany(e =>
        {
            var rows = new List<ExactLayerSelection>();
            if (e.TryGetProperty("selected", out var selected))
                rows.AddRange(selected.EnumerateObject().Select(k => new ExactLayerSelection(k.Name,k.Value.GetString())));
            if (e.TryGetProperty("omitted", out var omitted))
                rows.AddRange(omitted.EnumerateArray().Select(k => new ExactLayerSelection(k.GetString()!,null)));
            var recipe = e.GetProperty("recipe").GetString()!;
            if (recipe == "case") rows.Add(new("plate","black"));
            Assert.NotNull(prepared.Resolve(recipe,rows).Result);
            return Enumerable.Repeat(new SelectionObservation(recipe,rows), e.GetProperty("count").GetInt32());
        });
        var calc = new NativeRateCalculator(graph, false);
        var game = frozen.GetProperty("target").GetProperty("game");
        var probability = game.GetProperty("numerator").GetDecimal()/game.GetProperty("denominator").GetDecimal();
        GameRateManifest manifest = new(1,"fraction",[key],[new GameRateRow(key, new(game.GetProperty("poolId").GetString()!,
            1,"standard",1,true,"none","pinnedDefinition","exact",probability))],[]);
        var bound = GameRateManifest.Read(JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options),[key]);
        var rates = calc.Snapshot("gpu",bare,ObservedSelections.Count("constructed-20",observations),key,bound);
        Assert.Equal("exact",rates.Generation.Certainty);
        Assert.Equal(1d/16,rates.Generation.Probability);
        Assert.Equal((2,20),(rates.Observed.Count,rates.Observed.SetSize));
        Assert.Equal(1m/20,Assert.Single(rates.Game).Probability);

        var menu = MenuProjection.From(graph);
        string menuJson = JsonSerializer.Serialize(menu, Json.Options);
        Assert.DoesNotContain("itemMetadata",menuJson,StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_OPTIONAL_BADGE",menuJson,StringComparison.Ordinal);
        var gpuMenu = menu.Recipes.Single(r => r.Id == "gpu");
        var visual = new List<MetadataAttribute> { new("Type",gpuMenu.Name) };
        foreach (var selection in bare)
        {
            var layer = gpuMenu.Layers.Single(l => l.Id == selection.IngredientId);
            visual.Add(new(layer.Name, selection.VariantId is {} id ? layer.Variants.Single(v => v.Id == id).Name : MetadataTraits.Absent));
        }
        var profile = new PublicProfile(PublicTarget.OpenSea) { ForRelease = true, ImageBaseUri = "https://example.com/images/",
            ModelBaseUri = "https://example.com/models/", TokenBaseUri = "https://example.com/metadata/" };
        byte[] Public(ResolvedItemComponents item) => PublicProjection.Create(profile,1,"Clockout","Modular PC parts",visual,item,
            profile.Address(1).ImageEntry,"models/0001.glb").Token.ToUtf8();
        var actual = Public(resolved.Item);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture("opensea.expected.json").GetRawText()),JsonNode.Parse(actual)));
        Assert.Equal(actual,PublicToken.Read(actual,PublicTarget.OpenSea).ToUtf8());
        // With the private badge present the native key and values really change. The public binder cannot disclose it.
        var badged = Assert.IsType<ItemResolution>(prepared.Resolve("gpu",[bare[0],new("badge","on")]).Result);
        Assert.NotEqual(key,badged.Item.Key);
        Assert.Contains("PRIVATE_OPTIONAL_BADGE",JsonSerializer.Serialize(badged.Item.Components,Json.Options),StringComparison.Ordinal);
        visual[^1] = new("Badge","On");
        var badgedJson = Encoding.UTF8.GetString(Public(badged.Item));
        foreach (var field in new[] {"PRIVATE_OPTIONAL_BADGE","dropRates","fixture:parts","boardW","schemas","clockout:gpu","observed"})
            Assert.DoesNotContain(field,badgedJson,StringComparison.Ordinal);

        // The metadata-only lane has not opened any general decode/cooking or native publication route.
        Assert.Throws<InvalidDataException>(() => CookBookArchive.Read(path));
        Assert.Equal(original,File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("rarityPercent","memoryGB")]
    [InlineData("Memory","dropRatePercent")]
    [InlineData("Calculated Rarity","memoryGB")]
    [InlineData("Draw Count","memoryGB")]
    public void Authoring_and_public_projection_share_one_reserved_statistics_policy(string label, string field)
    {
        var json = """{"format":1,"schemas":{"pc:gpu":{"version":1,"fields":{"FIELD":{"type":"int","public":true}}}},"traits":[{"name":"LABEL","path":"/pc:gpu/FIELD"}]}"""
            .Replace("FIELD", field, StringComparison.Ordinal).Replace("LABEL", label, StringComparison.Ordinal);
        var b = JsonSerializer.Deserialize<ItemMetadataBlock>(json, Json.Options)!;
        Assert.True(PublicTokenLint.IsReservedRateAlias(label) || PublicTokenLint.IsReservedRateAlias("/pc:gpu/" + field));
        var owner = Assert.Single(ItemSchemaValidator.ValidateOwner(b,ItemOwnerKind.Book,"/"));
        Assert.Equal(("trait.rateAlias","/","/traits"),(owner.Code,owner.Owner,owner.Path));
        var path = Save("standalone.rcp",Zip(new RecipeManifest("gpu","GPU",["i"],[]) { ItemMetadata = b },
            ("ingredients/i.igt",Zip(new IngredientManifest("i","Layer",LayerKind.Custom,null,[new("v","V",1)])))));
        Assert.Equal("trait.rateAlias",Assert.Single(Validator.ValidateItemDeclarations(path)).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_the_held_archive_not_its_path_can_pin_a_real_ticket(bool asynchronous)
    {
        string fixture = Path.Combine(AppContext.BaseDirectory,"fixtures","v4","VaporPets.cbk");
        using var held = File.OpenRead(fixture);
        string other = FixtureArchive(); // another valid ZIP at the diagnostic filename
        string correct = CookBookArchive.HashOf(fixture), wrong = CookBookArchive.HashOf(other);
        Assert.NotEqual(correct, wrong);
        using var saved = asynchronous ? await CookBookArchive.ReadSnapshotAsync(held, other, default)
            : CookBookArchive.ReadSnapshot(held, other);
        Assert.Equal(correct,saved.SourceSha256);
        var menu = Ticketer.Prepare(MenuProjection.From(saved));
        var rng = new SplitMix64Rng(5931);
        AssetTicket? ticket = null;
        for (int n=0; n<100 && ticket is null; n++) ticket = Ticketer.TryRoll(menu,rng);
        Assert.NotNull(ticket);
        var wireTicket = AssetTicket.Parse(ticket.ToWire());
        Assert.NotNull(ItemResolver.ResolveTicket(saved,correct,wireTicket).Result);
        Assert.Contains(ItemResolver.ResolveTicket(saved,wrong,wireTicket).Diagnostics,d => d.Code == "selection.source");
        var edited = Editing.CookBookEdits.EditRecipeManifest(saved,ticket.RecipeId,r => r with { Name = "Changed" });
        Assert.Contains(ItemResolver.ResolveTicket(edited,correct,wireTicket).Diagnostics,d => d.Code == "selection.source");
    }

    [Fact]
    public void Standalone_ingredient_binds_nested_variants_with_its_actual_own_registry()
    {
        var b = new ItemMetadataBlock { Format = 1 };
        var v = new Variant("v","V",1) { ItemMetadata = new() { Values = new Dictionary<string,MetadataValue>
            { ["test:missing"] = new MetadataValue.Object(new Dictionary<string,MetadataValue>()) } } };
        var part = new IngredientManifest("i","Layer",LayerKind.Custom,null,[v]) { ItemMetadata = b };
        var diag = Assert.Single(Validator.ValidateItemDeclarations(Save("part.igt",Zip(part))));
        Assert.Equal(("schema.unresolved","/ingredient/variants/v","/test:missing"),(diag.Code,diag.Owner,diag.Path));
    }
}
