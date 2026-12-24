using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish.Profiles;

namespace Nfty.Core.Tests;

public class PublicProjectionContractTests
{
    private static readonly MetadataAttribute[] Visual = [new("Type", "GPU"), new("Cooler", "Long"), new("Badge", "None")];
    private static readonly PublicProfile Release = new(PublicTarget.OpenSea)
    {
        ForRelease = true, ImageBaseUri = "https://example.com/images/", ModelBaseUri = "https://example.com/models/",
        TokenBaseUri = "https://example.com/metadata/",
    };
    private static string Fixture(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, "tests", "contracts", "rich-items-v1", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(name);
    }
    private static MetadataValue.Object Obj(params (string Name, MetadataValue Value)[] fields) =>
        new(fields.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal));

    // Build a Wave 1 snapshot, not a parallel resolver. The registry and ordered binding lists come from
    // the untouched input fixture; the native selection's expected resolved values are hand specified.
    private static ResolvedItemComponents Hardware(bool presentBadge = false)
    {
        using var authored = JsonDocument.Parse(Fixture("hardware.authored.json"));
        var book = authored.RootElement.GetProperty("book").Deserialize<ItemMetadataBlock>(Json.Options)!;
        var gpu = authored.RootElement.GetProperty("gpu").Deserialize<ItemMetadataBlock>(Json.Options)!;
        return new(new Dictionary<string,ResolvedComponent>
        {
            ["game:item"] = new(1, presentBadge
                ? Obj(("tier", new MetadataValue.Text("Common")), ("badge", new MetadataValue.Text("PRIVATE_OPTIONAL_BADGE")))
                : Obj(("tier", new MetadataValue.Text("Common")))),
            ["pc:gpu"] = new(1, Obj(("memoryGB", new MetadataValue.Integer(8)), ("boardW",new MetadataValue.Integer(115)),
                ("fans",new MetadataValue.Integer(3)), ("lengthMm",new MetadataValue.Integer(285)))),
        }, book.Schemas!, [..book.Traits!, ..gpu.Traits!], new DefinitionKey("clockout:gpu",1,"never-public-key"));
    }

    private static PublicProjectionResult Project(PublicProfile? profile = null, ResolvedItemComponents? item = null,
        int n = 1, bool model = false, IReadOnlyList<MetadataAttribute>? visual = null)
    {
        profile ??= Release;
        var a = profile.Address(n);
        return PublicProjection.Create(profile,n,"Clockout","Modular PC parts",visual ?? Visual,item ?? Hardware(),
            a.ImageEntry,model ? "models/" + a.Stem + ".glb" : null);
    }
    private static JsonObject Document(PublicToken token) => JsonNode.Parse(token.ToUtf8())!.AsObject();

    [Fact]
    public void Complete_frozen_OpenSea_object_matches_including_row_order_and_numeric_type()
    {
        var projected = Project(model:true);
        var bytes = projected.Token.ToUtf8();
        var expected = JsonNode.Parse(Fixture("opensea.expected.json"));
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(bytes)));
        Assert.Equal(bytes, PublicToken.Read(bytes,PublicTarget.OpenSea).ToUtf8());
        string json = Encoding.UTF8.GetString(bytes);
        foreach (var privateFact in new [] { "clockout:gpu", "never-public-key", "PRIVATE_OPTIONAL_BADGE", "boardW",
            "lengthMm", "schemas", "dropRates", "rarityPct", "seed", "generation", "observed", "gameDrop", "binding" })
            Assert.DoesNotContain(privateFact, json, StringComparison.Ordinal);
        Assert.Equal("models/0001.glb", projected.ModelEntry);
        Assert.Equal("https://example.com/metadata/0001.json", projected.Address.TokenUri);
        Assert.Empty(projected.Conversions);
    }

    [Fact]
    public void Present_private_badge_and_actual_medical_fixture_do_not_change_the_disclosure_boundary()
    {
        var visible = new MetadataAttribute[] { new("Type","GPU"), new("Cooler","Long"), new("Badge","Present") };
        string gpu = Encoding.UTF8.GetString(Project(item:Hardware(presentBadge:true),visual:visible).Token.ToUtf8());
        Assert.Contains("Present",gpu,StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_OPTIONAL_BADGE",gpu,StringComparison.Ordinal);
        using var source=JsonDocument.Parse(Fixture("medical.expected.json"));
        var root=source.RootElement;
        var components=root.GetProperty("components").Deserialize<Dictionary<string,ResolvedComponent>>(Json.Options)!;
        var schemas=components.ToDictionary(x=>x.Key,x=>new ComponentSchema(x.Value.Version,
            ((MetadataValue.Object)x.Value.Value).Fields.ToDictionary(f=>f.Key,f=>new ComponentField(f.Value switch
            {
                MetadataValue.Integer => "int", MetadataValue.Number => "decimal", MetadataValue.Boolean => "bool",
                MetadataValue.Text => "string", _=>throw new InvalidDataException(),
            }),StringComparer.Ordinal)),StringComparer.Ordinal);
        var item=new ResolvedItemComponents(components,schemas,[],new(root.GetProperty("family").GetString()!,1,"private-key"));
        var p=Project(item:item,visual:[new("Type","Trauma Kit"),new("Closure","Zip pulls")]);
        var json=Encoding.UTF8.GetString(p.Token.ToUtf8());
        Assert.Equal(root.GetProperty("visualClosureRows").GetInt32(),p.Token.GetTraits().Count(t=>t.Name=="Closure"));
        foreach(var forbidden in root.GetProperty("publicForbidden").EnumerateArray())
            Assert.DoesNotContain(forbidden.GetString()!,json,StringComparison.Ordinal);
        Assert.DoesNotContain("loot:",json,StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Drop Rate", "/demo:card/value")]
    [InlineData("Display", "/demo:stats/observedCount")]
    [InlineData("Display", "/game:drop_rates/value")]
    [InlineData("Rarity % Pct", "/demo:card/value")]
    [InlineData("Generation Odds", "/demo:card/value")]
    [InlineData("Stats", "/demo:card/report_url")]
    public void A_public_flag_cannot_authorize_a_known_rate_alias(string name,string path)
    {
        var original=Hardware();
        var aliased=new ResolvedItemComponents(original.Components,original.Schemas,[new(name,path)],original.Key);
        Assert.True(PublicTokenLint.IsReservedRateAlias(name) || PublicTokenLint.IsReservedRateAlias(path));
        Assert.Throws<InvalidDataException>(()=>Project(item:aliased));
    }

    [Fact]
    public void Oversize_token_refuses_in_both_directions_and_mutated_dto_is_rechecked()
    {
        var token=Project().Token;
        Assert.Throws<InvalidDataException>(()=>(token with {Description=new string('x',2*1024*1024)}).ToUtf8());
        Assert.Throws<InvalidDataException>(()=>(token with {Image="invalid"}).ToUtf8());
        Assert.Throws<JsonException>(()=>PublicToken.Read(new byte[2*1024*1024+1],PublicTarget.Erc721));
    }

    [Fact]
    public void Skipped_model_never_gets_an_animation_reference_even_when_base_uri_is_configured()
    {
        var p = Project();
        Assert.Null(p.ModelEntry);
        Assert.False(Document(p.Token).ContainsKey("animation_url"));
    }

    [Fact]
    public void Art_only_visual_rank_is_not_confused_with_publication_of_native_rarity_statistics()
    {
        var empty=new ResolvedItemComponents(new Dictionary<string,ResolvedComponent>(),new Dictionary<string,ComponentSchema>(),[],null);
        var p=Project(item:empty,visual:[new("Type","Scout"),new("Rank","Corporal")]);
        Assert.Equal("Corporal",p.Token.GetTraits()[1].Value.Text);
    }

    [Fact]
    public void Metadata_directory_pin_binds_token_uri_after_media_without_changing_projected_token_bytes()
    {
        var pending=Release with {TokenBaseUri=null, AwaitingTokenDirectoryPin=true};
        var first=Project(pending);
        Assert.Null(first.Address.TokenUri);
        var final=Project(pending with {AwaitingTokenDirectoryPin=false,TokenBaseUri="ipfs://bafyexample/"});
        Assert.Equal("ipfs://bafyexample/0001.json",final.Address.TokenUri);
        Assert.Equal(first.Token.ToUtf8(),final.Token.ToUtf8());
        Assert.Throws<InvalidDataException>(()=>Project(Release with {AwaitingTokenDirectoryPin=true}));
    }

    [Fact]
    public void Zero_start_is_applied_once_to_every_token_path_and_not_to_native_data()
    {
        var item = Hardware();
        var before = JsonSerializer.SerializeToUtf8Bytes(item, Json.Options);
        var p = Project(Release with {Files=new(SetFiles.TokenIdWord, 0), ExternalUrlBase="https://clockout.example/item/"}, item, model:true);
        var json = Document(p.Token);
        Assert.Equal("Clockout #0",p.Token.Name);
        Assert.Equal("metadata/0",p.Address.MetadataEntry);
        Assert.Equal("https://example.com/metadata/0",p.Address.TokenUri);
        Assert.Equal("https://example.com/images/0.png",p.Token.Image);
        Assert.Equal("https://example.com/models/0.glb",json["animation_url"]!.GetValue<string>());
        Assert.Equal("https://clockout.example/item/0",json["external_url"]!.GetValue<string>());
        Assert.Equal(before, JsonSerializer.SerializeToUtf8Bytes(item, Json.Options));
    }

    [Fact]
    public void Local_preview_uses_relative_planned_paths_and_release_refuses_unconfigured_uris()
    {
        var local = new PublicProfile(PublicTarget.OpenSea);
        var p = Project(local, model:true);
        Assert.Equal("images/0001.png",p.Token.Image);
        Assert.Equal("models/0001.glb",Document(p.Token)["animation_url"]!.GetValue<string>());
        Assert.Equal("metadata/0001.json",p.Address.TokenUri);
        Assert.Throws<InvalidDataException>(() => Project(local with {ForRelease=true}));
        Assert.Throws<InvalidDataException>(() => Project(Release with {ModelBaseUri=null},model:true));
    }

    [Fact]
    public void Media_entries_must_match_the_final_token_plan()
    {
        var h = Hardware();
        Assert.Throws<InvalidDataException>(() => PublicProjection.Create(Release,1,"C","D",Visual,h,"images/0020.png"));
        Assert.Throws<InvalidDataException>(() => PublicProjection.Create(Release,1,"C","D",Visual,h,"images/0001.png","models/0.glb"));
        Assert.Throws<InvalidDataException>(() => PublicProjection.Create(Release,1,"C","D",Visual,h,"images/0001.png","models/0001.obj"));
        var p = PublicProjection.Create(Release,1,"C","D",Visual,h,"images/0001.png","models/0001.gltf");
        Assert.Equal("https://example.com/models/0001.gltf",Document(p.Token)["animation_url"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("ftp://test.example/path/")]
    [InlineData("https://user:secret@test.example/path/")]
    [InlineData("https://test.example/path/?value=/")]
    [InlineData("https://test.example/x/../y/")]
    [InlineData("https://test.example/x/%2F/y/")]
    [InlineData("https://test.example/x")]
    public void Invalid_uris_refuse_without_echoing_the_input(string value)
    {
        var ex = Assert.Throws<InvalidDataException>(() => Project(Release with {ImageBaseUri=value}));
        Assert.DoesNotContain(value,ex.Message,StringComparison.Ordinal);
    }

    [Fact]
    public void Strict_erc721_and_combined_OpenSea_are_distinct_positive_shapes()
    {
        var strict = Project(Release with {Target=PublicTarget.Erc721},model:true);
        Assert.Equal(new[]{"name","description","image"},Document(strict.Token).Select(x => x.Key));
        Assert.Null(strict.ModelEntry);
        Assert.Equal(strict.Token.ToUtf8(),PublicToken.Read(strict.Token.ToUtf8(),PublicTarget.Erc721).ToUtf8());
        var ext = Project(Release with {Target=PublicTarget.Erc721OpenSea},model:true);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Fixture("opensea.expected.json")), Document(ext.Token)));
        Assert.Throws<JsonException>(()=>PublicToken.Read(ext.Token.ToUtf8(),PublicTarget.Erc721));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {Target=PublicTarget.Erc721, ExternalUrlBase="https://example.com/"}));
    }

    [Theory]
    [InlineData(1, "1")]
    [InlineData(15, "f")]
    [InlineData(16, "10")]
    public void Erc1155_uses_the_template_not_decimal_721_naming(int n, string hex)
    {
        var p = Project(Release with {Target=PublicTarget.Erc1155, Erc1155Properties=true,Erc1155Decimals=0},n:n);
        var file = hex.PadLeft(64,'0') + ".json";
        Assert.Equal("metadata/"+file,p.Address.MetadataEntry);
        Assert.Equal("https://example.com/metadata/"+file,p.Address.TokenUri);
        var json=Document(p.Token);
        Assert.Equal(0,json["decimals"]!.GetValue<int>());
        Assert.Equal(8,json["properties"]!["VRAM (GB)"]!.GetValue<int>());
        Assert.False(json.ContainsKey("attributes"));
        Assert.False(json.ContainsKey("animation_url"));
        Assert.Equal(p.Token.ToUtf8(),PublicToken.Read(p.Token.ToUtf8(),PublicTarget.Erc1155).ToUtf8());
        var basic=Document(Project(Release with {Target=PublicTarget.Erc1155},n:n).Token);
        Assert.False(basic.ContainsKey("properties")); Assert.False(basic.ContainsKey("decimals"));
    }

    [Fact]
    public void Naming_refuses_invalid_numbers_mappings_and_template_mismatches()
    {
        Assert.Throws<InvalidDataException>(()=>Project(n:0));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {Files=new("unknown",1)}));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {Files=new(SetFiles.PaddedWord,2)}));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {Target=PublicTarget.Erc1155, Erc1155FileTemplate="1.json"}));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {Erc1155Decimals=0}));
        Assert.Equal(int.MaxValue,Release.Address(int.MaxValue).TokenId);
    }

    [Fact]
    public void Filtering_and_explicit_numeric_formatting_keep_order_and_report_conversion()
    {
        var names = new HashSet<string> {"VRAM (GB)","Cooler"};
        var profile = Release with {IncludeTraits=names,FormatNumbersWithUnits=true};
        names.Add("Type");
        var p = Project(profile);
        Assert.Equal(new[]{"Cooler","VRAM (GB)"},p.Token.GetTraits().Select(t=>t.Name));
        Assert.Equal("8 GB",p.Token.GetTraits()[1].Value.Text);
        Assert.Equal(new PublicTraitConversion("VRAM (GB)","8","8 GB"),Assert.Single(p.Conversions));
        Assert.Empty(PublicTokenLint.OpenRarity(p.Token,true));
        Assert.Single(PublicTokenLint.OpenRarity(Project().Token,true));
        Assert.Single(PublicTokenLint.OpenRarity(p.Token,false));
    }

    private static ResolvedItemComponents Bound(ComponentField field, MetadataValue? value,
        bool parentIsPublic=true, bool required=true)
    {
        var schema = new ComponentSchema(1,new Dictionary<string,ComponentField>
        {
            ["info"]=new("object") { Public=parentIsPublic,Fields=new Dictionary<string,ComponentField>{{"leaf",field}} },
        });
        return new(new Dictionary<string,ResolvedComponent>
        {
            ["demo:card"]=new(1,Obj(("info", value is null ? Obj() : Obj(("leaf",value))))),
        },new Dictionary<string,ComponentSchema> {["demo:card"]=schema},[new("Detail","/demo:card/info/leaf",required)],null);
    }

    [Fact]
    public void Private_parent_or_leaf_cannot_be_released_or_rescued_by_profile_filter()
    {
        var text=new MetadataValue.Text("PRIVATE_OPTIONAL_BADGE");
        foreach(var item in new[]{Bound(new("string"){Public=true},text,false),Bound(new("string"),text)})
        {
            var ex=Assert.Throws<InvalidDataException>(()=>Project(item:item));
            Assert.DoesNotContain(text.Value,ex.Message,StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(()=>Project(Release with {IncludeTraits=new HashSet<string>()},item));
        }
    }

    [Theory]
    [InlineData("bool")] [InlineData("ref")] [InlineData("list")] [InlineData("object")]
    public void A_mapping_cannot_publish_containers_booleans_or_opaque_references(string type)
    {
        Assert.Throws<InvalidDataException>(()=>Project(item:Bound(new(type){Public=true},new MetadataValue.Text("private"))));
    }

    [Theory]
    [InlineData("rarityPercent", "Display")]
    [InlineData("dropRatePercent", "Display")]
    [InlineData("drawCount", "Display")]
    [InlineData("probabilityPct", "Display")]
    [InlineData("dropRatePercentage", "Display")]
    [InlineData("memoryGB", "Calculated Rarity")]
    [InlineData("memoryGB", "Rarity %")]
    public void Positive_schema_flag_does_not_disclose_common_statistics_aliases(string leaf, string name)
    {
        var field=new ComponentField("int") {Public=true};
        var input=new ResolvedItemComponents(
            new Dictionary<string,ResolvedComponent> { ["pc:test"]=new(1,Obj((leaf,new MetadataValue.Integer(42)))) },
            new Dictionary<string,ComponentSchema> { ["pc:test"]=new(1,new Dictionary<string,ComponentField>{{leaf,field}}) },
            [new(name,"/pc:test/"+leaf)],null);
        Assert.Throws<InvalidDataException>(()=>Project(item:input));
    }

    [Fact]
    public void Safe_website_prefix_does_not_have_to_name_a_directory()
    {
        var p=Project(Release with {ExternalUrlBase="https://collection.example/items/token-"});
        Assert.Equal("https://collection.example/items/token-1",p.Address.ExternalUrl);
        Assert.Equal(p.Address.ExternalUrl,Document(p.Token)["external_url"]!.GetValue<string>());
        Assert.Throws<InvalidDataException>(()=>Project(Release with {ExternalUrlBase="https://collection.example"}));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {ExternalUrlBase="https://user@collection.example/items/token-"}));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {ImageBaseUri="https://collection.example/items/token-"}));
    }

    [Theory]
    [InlineData(PublicTarget.Erc1155,"decimals")]
    [InlineData(PublicTarget.Erc1155,"properties")]
    [InlineData(PublicTarget.OpenSea,"animation_url")]
    [InlineData(PublicTarget.Erc721OpenSea,"external_url")]
    public void Optional_public_wire_members_can_be_absent_but_not_explicit_null(PublicTarget target, string field)
    {
        var bytes=Project(Release with {Target=target}).Token.ToUtf8();
        var obj=JsonNode.Parse(bytes)!.AsObject();
        Assert.False(obj.ContainsKey(field));
        Assert.Equal(bytes,PublicToken.Read(bytes,target).ToUtf8());
        obj.Add(field,null);
        Assert.Throws<JsonException>(()=>PublicToken.Read(Encoding.UTF8.GetBytes(obj.ToJsonString()),target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Malformed_public_utf16_is_rejected_before_preview_and_before_serialization(bool high)
    {
        string bad="private-text"+(high ? (char)0xD800 : (char)0xDC00);
        var good=Project().Token;
        foreach(var mutate in new Func<byte[]>[]{
            ()=>(good with {Name=bad}).ToUtf8(), ()=>(good with {Description=bad}).ToUtf8()})
            Assert.Throws<InvalidDataException>(mutate);
        var h=Hardware();
        Assert.Throws<InvalidDataException>(()=>PublicProjection.Create(Release,1,bad,"D",Visual,h,"images/0001.png"));
        Assert.Throws<InvalidDataException>(()=>PublicProjection.Create(Release,1,"C",bad,Visual,h,"images/0001.png"));
        Assert.Throws<InvalidDataException>(()=>Project(visual:[new(bad,"value")]));
        Assert.Throws<InvalidDataException>(()=>Project(visual:[new("Type",bad)]));
        Assert.Throws<InvalidDataException>(()=>Project(Release with {FormatNumbersWithUnits=true},
            Bound(new("int"){Public=true,Unit=bad},new MetadataValue.Integer(8))));
        Assert.Throws<InvalidDataException>(()=>PublicScalar.FromText(bad));
        var valid=Project(visual:[new("Type","Star "+char.ConvertFromUtf32(0x1F31F))]);
        Assert.Equal(valid.Token.ToUtf8(),PublicToken.Read(valid.Token.ToUtf8(),PublicTarget.OpenSea).ToUtf8());
    }

    [Fact]
    public void Missing_optional_is_omitted_missing_required_refuses_and_zero_is_preserved()
    {
        var field=new ComponentField("decimal"){Public=true};
        Assert.Equal(Visual.Length,Project(item:Bound(field,null,required:false)).Token.GetTraits().Count);
        Assert.Throws<InvalidDataException>(()=>Project(item:Bound(field,null)));
        Assert.Equal(0m,Project(item:Bound(field,new MetadataValue.Integer(0))).Token.GetTraits()[^1].Value.Number);
    }

    [Fact]
    public void Explicit_type_and_bounds_checked_before_publication()
    {
        Assert.Throws<InvalidDataException>(()=>Project(item:Bound(new("int"){Public=true},new MetadataValue.Text("8"))));
        Assert.Throws<InvalidDataException>(()=>Project(item:Bound(new("int"){Public=true,Max=1},new MetadataValue.Integer(8))));
        Assert.Throws<JsonException>(()=>Project(item:Bound(new("int"){Public=true},new MetadataValue.Integer(long.MaxValue))));
        Assert.Throws<JsonException>(()=>Project(item:Bound(new("decimal"){Public=true},new MetadataValue.Number(0.123456789012345678901m))));
        Assert.Equal("9223372036854775807",Project(Release with {FormatNumbersWithUnits=true},
            Bound(new("int"){Public=true},new MetadataValue.Integer(long.MaxValue))).Token.GetTraits()[^1].Value.Text);
    }

    [Fact]
    public void Actual_visual_rows_remain_strings_and_collisions_refuse_even_when_filtered()
    {
        Assert.Equal("8",Project(visual:[new("Type","8")]).Token.GetTraits()[0].Value.Text);
        Assert.Throws<InvalidDataException>(()=>Project(Release with {IncludeTraits=new HashSet<string>()},visual:[new("tier","visual")]));
    }

    [Theory]
    [InlineData("true")] [InlineData("null")] [InlineData("{}")] [InlineData("[]")] [InlineData("1e9999")]
    public void Public_reader_refuses_non_scalar_or_lossy_trait_values(string value)
    {
        var json="""{"name":"x","description":"d","image":"images/0001.png","attributes":[{"trait_type":"A","value":SCALAR}]}""";
        Assert.Throws<JsonException>(()=>PublicToken.Read(Encoding.UTF8.GetBytes(json.Replace("SCALAR",value,StringComparison.Ordinal)),PublicTarget.OpenSea));
    }

    [Fact]
    public void Strict_public_reader_rejects_native_fields_and_duplicate_keys_in_either_order()
    {
        var original=Project().Token.ToUtf8();
        var augmented=JsonNode.Parse(original)!.AsObject(); augmented["dropRates"]="private";
        Assert.Throws<JsonException>(()=>PublicToken.Read(Encoding.UTF8.GetBytes(augmented.ToJsonString()),PublicTarget.OpenSea));
        foreach(var d in new[]{"""{"name":"a","name":"b","description":"d","image":"images/0001.png"}""",
            """{"description":"d","image":"images/0001.png","name":"b","name":"a"}"""})
            Assert.Throws<JsonException>(()=>PublicToken.Read(Encoding.UTF8.GetBytes(d),PublicTarget.Erc721));
    }

    [Fact]
    public void Deterministic_projection_preserves_string_escaping_and_decimal_types_across_locales()
    {
        var saved=CultureInfo.CurrentCulture;
        try
        {
            var field=new ComponentField("decimal"){Public=true};
            var item=Bound(field,new MetadataValue.Number(4.50m));
            CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("fr-FR");
            var a=Project(item:item,visual:[new("Type","Quote \" and slash \\")]).Token.ToUtf8();
            CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("tr-TR");
            var b=Project(item:item,visual:[new("Type","Quote \" and slash \\")]).Token.ToUtf8();
            Assert.Equal(a,b);
            var t=PublicToken.Read(a,PublicTarget.OpenSea);
            Assert.Equal(4.5m,t.GetTraits()[^1].Value.Number); Assert.Equal("Quote \" and slash \\",t.GetTraits()[0].Value.Text);
        }
        finally { CultureInfo.CurrentCulture=saved; }
    }
}
