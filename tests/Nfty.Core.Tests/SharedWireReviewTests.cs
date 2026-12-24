using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;

namespace Nfty.Core.Tests;

public class SharedWireReviewTests
{
    [Theory]
    [InlineData("min")]
    [InlineData("max")]
    public void Numeric_bounds_use_exact_decimal_policy_on_both_directions(string property)
    {
        var json = "{\"type\":\"decimal\",\"" + property + "\":0.123456789012345678901234567895}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ComponentField>(json, Json.Options));
        var bounds = new ComponentField("decimal") { Min = 0.125m, Max = 1.25m };
        Assert.Equal(bounds, JsonSerializer.Deserialize<ComponentField>(JsonSerializer.Serialize(bounds, Json.Options), Json.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new ComponentField("decimal") { Min = decimal.MaxValue }, Json.Options));
    }

    [Fact]
    public void Programmatic_and_wire_values_and_owner_aggregates_share_limits()
    {
        var large = new MetadataValue.Sequence(Enumerable.Repeat<MetadataValue>(new MetadataValue.Integer(1), 257));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize<MetadataValue>(large, Json.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<MetadataValue>("[" + string.Join(',',Enumerable.Repeat("1",257)) + "]",Json.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize<MetadataValue>(new MetadataValue.Text(new string('a',4097)),Json.Options));
        MetadataValue deep = new MetadataValue.Integer(1);
        for (int i=0;i<12;i++) deep = new MetadataValue.Sequence([deep]);
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize<MetadataValue>(deep,Json.Options));
        var group = new MetadataValue.Sequence(Enumerable.Repeat<MetadataValue>(new MetadataValue.Integer(1),255));
        var block = new ItemMetadataBlock { Values = Enumerable.Range(0,5).ToDictionary(i=>"component:"+i, _=>(MetadataValue)group) };
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(block, Json.Options));
        var text = new MetadataValue.Text(new string('a',4000));
        var oversized = new ItemMetadataBlock { Values = Enumerable.Range(0,17).ToDictionary(i=>"component:"+i, _=>(MetadataValue)text) };
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(oversized,Json.Options));
        var input = "{\"values\":" + JsonSerializer.Serialize(oversized.Values,Json.Options) + "}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ItemMetadataBlock>(input,Json.Options));
    }

    [Fact]
    public void Authoring_and_resolved_snapshots_do_not_alias_input_collections()
    {
        var nested = new Dictionary<string,ComponentField>(StringComparer.OrdinalIgnoreCase) { ["A"]=new("int") };
        var descriptor = new ComponentField("object") { Fields = nested };
        var fields = new Dictionary<string,ComponentField> { ["nested"]=descriptor };
        var schema = new ComponentSchema(1, fields);
        var schemas = new Dictionary<string,ComponentSchema> { ["p:x"]=schema };
        var traits = new List<TraitBinding> { new("First","/p:x/nested/A"), new("Second","/p:x/nested/A") };
        var requires = new List<string> { "p:x" };
        var values = new Dictionary<string,MetadataValue> { ["p:x"]=new MetadataValue.Integer(1) };
        var overrides = new List<string> { "/p:x/nested/A" };
        var b = new ItemMetadataBlock { Schemas=schemas, Traits=traits, Requires=requires, Values=values, Overrides=overrides };
        var components = new Dictionary<string,ResolvedComponent> { ["p:x"] = new(1,new MetadataValue.Object(values)) };
        var r = new ResolvedItemComponents(components,schemas,traits,null);
        nested.Clear(); fields.Clear(); schemas.Clear(); traits.Clear(); requires.Clear(); values.Clear(); overrides.Clear(); components.Clear();
        Assert.True(b.Schemas!["p:x"].Fields["nested"].Fields!.ContainsKey("A"));
        Assert.False(b.Schemas["p:x"].Fields["nested"].Fields!.ContainsKey("a"));
        Assert.Equal(new[]{"First","Second"},b.Traits!.Select(t=>t.Name)); Assert.Single(b.Requires!);
        Assert.Single(b.Values!); Assert.Single(b.Overrides!); Assert.Single(r.Components); Assert.Single(r.Schemas);
        Assert.Equal(2,r.Traits.Count);
        var restored = JsonSerializer.Deserialize<ItemMetadataBlock>(JsonSerializer.Serialize(b,Json.Options),Json.Options)!;
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string,ComponentSchema>)restored.Schemas!).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<TraitBinding>)restored.Traits!).Clear());
    }

    [Fact]
    public void Unknown_edit_and_selection_members_are_rejected_including_nested_operands()
    {
        const string edit="""{"format":1,"edits":[],"typo":true}""";
        const string nested="""{"format":1,"edits":[{"owner":"/","block":null,"typo":false}]}""";
        const string select="""{"format":1,"bookDigest":"hash","recipeId":"gpu","layers":[{"ingredientId":"cooler","variantId":"long","typo":1}]}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ItemEditRequest>(edit,Json.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ItemEditRequest>(nested,Json.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ItemSelectionRequest>(select,Json.Options));
    }

    [Fact]
    public async Task Future_well_formed_archive_refuses_before_allocating_any_unpack_target()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName,"future.set");
            using (var archive = ZipFile.Open(path,ZipArchiveMode.Create))
            {
                using (var text = new StreamWriter(archive.CreateEntry("images/read-later.txt").Open())) text.Write("ordinary payload");
                using var header = archive.CreateEntry("set.json").Open();
                var m = new SetManifest("Parts",0,"s", null,"fixture",[],[]) { Format = 2 };
                JsonSerializer.Serialize(header,m, Json.Options);
            }
            string NoUnpack() => throw new InvalidOperationException("Reader touched extraction before format gate.");
            Assert.Contains("format 2",Assert.Throws<CorruptSetException>(()=>SetReader.Read(path,NoUnpack,null)).Message);
            Assert.Contains("format 2",(await Assert.ThrowsAsync<CorruptSetException>(()=>SetReader.ReadAsync(path,default,NoUnpack,null,null))).Message);
            Assert.Contains("format 2",Assert.Throws<CorruptSetException>(()=>SetExporter.Plan(path, ExportOptions.For(ExportPreset.AssetPack))).Message);
        }
        finally { dir.Delete(true); }
    }
}
