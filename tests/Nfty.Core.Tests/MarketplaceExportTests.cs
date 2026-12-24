using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>
/// The export-only marketplace options: base URI, token naming, collection.json, external and
/// animation links, and an optional set.json. The cooked Set is never changed by any of them.
/// </summary>
public class MarketplaceExportTests:IDisposable
{
    private readonly Wave3SliceHarness h=new();
    public void Dispose()=>h.Dispose();
    private const string Cid = "ipfs://bafyexample/";
    private const string ModelCid = "ipfs://bafymodels/";
    private const string Wallet = "0x1234567890abcdef1234567890ABCDEF12345678";

    [Fact]
    public async Task Native_positive_collection_royalty_requires_valid_recipient_before_review_or_writing()
    {
        using var f=new NativePublishFixture();
        var request=f.R("royalty") with {RoyaltyPercent=2.5,FeeRecipient=null};
        await Assert.ThrowsAsync<InvalidDataException>(()=>SetExporter.PlanCurrentAsync(f.Source,request));
        Assert.False(Directory.Exists(request.Destination));
        foreach(double? royalty in new double?[]{null,0})
            Assert.NotEmpty((await SetExporter.PlanCurrentAsync(f.Source,request with {RoyaltyPercent=royalty})).Entries);
        Assert.NotEmpty((await SetExporter.PlanCurrentAsync(f.Source,request with {FeeRecipient=Wallet})).Entries);
    }

