using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Community;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.Core.Tests.Community;

public class ShareCheckSetTests : IDisposable
{
    private const string Pass = "correct-horse-battery-staple";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("nfty-shareset-");

    public void Dispose() => _dir.Delete(recursive: true);

    private string Fresh(string leaf = "") => Path.Combine(_dir.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName, leaf);

    /// <summary>Custom layers of solid fills: <paramref name="layers"/> layers of <paramref name="variants"/> variants.</summary>
    private static LoadedCookBook Book(int side = 4, int layers = 1, int variants = 8)
    {
        var ingredients = new List<LoadedIngredient>();
        for (int l = 0; l < layers; l++)
        {
            var ids = Enumerable.Range(0, variants).Select(v => $"v{v}").ToList();
            ingredients.Add(new LoadedIngredient
            {
                Manifest = new IngredientManifest($"l{l}", $"Layer {l}", LayerKind.Custom, null,
                    ids.Select(v => new Variant(v, v.ToUpperInvariant(), 1)).ToList()),
                VariantImages = ids.Select((v, i) => (v, i)).ToDictionary(t => t.v,
                    t => new Image<Rgba32>(side, side, new Rgba32((byte)(t.i * 20), (byte)l, 3, 255))),
            });
        }
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Chest Demo", new Dimensions(side, side),
                new Collection("Chest Demo", "d", "CHST"),
                new Dictionary<string, double> { ["chest"] = 100 }),
            Recipes =
            [
                new LoadedRecipe
                {
                    Manifest = new RecipeManifest("chest", "Chest", ingredients.Select(i => i.Manifest.Id).ToList(),
                        Array.Empty<IncompatibilityRule>()),
                    Ingredients = ingredients,
                },
            ],
        };
    }

    private string Historical()=>CurrentSetFixture.ExtractPreCutoverCommunity(Path.Combine(Fresh(),"VaporPets"));
    private static string ActualBook=>Wave3SliceHarness.RepoFile("tests","fixtures","v4","VaporPets.cbk");
    private string Packed()=>Export(Historical(),new ExportOptions());

    private static void ReplacePictures(string zip,int side)
    {
        using var resized=new Image<Rgba32>(side,side,new Rgba32(12,32,64,255));
        using var bytes=new MemoryStream(); resized.SaveAsPng(bytes);
        for(int n=1;n<=3;n++) Replace(zip,"images/"+SetLayout.Stem(n)+".png",bytes.ToArray());
    }

    private string Export(string setDir, ExportOptions options, string? cookBook = null, string? pass = null) =>
        SetExporter.Export(setDir, Fresh(), options, cookBook, pass).Path;

    private static void Replace(string zipPath, string entry, byte[] bytes)
    {
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Update);
        zip.GetEntry(entry)!.Delete();
        using var s = zip.CreateEntry(entry).Open();
        s.Write(bytes);
    }

    private static byte[] Read(string zipPath, string entry)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        using var s = zip.GetEntry(entry)!.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public async Task A_tiny_cooked_set_passes_with_its_facts()
    {
        string path = Packed();
        var facts = await ShareCheck.CheckAsync(path);

        Assert.Empty(facts.Problems);
        Assert.Equal(3, facts.Assets);
        Assert.Equal([new CommunityCanvas(8, 8)], facts.Canvases);
        Assert.False(facts.Models);
        Assert.False(facts.IncludesCookBook);
        Assert.Equal(Wave3SliceHarness.Digest(ActualBook), facts.CookbookSha256);
        Assert.Equal("VaporPets", facts.Collection);
        Assert.Equal(Hex(File.ReadAllBytes(path)), facts.FileSha256);

        using var set = SetReader.Read(path);
        string expected = Hex(Encoding.UTF8.GetBytes(string.Join('\n', set.Items.OrderBy(i => i.Number).Select(i => i.Dna))));
        Assert.Equal(expected, facts.Fingerprint);
        Assert.Matches("^[0-9a-f]{64}$", facts.Fingerprint);
    }

    [Fact]
    public async Task A_sealed_payload_renamed_set_is_refused()
    {
        string dir=Historical();
        string tin = Export(dir, ExportOptions.For(ExportPreset.SealedCritique), pass: Pass);
        string renamed = Path.Combine(Fresh(), "looks-innocent.set");
        File.Copy(tin, renamed);

        Assert.Equal([ShareRules.Sealed], (await ShareCheck.CheckAsync(renamed)).Problems);
        Assert.Equal([ShareRules.Sealed], (await ShareCheck.CheckAsync(tin)).Problems);
    }

    [Fact]
    public async Task A_tin_that_is_not_even_a_zip_is_still_called_sealed()
    {
        string path = Path.Combine(Fresh(), "x.tin");
        File.WriteAllText(path, "not a zip");
        Assert.Equal([ShareRules.Sealed], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task A_missing_file_is_not_a_set()
    {
        var facts = await ShareCheck.CheckAsync(Path.Combine(Fresh(), "nope.set"));
        Assert.Equal([ShareRules.NotASet], facts.Problems);
    }

    [Fact]
    public async Task A_513_canvas_is_refused()
    {
        string path=Packed(); ReplacePictures(path,513);
        Assert.Equal([ShareRules.CanvasTooLarge(513, 513)], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task A_512_canvas_passes()
    {
        string path=Packed(); ReplacePictures(path,512);
        var facts = await ShareCheck.CheckAsync(path);
        Assert.Empty(facts.Problems);
        Assert.Equal([new CommunityCanvas(512, 512)], facts.Canvases);
    }

    [Fact]
    public async Task A_1001_asset_set_is_refused()
    {
        // Amplify only this fixed captured protocol input; there is no working writer here.
        string path=Packed();
        var header=JsonNode.Parse(Read(path,"set.json"))!.AsObject(); header["count"]=1001;
        Replace(path,"set.json",Encoding.UTF8.GetBytes(header.ToJsonString()));
        byte[] image=Read(path,"images/0001.png"),meta=Read(path,"metadata/0001.json");
        var row=JsonNode.Parse(Read(path,"nfty/0001.json"))!.AsObject();
        using(var archive=ZipFile.Open(path,ZipArchiveMode.Update))
            for(int n=4;n<=1001;n++)
            {
                row["setNumber"]=n; string stem=SetLayout.Stem(n);
                Add("images/"+stem+".png",image); Add("metadata/"+stem+".json",meta); Add("nfty/"+stem+".json",Encoding.UTF8.GetBytes(row.ToJsonString()));
                void Add(string name,byte[] bytes){using var sink=archive.CreateEntry(name).Open();sink.Write(bytes);}
            }
        Assert.Equal([ShareRules.TooManyAssets(1001)], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task A_renamed_marketplace_export_is_refused()
    {
        string path = Export(Historical(), new ExportOptions { TokenNaming = TokenNaming.TokenId });
        Assert.Equal([ShareRules.RenamedExport], (await ShareCheck.CheckAsync(path)).Problems);
    }

    private string BookFile(string name, int variants)
    {
        string path = Path.Combine(Fresh(), name + ".cbk");
        using var b = Book(variants: variants);
        CookBookArchive.Write(path, b.Manifest, b.Recipes);
        return path;
    }

    [Fact]
    public async Task A_foreign_cbk_is_refused()
    {
        string own = ActualBook;
        string other = BookFile("other", 7);
        string dir=Historical();

        string path = Export(dir, new ExportOptions { IncludeCookBook = true }, other);
        Assert.Equal([ShareRules.ForeignBook], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task A_cbk_beside_a_set_that_recorded_no_book_is_refused()
    {
        string other = BookFile("other", 7);
        string dir=Historical(); string header=Path.Combine(dir,"set.json");
        var doc=JsonNode.Parse(File.ReadAllText(header))!.AsObject(); doc["cookbookSha256"]=null; File.WriteAllText(header,doc.ToJsonString());
        string path=Export(dir,new ExportOptions { IncludeCookBook=true },other);
        Assert.Equal([ShareRules.ForeignBook], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task The_sets_own_cbk_is_allowed()
    {
        string own = ActualBook;
        using var loaded = CookBookArchive.Read(own);
        string path = Export(Historical(), new ExportOptions { IncludeCookBook = true }, own);

        var facts = await ShareCheck.CheckAsync(path);
        Assert.Empty(facts.Problems);
        Assert.True(facts.IncludesCookBook);
        Assert.Equal(loaded.SourceSha256, facts.CookbookSha256);
    }

    [Fact]
    public async Task A_damaged_image_is_named()
    {
        string path = Packed();
        Replace(path, "images/0002.png", [1, 2, 3, 4, 5]);

        var facts = await ShareCheck.CheckAsync(path);
        Assert.Equal([ShareRules.ImageUnreadable("0002.png")], facts.Problems);
    }

    [Fact]
    public async Task An_image_of_another_size_is_named()
    {
        string path = Packed();
        using var odd = new Image<Rgba32>(5, 4, new Rgba32(1, 2, 3, 255));
        using var ms = new MemoryStream();
        odd.SaveAsPng(ms);
        Replace(path, "images/0003.png", ms.ToArray());

        Assert.Equal([ShareRules.ImageWrongSize("0003.png")], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task Count_in_set_json_must_match_images()
    {
        string path = Packed();
        var json = JsonNode.Parse(Read(path, "set.json"))!.AsObject();
        json["count"] = 4;
        Replace(path, "set.json", Encoding.UTF8.GetBytes(json.ToJsonString()));

        Assert.Equal([ShareRules.CountMismatch], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task An_extra_picture_the_metadata_does_not_know_is_a_count_mismatch()
    {
        string path = Packed();
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            using var s = zip.CreateEntry("images/0009.png").Open();
            s.Write([1, 2, 3]);
        }
        Assert.Equal([ShareRules.CountMismatch], (await ShareCheck.CheckAsync(path)).Problems);
    }

    [Fact]
    public async Task An_archive_problem_stops_the_set_checks()
    {
        string path = Packed();
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            using var s = zip.CreateEntry("notes.txt").Open();
            s.Write([1]);
        }
        var facts = await ShareCheck.CheckAsync(path);
        Assert.Equal([ShareRules.UnexpectedFile("notes.txt")], facts.Problems);
    }

    [Fact]
    public async Task Fingerprint_survives_repacking_and_leaving_the_book_out()
    {
        string own = ActualBook;
        string dir=Historical();

        string plain = Export(dir, new ExportOptions { Models = false });
        string full = Export(dir, new ExportOptions { IncludeCookBook = true }, own);

        var a = await ShareCheck.CheckAsync(plain);
        var b = await ShareCheck.CheckAsync(full);
        Assert.Empty(a.Problems);
        Assert.Empty(b.Problems);
        Assert.Equal(a.Fingerprint, b.Fingerprint);
        Assert.NotEqual(a.FileSha256, b.FileSha256);
    }

    [Fact]
    public async Task Fingerprint_changes_when_the_set_is_extended()
    {
        string dir=Historical();
        var after=await ShareCheck.CheckAsync(Export(dir,new ExportOptions()));
        foreach(string member in new[]{"images/0003.png","nfty/0003.json","metadata/0003.json"}) File.Delete(Path.Combine(dir,member));
        string path=Path.Combine(dir,"set.json"); var header=JsonNode.Parse(File.ReadAllText(path))!.AsObject(); header["count"]=2; File.WriteAllText(path,header.ToJsonString());
        var before=await ShareCheck.CheckAsync(Export(dir,new ExportOptions()));
        Assert.Empty(before.Problems); Assert.Equal(2,before.Assets);

        Assert.Empty(after.Problems);
        Assert.Equal(3, after.Assets);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
    }

    [Fact]
    public async Task A_cancelled_check_throws_cancellation_not_a_problem()
    {
        string path = Packed();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ShareCheck.CheckAsync(path, cts.Token));
    }

    [Fact]
    public async Task The_call_returns_before_the_inflate_and_a_cancel_stops_it_midway()
    {
        string path = Packed();
        using var cts = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hooks = new ShareCheck.Hooks
        {
            OnChunk = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); },
        };

        // If the checks ran on this thread the call would sit in the hook for ten seconds and hand
        // back a finished task; running on the pool it returns while the inflate is still blocked.
        var task = ShareCheck.CheckAsync(path, cts.Token, hooks);
        Assert.False(task.IsCompleted);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        cts.Cancel();
        release.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task A_file_that_changes_during_the_check_is_refused()
    {
        string path = Packed();
        var hooks = new ShareCheck.Hooks { AfterChecks = () => File.AppendAllText(path, "x") };
        Assert.Equal([ShareRules.FileChanged], (await ShareCheck.CheckAsync(path, default, hooks)).Problems);
    }

    [Fact]
    public async Task A_file_touched_during_the_check_is_refused()
    {
        string path = Packed();
        var hooks = new ShareCheck.Hooks
        {
            AfterChecks = () => File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5)),
        };
        Assert.Equal([ShareRules.FileChanged], (await ShareCheck.CheckAsync(path, default, hooks)).Problems);
    }

    [Fact]
    public async Task A_file_swapped_between_the_archive_check_and_the_hash_is_refused()
    {
        string path = Packed();
        var hooks = new ShareCheck.Hooks { AfterArchiveCheck = () => File.AppendAllText(path, "x") };
        Assert.Equal([ShareRules.FileChanged], (await ShareCheck.CheckAsync(path, default, hooks)).Problems);
    }
}
