using System.IO.Compression;
using System.Security.Cryptography;
using Nfty.Core.Publish;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Ticket;

namespace Nfty.Cli.Tests;

public sealed class CurrentCliAcceptanceTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("nfty-current-cli-");
    public void Dispose() => temp.Delete(true);
    private string At(string file) => Path.Combine(temp.FullName,file);
    private static string Book(string name) => CurrentCliFixture.RepoFile("samples","Nfty.ItemReader.Sample","data",name);
    private string JsonFile<T>(string name,T value)
    {
        File.WriteAllBytes(At(name),JsonSerializer.SerializeToUtf8Bytes(value,Json.Options)); return At(name);
    }

    private static JsonElement Run(int expected,params string[] args)
    {
        var result = ProgramTests.Run([..args,"--json"]);
        Assert.True(expected == result.Code, result.Err + result.Out); Assert.Equal("",result.Err);
        using var document = JsonDocument.Parse(result.Out);
        return document.RootElement.Clone();
    }

    [Fact]
    public void Real_process_renders_and_prices_a_verified_ticket_without_disclosing_it_in_a_Menu()
    {
        string book = Book("hardware.cbk"), menu = At("art.mnu");
        Assert.Equal(0,ProgramTests.Run("menu",book,"--out",menu).Code);
        using (var zip = ZipFile.OpenRead(menu))
        using (var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open()))
        {
            string wire = reader.ReadToEnd();
            Assert.DoesNotContain("itemMetadata",wire); Assert.DoesNotContain("pc:gpu",wire);
        }
        string digest = Run(0,"validate",book).GetProperty("bookDigest").GetString()!;
        TicketLayer[] layers = [new("cooler","long",null,null,null,LayerKind.Custom,0,0)];
        var ticket = new AssetTicket(AssetTicket.ComputeDna("gpu",layers),"gpu",layers);
        string pinned = JsonFile("ticket.json",new { format=1, bookDigest=digest, ticket });
        string explicitSelection = JsonFile("selection.json",new ItemSelectionRequest(1,digest,"gpu",[new("cooler","long"),new("badge",null)]));
        var a = Run(0,"preview",book,"--ticket",pinned,"--out",At("a.png"),"--resolved",At("a.json"));
        var b = Run(0,"preview",book,"--selection",explicitSelection,"--out",At("b.png"),"--resolved",At("b.json"));
        Assert.True(JsonElement.DeepEquals(a,b));
        Assert.Equal(File.ReadAllBytes(At("a.json")),File.ReadAllBytes(At("b.json")));
        Assert.Equal(File.ReadAllBytes(At("a.png")),File.ReadAllBytes(At("b.png")));
        double Odds(params string[] flags) => Run(0,["stats",book,"--ticket",pinned,..flags])
            .GetProperty("generation").GetProperty("probability").GetDouble();
        Assert.Equal(1d / 16, Odds("--unlimited"));
        Assert.Equal(1d / 4, Odds("--forced-recipe","--unlimited"));
        string stale = JsonFile("stale.json",new { format=1,bookDigest=new string('0',64),ticket });
        Assert.Equal("selection.source",Run(1,"preview",book,"--ticket",stale,"--out",At("not.png"))
            .GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.False(File.Exists(At("not.png")));
    }

    [Fact]
    public void Real_process_rejects_oversized_edit_without_writing_and_reviews_the_full_token_inventory()
    {
        string book = At("art.cbk"); File.Copy(Book("art.cbk"),book);
        byte[] before = File.ReadAllBytes(book);
        string edits = JsonFile("batch.json",new ItemEditRequest(1,Enumerable.Range(0,1025).Select(_ => new ItemBlockEdit("/",null)).ToArray()));
        var bad = Run(1,"set","metadata",book,"--from",edits);
        Assert.Equal("edit.count",bad.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.Equal(before,File.ReadAllBytes(book));
        string working = At("working"), target = At("public");
        Run(0,"generate",book,"--count","21","--unlimited","--out",working);
        Assert.False(Directory.Exists(Path.Combine(working,"metadata")));
        string[] export = ["export",working,"--folder","--out",target];
        var full = Run(0,[..export,"--dry-run"]);
        Assert.Equal(21,full.GetProperty("count").GetInt32());
        Assert.Equal(10,full.GetProperty("tokens").GetArrayLength());
        Assert.Equal(21,full.GetProperty("entries").EnumerateArray().Count(e=>e.GetProperty("name").GetString()!.StartsWith("metadata/",StringComparison.Ordinal)));
        var last = Run(0,[..export,"--item","21","--dry-run"]);
        Assert.Equal("metadata/0021.json",Assert.Single(last.GetProperty("tokens").EnumerateArray()).GetProperty("name").GetString());
        Run(1,[..export,"--item","21","--approve",full.GetProperty("disclosureDigest").GetString()!]);
        Assert.False(Directory.Exists(target));
    }
    private static string Digest(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
    private static string[] SourceInventory(string dir) => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(f => Path.GetRelativePath(dir, f) + ":" + Digest(f)).ToArray();
    private static string Approval(JsonElement review) => review.GetProperty("disclosureDigest").GetString()!;

    [Fact]
    public void Executable_reviews_art_models_grid_and_stamps_without_touching_native_source()
    {
        string source = At("working"), output = At("art-only");
        Run(0, "generate", Book("art.cbk"), "--count", "3", "--seed", "cli-visuals", "--unlimited",
            "--models", "--model-format", "gltf", "--out", source);
        string[] before = SourceInventory(source);
        string[] args = ["export", source, "--folder", "--out", output, "--art-only", "--token-names", "padded",
            "--sheet", "--sheet-cols", "2", "--watermark", "--watermark-corner", "bottom-left"];
        var review = Run(0, [..args, "--sheet-rows", "2", "--dry-run"]);
        Assert.Equal("artOnly", review.GetProperty("package").GetString());
        var visual = review.GetProperty("visuals");
        Assert.True(visual.GetProperty("numberWatermark").GetBoolean());
        Assert.Equal("bottomLeft", visual.GetProperty("watermarkCorner").GetString());
        Assert.True(visual.GetProperty("spriteSheet").GetBoolean());
        Assert.Equal(2, visual.GetProperty("spriteSheetColumns").GetInt32());
        Assert.Equal(2, visual.GetProperty("spriteSheetRows").GetInt32());
        string[] names = review.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString()!).ToArray();
        Assert.Contains("images/0001.png", names);
        Assert.Contains("models/0001.gltf", names);
        Assert.Contains("models/0001.bin", names);
        Assert.Contains("spritesheet.png", names);
        Assert.All(names, n => Assert.True(n.StartsWith("images/", StringComparison.Ordinal) ||
            n.StartsWith("models/", StringComparison.Ordinal) || n == "spritesheet.png"));
        // An explicit two-row grid and a fitted one have identical bytes, but distinct approvals.
        var automatic = Run(0, [..args, "--dry-run"]);
        Assert.True(JsonElement.DeepEquals(review.GetProperty("entries"), automatic.GetProperty("entries")));
        Assert.NotEqual(Approval(review), Approval(automatic));
        Run(1, [..args, "--approve", Approval(review)]);
        Assert.False(Path.Exists(output));
        Run(0, [..args, "--sheet-rows", "2", "--approve", Approval(review)]);
        foreach (var member in review.GetProperty("entries").EnumerateArray())
        {
            string f = Path.Combine(output, member.GetProperty("name").GetString()!);
            Assert.Equal(member.GetProperty("sha256").GetString(), Digest(f));
            Assert.Equal(member.GetProperty("length").GetInt64(), new FileInfo(f).Length);
        }
        Assert.Equal(2, SheetGrid.Read(Path.Combine(output, "spritesheet.png"))!.Columns);
        Assert.Equal(before, SourceInventory(source));
        var sheetOnly = Run(0, "export", source, "--out", At("just-sheet"), "--preset", "sprite-sheet", "--dry-run");
        Assert.Equal("spritesheet.png", Assert.Single(sheetOnly.GetProperty("entries").EnumerateArray()).GetProperty("name").GetString());
        Run(1, "export", source, "--out", At("private-sheet"), "--preset", "assetpack", "--sheet", "--dry-run");
        Run(1, "export", source, "--out", At("model-stamp"), "--preset", "models-only", "--watermark", "--dry-run");
        Run(1, "export", source, "--out", At("no-transport"), "--watermark", "--upload", "--dry-run");
        Assert.False(Path.Exists(At("no-transport")));
    }

    [Fact]
    public void Executable_reviews_cleartext_seal_note_and_strict_public_profile()
    {
        if (!Seal.IsSupported) return;
        string source = At("working"), output = At("critique.tin"), key = At("test-password.txt");
        Run(0, "generate", Book("hardware.cbk"), "--count", "2", "--seed", "native-event-v1", "--unlimited",
            "--models", "--out", source);
        string[] before = SourceInventory(source);
        const string password = "local test fixture only";
        File.WriteAllText(key, password);
        string[] args = ["export", source, "--out", output, "--seal", "--profile", "erc721",
            "--watermark", "--watermark-corner", "top-right", "--key", "file:" + key];
        var plan = Run(0, [..args, "--note", "  Review the fan.  ", "--dry-run"]);
        Assert.Equal("Review the fan.", plan.GetProperty("visuals").GetProperty("sealNote").GetString());
        Assert.True(plan.GetProperty("visuals").GetProperty("sealNoteIsPublic").GetBoolean());
        Assert.Contains("readable before unlocking: Review the fan.", plan.GetProperty("summary").GetString());
        Assert.DoesNotContain(password, plan.GetRawText());
        Assert.DoesNotContain(key, plan.GetRawText());
        Assert.All(plan.GetProperty("entries").EnumerateArray(), member =>
            Assert.DoesNotContain("nfty/", member.GetProperty("name").GetString()));
        foreach (var token in plan.GetProperty("tokens").EnumerateArray())
        {
            using var record = JsonDocument.Parse(token.GetProperty("json").GetString()!);
            Assert.False(record.RootElement.TryGetProperty("animation_url", out _));
            Assert.DoesNotContain("dropRates", record.RootElement.GetRawText());
            Assert.DoesNotContain("componentDigest", record.RootElement.GetRawText());
        }
        var changed = Run(0, [..args, "--note", "Review the port.", "--dry-run"]);
        Assert.True(JsonElement.DeepEquals(plan.GetProperty("entries"), changed.GetProperty("entries")));
        Assert.NotEqual(Approval(plan), Approval(changed));
        Run(1, [..args, "--note", "Review the port.", "--approve", Approval(plan)]);
        Run(1, [..args, "--note", "Review the fan.", "--sheet", "--approve", Approval(plan)]);
        Assert.False(Path.Exists(output));
        Run(0, [..args, "--note", "Review the fan.", "--approve", Approval(plan)]);
        var header = Run(0, "inspect", output);
        Assert.False(header.GetProperty("verified").GetBoolean());
        Assert.Equal("Review the fan.", header.GetProperty("note").GetString());
        var opened = Run(0, "inspect", output, "--profile", "erc721", "--key", "file:" + key);
        Assert.True(opened.GetProperty("verified").GetBoolean());
        Assert.False(opened.GetProperty("policy").GetProperty("allowExport").GetBoolean());
        Assert.Equal("Review the fan.", opened.GetProperty("note").GetString());
        Run(1, "export", output, "--out", At("extract"), "--folder", "--art-only", "--dry-run");
        Assert.False(Path.Exists(At("extract")));
        Assert.Equal(before, SourceInventory(source));
    }

}