    private static LoadedCookBook Book()
    {
        var ids = new[] { "a", "b", "c", "d", "e", "f", "g", "h" };
        var ing = new LoadedIngredient
        {
            Manifest = new IngredientManifest("bg", "Background", LayerKind.Custom, null,
                ids.Select(v => new Variant(v, v.ToUpperInvariant(), 1)).ToList()),
            VariantImages = ids.ToDictionary(v => v,
                v => new Image<Rgba32>(32, 32, new Rgba32((byte)v[0], 2, 3, 255))),
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Chest Demo", new Dimensions(32, 32),
                new Collection("Chest Demo", "Chests of all kinds", "CHST"),
                new Dictionary<string, double> { ["chest"] = 100 }),
            Recipes = new[]
            {
                new LoadedRecipe
                {
                    Manifest = new RecipeManifest("chest", "Chest", new[] { "bg" },
                        Array.Empty<IncompatibilityRule>()),
                    Ingredients = new[] { ing },
                },
            },
        };
    }

    private string Cook(int count=3,bool models=false)
    {
        using var book=Book(); string dir=h.PathTo(Guid.NewGuid().ToString("N"));
        CurrentSetFixture.Cook(book,new(count,"launch"),dir,models ? (b,_)=>new SetModeler(b,new RiseOptions{Format=ModelFormat.Glb}):null);
        return dir;
    }
    private NativePublishRequest Request(NativePackage package=NativePackage.Marketplace)=>new(package,new(PublicTarget.OpenSea),h.PathTo(Guid.NewGuid().ToString("N")));
    private static string[] Files(string dir)=>Directory.GetFiles(dir,"*",SearchOption.AllDirectories).Select(f=>Path.GetRelativePath(dir,f).Replace('\\','/')).Order(StringComparer.Ordinal).ToArray();
    private static JsonElement Read(string root,string rel){using var doc=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,rel)));return doc.RootElement.Clone();}
    private static string Export(string src,NativePublishRequest req)=>CurrentSetFixture.Commit(CurrentSetFixture.Review(src,req));

    [Fact]
    public void Native_pack_reproduces_every_verified_original_byte_and_omits_only_the_disposable_index()
    {
        string set=Cook(), output=Export(set,Request(NativePackage.AssetPack));
        Assert.Equal(Files(set).Where(f=>f!="set-index.txt"),Files(output));
        foreach(var f in Files(output))Assert.Equal(File.ReadAllBytes(Path.Combine(set,f)),File.ReadAllBytes(Path.Combine(output,f)));
        Assert.True(File.Exists(Path.Combine(output,"set.json"))); Assert.False(Directory.Exists(Path.Combine(output,"metadata")));
    }

    [Theory]
    [InlineData("padded",1,"0001","0001.json")]
    [InlineData("padded",0,"0000","0000.json")]
    [InlineData("token-id",1,"1","1")]
    [InlineData("token-id",0,"0","0")]
    public void Token_naming_shifts_public_names_image_URIs_and_identity_without_moving_native_records(string naming,int at,string stem,string token)
    {
        string set=Cook(); var before=Wave3SliceHarness.Tree(set); var req=Request();
        var profile=req.Profile with{Files=new(naming,at),ImageBaseUri=Cid,ExternalUrlBase="https://chests.example/token/"};
        string output=Export(set,req with{Profile=profile});
        var item=Read(output,"metadata/"+token);
        Assert.Contains("images/"+stem+".png",Files(output)); Assert.Equal(Cid+stem+".png",item.GetProperty("image").GetString());
        Assert.Equal("Chest Demo #"+at,item.GetProperty("name").GetString());
        Assert.Equal("https://chests.example/token/"+at,item.GetProperty("external_url").GetString());
        Assert.False(item.TryGetProperty("animation_url",out _));
        var range=Enumerable.Range(1,3).Select(n=>profile.Address(n).MetadataEntry).Order(StringComparer.Ordinal);
        Assert.Equal(range,Files(output).Where(f=>f.StartsWith("metadata/",StringComparison.Ordinal)));
        using var original=JsonDocument.Parse(CurrentSetFixture.PublicToken(set,1));
        Assert.True(JsonElement.DeepEquals(original.RootElement.GetProperty("attributes"),item.GetProperty("attributes")));
        Assert.DoesNotContain(Files(output),f=>f.StartsWith("nfty/",StringComparison.Ordinal)||f=="set.json");
        Assert.Equal(before,Wave3SliceHarness.Tree(set));
    }

    [Fact]
    public void Local_links_are_relative_but_are_not_advertised_as_a_deployable_release()
    {
        string source=Cook();var req=Request(); var plan=CurrentSetFixture.Review(source,req);
        Assert.Contains(plan.PublicationNotices,n=>n.Contains("Upload images/")&&n.Contains("image base URI"));
        Assert.Contains(plan.PublicationNotices,n=>n.Contains("Padded token"));
        string outDir=CurrentSetFixture.Commit(plan);Assert.Equal("images/0001.png",Read(outDir,"metadata/0001.json").GetProperty("image").GetString());
        var release=Request();
        Assert.Throws<InvalidDataException>(()=>CurrentSetFixture.Review(source,release with{Profile=release.Profile with{ForRelease=true}}));
        var ready=CurrentSetFixture.Review(source,release with{Profile=release.Profile with{ImageBaseUri=Cid,TokenBaseUri="ipfs://tokens/",ForRelease=true,Files=new("token-id",1)}});
        Assert.Empty(ready.PublicationNotices);
        var strict=Request();var erc=CurrentSetFixture.Review(source,strict with{Profile=new(PublicTarget.Erc1155)});
        Assert.DoesNotContain(erc.PublicationNotices,n=>n.Contains("Padded"));
    }

    [Fact]
    public void Art_only_is_an_explicit_first_step_and_carries_no_working_or_marketplace_metadata()
    {
        string source=Cook();var request=Request(NativePackage.ImagesOnly);var plan=CurrentSetFixture.Review(source,request);
        Assert.All(plan.Entries,e=>Assert.StartsWith("images/",e.Name));
        Assert.Equal(3,plan.Entries.Count);Assert.Equal(plan.Entries.Select(e=>e.Name),Files(CurrentSetFixture.Commit(plan)));
        Assert.Empty(plan.PublicationNotices);
    }

    [Fact]
    public void Stamps_the_logical_number_not_the_renamed_token_number()
    {
        string source=Cook();var a=Request();var b=Request();
        string plain=Export(source,a with{NumberWatermark=true});
        string renamed=Export(source,b with{NumberWatermark=true,Profile=b.Profile with{Files=new("token-id",0)}});
        Assert.Equal(File.ReadAllBytes(Path.Combine(plain,"images","0001.png")),File.ReadAllBytes(Path.Combine(renamed,"images","0.png")));
        Assert.NotEqual(Wave3SliceHarness.Digest(Path.Combine(plain,"images","0001.png")),Wave3SliceHarness.Digest(Path.Combine(source,"images","0001.png")));
    }

    [Fact]
    public void Collection_record_lists_real_reviewed_bytes_fields_and_one_explicit_approved_cover()
    {
        string source=Cook();var req=Request();
        req=req with{Profile=req.Profile with{Files=new("token-id",0),ImageBaseUri=Cid},CollectionExternalLink="https://chests.example/",RoyaltyPercent=2.5,FeeRecipient=Wallet,CollectionImageNumber=2};
        var plan=CurrentSetFixture.Review(source,req);var e=Assert.Single(plan.Entries,x=>x.Name=="collection.json");Assert.True(e.Length>0);
        string folder=CurrentSetFixture.Commit(plan); var c=Read(folder,"collection.json");
        Assert.Equal(e.Length,new FileInfo(Path.Combine(folder,"collection.json")).Length);
        Assert.Equal(e.Sha256,Wave3SliceHarness.Digest(Path.Combine(folder,"collection.json")));
        Assert.Equal("Chest Demo",c.GetProperty("name").GetString());Assert.Equal("Chests of all kinds",c.GetProperty("description").GetString());Assert.Equal("CHST",c.GetProperty("symbol").GetString());
        Assert.Equal(Cid+"1.png",c.GetProperty("image").GetString());Assert.Equal("https://chests.example/",c.GetProperty("external_link").GetString());
        Assert.Equal(250,c.GetProperty("seller_fee_basis_points").GetInt32());Assert.Equal(Wallet,c.GetProperty("fee_recipient").GetString());
        Assert.Throws<InvalidDataException>(()=>CurrentSetFixture.Review(source,req with{Destination=h.PathTo("bad-cover"),CollectionImageNumber=99}));
    }

    [Fact]
    public void First_approved_item_is_default_cover_and_unset_royalty_and_links_are_omitted()
    {
        var req=Request();var withImage=req with{Profile=req.Profile with{Files=new("token-id",0),ImageBaseUri=Cid}};
        var c=Read(Export(Cook(),withImage),"collection.json");Assert.Equal(Cid+"0.png",c.GetProperty("image").GetString());
        foreach(var absent in new[]{"external_link","seller_fee_basis_points","fee_recipient"})Assert.False(c.TryGetProperty(absent,out _));
        var local=Read(Export(Cook(),Request()),"collection.json");
        Assert.Equal("images/0001.png",local.GetProperty("image").GetString());
    }

    [Fact]
    public void Animation_links_follow_only_admitted_models_with_an_explicit_release_base()
    {
        string source=Cook(2,true);var req=Request();var profile=req.Profile with{ModelBaseUri=ModelCid,ImageBaseUri=Cid,Files=new("token-id",1)};
        string output=Export(source,req with{Profile=profile});
        for(int n=1;n<=2;n++){
            Assert.True(File.Exists(Path.Combine(output,"models",n+".glb")));
            Assert.True(GltfReader.Read(Path.Combine(output,"models",n+".glb")).Mesh.TriangleCount>0);
            Assert.Equal(ModelCid+n+".glb",Read(output,"metadata/"+n).GetProperty("animation_url").GetString());}
        var local=CurrentSetFixture.Review(source,Request());
        Assert.Contains(local.PublicationNotices,n=>n.Contains("model base URI"));
        Assert.Equal("models/0001.glb",Read(CurrentSetFixture.Commit(local),"metadata/0001.json").GetProperty("animation_url").GetString());
        var release=req with{Destination=h.PathTo("release"),Profile=profile with{ForRelease=true,ModelBaseUri=null,TokenBaseUri="ipfs://tokens/"}};
        Assert.Throws<InvalidDataException>(()=>CurrentSetFixture.Review(source,release));
        var noModels=req with{Destination=h.PathTo("no-models"),IncludeModels=false};
        var absent=CurrentSetFixture.Review(source,noModels);Assert.DoesNotContain(absent.PublicationNotices,n=>n.Contains("model base URI"));
        string excluded=CurrentSetFixture.Commit(absent);Assert.False(Directory.Exists(Path.Combine(excluded,"models")));
        Assert.False(Read(excluded,"metadata/0001.json").TryGetProperty("animation_url",out _));
    }

    [Fact]
    public void Requesting_nonexistent_or_invalid_public_fields_does_not_write_a_destination()
    {
        string source=Cook();var req=Request();
        foreach(var bad in new[]{req with{RoyaltyPercent=150,FeeRecipient=Wallet},req with{FeeRecipient="nope"},req with{CollectionExternalLink="chests.example"},
            req with{Profile=req.Profile with{ExternalUrlBase="ipfs://x/"}},req with{CollectionImageNumber=0},
            req with{Profile=req.Profile with{Files=new("token-id",7)}},req with{RoyaltyPercent=5}})
            Assert.Throws<InvalidDataException>(()=>CurrentSetFixture.Review(source,bad));
        Assert.False(Directory.Exists(req.Destination));
    }

    [Theory]
    [InlineData("bafy/","absolute")]
    [InlineData("ftp://host/","scheme")]
    [InlineData("ipfs://CID","must end with '/'")]
    [InlineData("https://host/dir","must end with '/'")]
    [InlineData("ipfs://CID /","absolute")]
    public void Invalid_directory_URIs_are_refused_on_both_image_and_model_axes_without_echoing_input(string value,string why)
    {
        string source=Cook();var req=Request();
        Assert.Contains(why,MarketplaceRules.BaseUriProblem(value),StringComparison.OrdinalIgnoreCase);
        foreach(var profile in new[]{req.Profile with{ImageBaseUri=value},req.Profile with{ModelBaseUri=value}}){
            var ex=Assert.Throws<InvalidDataException>(()=>CurrentSetFixture.Review(source,req with{Profile=profile}));
            Assert.Contains("base URI",ex.Message);Assert.DoesNotContain(value,ex.Message);}
    }

    [Fact]
    public void Packed_marketplace_delivery_matches_exact_reviewed_names_and_bytes()
    {
        string source=Cook();var req=Request();
        var plan=CurrentSetFixture.Review(source,req with{Packed=true,Profile=req.Profile with{Files=new("token-id",1),ImageBaseUri=Cid}});
        string archive=CurrentSetFixture.Commit(plan);
        using var zip=System.IO.Compression.ZipFile.OpenRead(archive);
        Assert.Equal(plan.Entries.Select(e=>e.Name),zip.Entries.Select(e=>e.FullName));
        foreach(var e in plan.Entries){var entry=zip.GetEntry(e.Name)!;Assert.Equal(e.Length,entry.Length);using var input=entry.Open();Assert.Equal(e.Sha256,Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(input)));}
        using var reader=new StreamReader(zip.GetEntry("metadata/1")!.Open());Assert.Contains(Cid+"1.png",reader.ReadToEnd());
    }
    [Fact]
    public void The_marketplace_preset_is_collection_json_without_a_set_manifest_and_stays_a_starting_point()
    {
        var market = ExportOptions.For(ExportPreset.Marketplace);
        Assert.True(market.IncludeCollectionMetadata);
        Assert.False(market.IncludeSetManifest);
        Assert.False(new ExportOptions().IncludeCollectionMetadata);
        Assert.True(new ExportOptions().IncludeSetManifest);

        var filled = market with
        {
            ImageBaseUri = Cid,
            TokenNaming = TokenNaming.TokenId,
            TokenStart = 0,
            ExternalUrlBase = "https://x.example/",
            ExternalLink = "https://x.example/",
            RoyaltyPercent = 5,
            FeeRecipient = Wallet,
            CollectionImage = "ipfs://x/y.png",
        };
        Assert.Equal(ExportPreset.Marketplace, filled.MatchingPreset());
        Assert.Null((filled with { IncludeSetManifest = true }).MatchingPreset());
    }

    [Theory]
    [InlineData("ipfs://CID/")]
    [InlineData("https://cdn.example/nfts/")]
    [InlineData("http://localhost:8080/")]
    [InlineData("ar://TxId/")]
    [InlineData("")]
    public void Good_base_uris_pass(string value) => Assert.Null(MarketplaceRules.BaseUriProblem(value));

    [Fact]
    public void Royalty_and_recipient_values_are_validated()
    {
        Assert.NotNull(MarketplaceRules.RoyaltyProblem(100.5));
        Assert.NotNull(MarketplaceRules.RoyaltyProblem(-1));
        Assert.NotNull(MarketplaceRules.RoyaltyProblem(2.555));
        Assert.Null(MarketplaceRules.RoyaltyProblem(2.55));
        Assert.Null(MarketplaceRules.RoyaltyProblem(100));
        Assert.Equal(255, MarketplaceRules.BasisPoints(2.55));
        Assert.Equal(1000, MarketplaceRules.BasisPoints(10));

        Assert.NotNull(MarketplaceRules.FeeRecipientProblem("0x123"));
        Assert.NotNull(MarketplaceRules.FeeRecipientProblem("1234567890abcdef1234567890ABCDEF12345678"));
        Assert.Null(MarketplaceRules.FeeRecipientProblem(Wallet));
        Assert.NotNull(MarketplaceRules.TokenStartProblem(2));

        Assert.Null(MarketplaceRules.TryParseRoyalty("2.5", out var pct));
        Assert.Equal(2.5, pct);
        Assert.NotNull(MarketplaceRules.TryParseRoyalty("abc", out _));
        Assert.Null(MarketplaceRules.TryParseRoyalty("", out var none));
        Assert.Null(none);
    }

    [Fact]
    public void Token_words_round_trip_and_unknown_words_are_not_guessed()
    {
        foreach (var n in Enum.GetValues<TokenNaming>())
        {
            Assert.True(TokenNamingTokens.TryParse(TokenNamingTokens.Spell(n), out var back));
            Assert.Equal(n, back);
        }
        Assert.False(TokenNamingTokens.TryParse("Padded", out _));
        Assert.False(TokenNamingTokens.TryParse("id", out _));
    }

}
