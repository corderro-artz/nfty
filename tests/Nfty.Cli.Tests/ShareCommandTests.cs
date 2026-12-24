using System.CommandLine;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Community;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Cli.Tests;

/// <summary><c>nfty share check</c>: prints problems or an ok line, exits 1 on any problem, and
/// <c>--json</c> hands the Action the same facts.</summary>
public class ShareCommandTests : IDisposable
{
    private static readonly InvocationConfiguration NonThrowing = new() { EnableDefaultExceptionHandler = false };
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("nfty-sharecli-");

    public void Dispose() => _dir.Delete(recursive: true);

    private string Fresh(string leaf = "") =>
        Path.Combine(_dir.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName, leaf);

    private static (int Code, string Out) Run(params string[] args)
    {
        var orig = Console.Out;
        var o = new StringWriter();
        Console.SetOut(o);
        try { return (CommandFactory.Build().Parse(args).Invoke(NonThrowing), o.ToString()); }
        finally { Console.SetOut(orig); }
    }

    private string Export(ExportOptions options, string? pass = null)
    {
        if (!options.Sealed)
        {
            string copy = Fresh("community.set");
            File.Copy(CurrentCliFixture.RepoFile("tests", "contracts", "community-precutover", "v4-vaporpets-3.set"), copy);
            return copy;
        }
        string root = Fresh("input"); Directory.CreateDirectory(root);
        string current = Path.Combine(root, "current");
        CurrentCliFixture.Cook(root, current);
        string key = Path.Combine(root, "key.txt");
        File.WriteAllText(key, pass!);
        return CurrentCliFixture.Approve(current, Path.Combine(root, "review.tin"), out _, "--seal", "--key", "file:" + key);
    }

    [Fact]
    public void Share_check_passes_a_clean_set()
    {
        string path = Export(new ExportOptions());
        var (code, text) = Run("share", "check", path);
        Assert.Equal(0, code);
        Assert.Equal("ok: 3 assets · 8 x 8" + Environment.NewLine, text);
    }

    [Fact]
    public void Share_check_fails_a_sealed_set_with_exit_1()
    {
        string tin = Export(ExportOptions.For(ExportPreset.SealedCritique), "correct-horse-battery-staple");
        var (code, text) = Run("share", "check", tin);
        Assert.Equal(1, code);
        Assert.Equal(ShareRules.Sealed + Environment.NewLine, text);
    }

    [Fact]
    public void Share_check_json_has_assets_and_canvas()
    {
        string path = Export(new ExportOptions());
        var (code, text) = Run("share", "check", path, "--json");
        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal(3, root.GetProperty("assets").GetInt32());
        var canvas = Assert.Single(root.GetProperty("canvases").EnumerateArray());
        Assert.Equal(8, canvas.GetProperty("width").GetInt32());
        Assert.Equal(8, canvas.GetProperty("height").GetInt32());
        Assert.Equal(0, root.GetProperty("problems").GetArrayLength());
        Assert.Matches("^[0-9a-f]{64}$", root.GetProperty("fingerprint").GetString());
        Assert.Matches("^[0-9a-f]{64}$", root.GetProperty("fileSha256").GetString());
    }

    [Fact]
    public void Share_check_json_keeps_the_exit_code_rule()
    {
        string tin = Export(ExportOptions.For(ExportPreset.SealedCritique), "correct-horse-battery-staple");
        var (code, text) = Run("share", "check", tin, "--json");
        Assert.Equal(1, code);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(1, doc.RootElement.GetProperty("problems").GetArrayLength());
    }
}
