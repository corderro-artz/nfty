using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;

using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Ticket;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

public sealed class RichAuthenticatedArchiveTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    public void Dispose() => temp.Delete(true);
    private string PathTo(string name) => Path.Combine(temp.FullName, name);
    private static ItemMetadataBlock Block(string json) => JsonSerializer.Deserialize<ItemMetadataBlock>(json,Json.Options)!;
    private static readonly ItemMetadataBlock Root = Block("""
        {"format":1,"schemas":{"test:part":{"version":1,"fields":{"privateNote":{"type":"string"}}}}}
        """);
    private static readonly ItemMetadataBlock Binding = Block("""{"family":"test:card","revision":1,"requires":["test:part"]}""");
    private const string Canary = "LOCAL_NOT_A_PUBLIC_FIELD";
    private static readonly ItemMetadataBlock Value = Block("""{"values":{"test:part":{"privateNote":"LOCAL_NOT_A_PUBLIC_FIELD"}}}""");
    private static readonly Rgba32 Color = new(20,34,53,255);

    private static LoadedIngredient Ingredient(bool portable = false, ItemMetadataBlock? variant = null)
    {
        var v = new Variant("blue","Blue",1) {ItemMetadata = variant ?? Value};
        return new LoadedIngredient
        {
            Manifest = new IngredientManifest("shell","Shell",LayerKind.Custom,null,[v]) { ItemMetadata = portable ? Root : null },
            VariantImages = new Dictionary<string,Image<Rgba32>> { [v.Id] = new(2,2,Color) }
        };
    }
    private static LoadedRecipe Recipe(bool portable = false, LoadedIngredient? ingredient = null) => new()
    {
        Manifest = new RecipeManifest("card","Card",["shell"],[]) { ItemMetadata = portable ? Binding with { Format=1, Schemas=Root.Schemas } : Binding },
        Ingredients = [ingredient ?? Ingredient()]
    };
    private static LoadedCookBook Book(LoadedRecipe? recipe = null) => new()
    {
        Manifest = new CookBookManifest("book","Source",new(2,2),new("Deck","Example","DECK"),
            new Dictionary<string,double> { ["card"]=1 }) {ItemMetadata=Root},
        Recipes = [recipe ?? Recipe()]
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_rich_archive_retains_its_source_pixels_private_values_and_only_native_access(bool asynchronous)
    {
        string path=PathTo("source.cbk");
        using var authored=Book();
        if (asynchronous) await CookBookArchive.WriteForNativeItemsAsync(path,authored);
        else CookBookArchive.WriteForNativeItems(path,authored);
        byte[] expected=File.ReadAllBytes(path);
        string digest=Convert.ToHexStringLower(SHA256.HashData(expected));
        using var actual=asynchronous ? await CookBookArchive.ReadForNativeItemsAsync(path) : CookBookArchive.ReadForNativeItems(path);
        Assert.Equal(digest,actual.SourceSha256);
        Assert.Equal(Color,actual.Recipes[0].Ingredients[0].VariantImages["blue"][1,1]);
        var req=new ItemSelectionRequest(1,digest,"card",[new("shell","blue")]);
        var result=ItemResolver.Preview(actual,req);
        Assert.True(result.Result is not null,string.Join("; ",result.Diagnostics));
        Assert.Equal(new MetadataValue.Text(Canary),Assert.IsType<MetadataValue.Object>(result.Result.Item.Components["test:part"].Value).Fields["privateNote"]);
        Assert.NotNull(result.Result.Item.Key);
        var menu=MenuProjection.From(actual);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(menu,Json.Options),StringComparison.Ordinal);
        var ticket=Ticketer.TryRoll(Ticketer.Prepare(menu),new SplitMix64Rng(433));
        Assert.NotNull(ticket);
        Assert.NotNull(ItemResolver.ResolveTicket(actual,digest,AssetTicket.Parse(ticket.ToWire())).Result);
        Assert.Contains(ItemResolver.Preview(authored,req).Diagnostics,d=>d.Code=="selection.source");

        if (asynchronous)
        {
            await Assert.ThrowsAsync<InvalidDataException>(()=>CookBookArchive.ReadAsync(path));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>CookBookArchive.WriteAsync(path,actual.Manifest,actual.Recipes));
        }
        else
        {
            Assert.Throws<InvalidDataException>(()=>CookBookArchive.Read(path));
            Assert.Throws<InvalidOperationException>(()=>CookBookArchive.Write(path,actual.Manifest,actual.Recipes));
        }
        Assert.Throws<InvalidOperationException>(()=>Generator.Generate(actual,new GenerateOptions(1,"test")));
        Assert.Equal(expected,File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_rich_bytes_not_a_different_valid_filename_control_pinned_identity(bool asynchronous)
    {
        using var book=Book();
        string original=PathTo("original.cbk"), other=PathTo("other.cbk");
        CookBookArchive.WriteForNativeItems(original,book);
        // Use a genuinely different book, not just a different ZIP timestamp.
        var renamed=new LoadedCookBook {Manifest=book.Manifest with { Name="Other" }, Recipes=book.Recipes};
        CookBookArchive.WriteForNativeItems(other,renamed);
        using var held=File.OpenRead(original);
        using var read=asynchronous ? await CookBookArchive.ReadSnapshotAsync(held,other,default,nativeItems:true)
            : CookBookArchive.ReadSnapshot(held,other,nativeItems:true);
        string correct=CookBookArchive.HashOf(original), wrong=CookBookArchive.HashOf(other);
        Assert.NotEqual(correct,wrong);
        Assert.Equal("Source",read.Manifest.Name);
        var request=new ItemSelectionRequest(1,correct,"card",[new("shell","blue")]);
        Assert.NotNull(ItemResolver.Preview(read,request).Result);
        Assert.Contains(ItemResolver.Preview(read,request with { BookDigest=wrong }).Diagnostics,d=>d.Code=="selection.source");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Portable_recipe_and_ingredient_preserve_real_art_and_enforce_root_versus_embedded_ownership(bool asynchronous)
    {
        using var ingredient=Ingredient(portable:true);
        using var recipe=Recipe(portable:true);
        string ip=PathTo("shell.igt"),rp=PathTo("card.rcp");
        if (asynchronous)
        {
            await IngredientArchive.WriteForNativeItemsAsync(ip,ingredient);
            await RecipeArchive.WriteForNativeItemsAsync(rp,recipe);
        }
        else
        {
            IngredientArchive.WriteForNativeItems(ip,ingredient);
            RecipeArchive.WriteForNativeItems(rp,recipe);
        }
        using var i=asynchronous ? await IngredientArchive.ReadForNativeItemsAsync(ip) : IngredientArchive.ReadForNativeItems(ip);
        using var r=asynchronous ? await RecipeArchive.ReadForNativeItemsAsync(rp) : RecipeArchive.ReadForNativeItems(rp);
        Assert.Equal(Root.Schemas!.Keys,i.Manifest.ItemMetadata!.Schemas!.Keys);
        Assert.Equal(1,r.Manifest.ItemMetadata!.Format);
        Assert.Null(r.Ingredients[0].Manifest.ItemMetadata);
        Assert.Equal(Color,i.VariantImages["blue"][0,1]);
        Assert.Equal(Color,r.Ingredients[0].VariantImages["blue"][1,0]);
        Assert.Equal(new MetadataValue.Text(Canary),
            Assert.IsType<MetadataValue.Object>(i.Manifest.Variants[0].ItemMetadata!.Values!["test:part"]).Fields["privateNote"]);
        Assert.Throws<InvalidDataException>(()=>IngredientArchive.Read(ip));
        Assert.Throws<InvalidDataException>(()=>RecipeArchive.Read(rp));
        await Assert.ThrowsAsync<InvalidDataException>(()=>IngredientArchive.ReadAsync(ip));
        await Assert.ThrowsAsync<InvalidDataException>(()=>RecipeArchive.ReadAsync(rp));
        byte[] before=File.ReadAllBytes(rp);
        // This portable ingredient is valid standalone, not as an embedded declaration with its own registry.
        var invalid=new LoadedRecipe {Manifest=recipe.Manifest, Ingredients=[ingredient]};
        if (asynchronous) await Assert.ThrowsAsync<InvalidDataException>(()=>RecipeArchive.WriteForNativeItemsAsync(rp,invalid));
        else Assert.Throws<InvalidDataException>(()=>RecipeArchive.WriteForNativeItems(rp,invalid));
        Assert.Equal(before,File.ReadAllBytes(rp));
        Assert.Empty(temp.EnumerateFiles("*.tmp"));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_source_applies_the_same_physical_byte_limit_before_processing(bool asynchronous)
    {
        // Small injected limits exercise the real platform OpenBookSource implementation without large files.
        var limits = new ArchiveReadLimits(ExpandedBytes: 128, DirectoryBytes: 64);
        string path = PathTo("source.cbk");
        const int cap = 128 + 2 * 64 + 128 * 1024;
        File.WriteAllBytes(path, new byte[cap]);
        using (var held = await new ArchiveInputBudget(path, limits).OpenBookSource(asynchronous, default))
            Assert.Equal(cap, held.Length);
        using (var writer = File.Open(path, FileMode.Append, FileAccess.Write)) writer.WriteByte(0);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ArchiveInputBudget(path, limits).OpenBookSource(asynchronous, default));
        Assert.Contains("snapshot bytes", ex.Message, StringComparison.Ordinal);
        using var reopened = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(cap + 1, reopened.Length); // no leaked hold after refusal
    }

    [Fact]
    public async Task Encoded_archive_and_decoded_RGBA_share_the_exact_same_tree_budget()
    {
        using var authored = Book();
        string path = PathTo("budget.cbk");
        CookBookArchive.WriteForNativeItems(path, authored);
        static long Total(ZipArchive zip)
        {
            long sum = zip.Entries.Sum(e => e.Length);
            foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".rcp", StringComparison.Ordinal) ||
                         e.Name.EndsWith(".igt", StringComparison.Ordinal)))
            {
                using var stream = entry.Open();
                using var inner = new ZipArchive(stream, ZipArchiveMode.Read);
                sum += Total(inner);
            }
            return sum;
        }
        long expanded;
        using (var zip = ZipFile.OpenRead(path)) expanded = Total(zip);
        const int rgba = 2 * 2 * 4;
        async Task Check(long budget)
        {
            var input = new ArchiveInputBudget(path, new ArchiveReadLimits(ExpandedBytes: budget));
            using var zip = input.OpenFile();
            await ArchivePeek.BindNativeAsync<CookBookManifest>(zip, input, default);
        }
        await Check(expanded + rgba);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => Check(expanded + rgba - 1));
        Assert.Contains("native RGBA", ex.Message, StringComparison.Ordinal);
        TestContext.Current.TestOutputHelper!.WriteLine($"Native fixture: {expanded} expanded ZIP bytes, {rgba} RGBA bytes; exact bound passes, one byte below refuses.");
    }

    [Fact]
    public void Native_dimension_ceiling_is_checked_without_allocating_the_declared_image()
    {
        var scope = new ArchiveInputBudget("dimensions");
        int max = checked((int)Dimensions.MaxPixels);
        scope.ChargeNativePixels(max, 1);
        Assert.Throws<InvalidDataException>(() => scope.ChargeNativePixels(max + 1, 1));
        Assert.Throws<InvalidDataException>(() => scope.ChargeNativePixels(0, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_depth_encoding_failure_rolls_back_the_staged_archive(bool asynchronous)
    {
        using var authored = Book();
        var recipe = authored.Recipes[0];
        var ing = recipe.Ingredients[0];
        var broken = new LoadedIngredient { Manifest = ing.Manifest, VariantImages = ing.VariantImages,
            Depths = new Dictionary<string,DepthMap> { ["blue"] = DepthMap.Flat(1,1) } };
        var invalid = new LoadedCookBook { Manifest = authored.Manifest, Recipes = [new LoadedRecipe
            { Manifest = recipe.Manifest, Ingredients = [broken] }] };
        string path = PathTo("previous.cbk");
        CookBookArchive.WriteForNativeItems(path, authored);
        byte[] original = File.ReadAllBytes(path);
        if (asynchronous) await Assert.ThrowsAsync<ArgumentException>(() => CookBookArchive.WriteForNativeItemsAsync(path, invalid));
        else Assert.Throws<ArgumentException>(() => CookBookArchive.WriteForNativeItems(path, invalid));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(temp.EnumerateFiles("*.tmp"));
        using var restored = CookBookArchive.ReadForNativeItems(path);
        Assert.Equal(Color, restored.Recipes[0].Ingredients[0].VariantImages["blue"][0,0]);
    }

    private static byte[] Zip<T>(T manifest,params (string Path,byte[] Data)[] entries)
    {
        using var buffer=new MemoryStream();
        using (var zip=new ZipArchive(buffer,ZipArchiveMode.Create,true))
        {
            using(var entry=zip.CreateEntry("manifest.json").Open()) JsonSerializer.Serialize(entry,manifest,Json.Options);
            foreach(var (name,bytes) in entries) { using var entry=zip.CreateEntry(name).Open(); entry.Write(bytes); }
        }
        return buffer.ToArray();
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task All_semantics_bind_before_any_decoding_or_writing_and_diagnostics_do_not_echo_private_values(bool asynchronous)
    {
        var bad = Block("""{"values":{"other:undeclared":{"privateNote":"LOCAL_NOT_A_PUBLIC_FIELD"}}}""");
        using var authored=Book(Recipe(ingredient:Ingredient(variant:bad)));
        var recipe=authored.Recipes[0];
        string path=PathTo("bad.cbk");
        byte[] invalid=Zip(authored.Manifest,("recipes/card.rcp",Zip(recipe.Manifest,
            ("ingredients/shell.igt",Zip(recipe.Ingredients[0].Manifest,("variants/blue.png",new byte[]{1,2,3}))))));
        File.WriteAllBytes(path,invalid);
        var ex=asynchronous ? await Assert.ThrowsAsync<InvalidDataException>(()=>CookBookArchive.ReadForNativeItemsAsync(path))
            : Assert.Throws<InvalidDataException>(()=>CookBookArchive.ReadForNativeItems(path));
        Assert.Contains("schema.unresolved",ex.Message,StringComparison.Ordinal);
        Assert.DoesNotContain(Canary,ex.Message,StringComparison.Ordinal);
        var malformed=asynchronous ? await Assert.ThrowsAsync<InvalidDataException>(()=>CookBookArchive.WriteForNativeItemsAsync(path,authored))
            : Assert.Throws<InvalidDataException>(()=>CookBookArchive.WriteForNativeItems(path,authored));
        Assert.Contains("schema.unresolved",malformed.Message,StringComparison.Ordinal);
        Assert.Equal(invalid,File.ReadAllBytes(path));
        Assert.Empty(temp.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public async Task Wrong_named_member_and_cancelled_native_operation_never_replace_a_destination()
    {
        using var authored=Book();
        string path=PathTo("input.cbk");
        byte[] bytes=Zip(authored.Manifest,("recipes/impostor.rcp",Zip(authored.Recipes[0].Manifest,
            ("ingredients/shell.igt",Zip(authored.Recipes[0].Ingredients[0].Manifest)))));
        File.WriteAllBytes(path,bytes);
        var e=await Assert.ThrowsAsync<InvalidDataException>(()=>CookBookArchive.ReadForNativeItemsAsync(path));
        Assert.Contains("member name",e.Message,StringComparison.Ordinal);
        var cancelled=new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>CookBookArchive.WriteForNativeItemsAsync(path,authored,cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>CookBookArchive.ReadForNativeItemsAsync(path,cancelled));
        Assert.Equal(bytes,File.ReadAllBytes(path));
        Assert.Empty(temp.EnumerateFiles("*.tmp"));
    }
}
