using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Cli.Tests;

internal static class CurrentCliFixture
{
    internal static string RepoFile(params string[] relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "nfty.sln"))) return Path.Combine([dir.FullName, ..relative]);
        throw new DirectoryNotFoundException("Cannot find the source fixtures.");
    }

    internal static void Cook(string root, string destination)
    {
        string file = Path.Combine(root, "audit.cbk");
        using var part = new LoadedIngredient
        {
            Manifest = new("art", "Background", LayerKind.Custom, null, [new("blue", "Blue", 1)]),
            VariantImages = new Dictionary<string, Image<Rgba32>> { ["blue"] = new(2, 2, new Rgba32(30,60,90,255)) }
        };
        var recipe = new LoadedRecipe { Manifest = new("cat", "Cat", ["art"], []), Ingredients = [part] };
        CookBookArchive.Write(file, new("audit", "Audit", new(2,2), new("Audit","d","A"), new Dictionary<string,double>{["cat"]=1}), [recipe]);
        SetWriter.CookCurrent(file, new(1, "audit-seed"), destination);
    }

    internal static (int Code, string Out, string Err) Invoke(params string[] arguments)
    {
        var stdout = Console.Out; var stderr = Console.Error;
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var errors = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            Console.SetOut(output); Console.SetError(errors);
            var parsed = CommandFactory.Build().Parse(arguments);
            Assert.Empty(parsed.Errors);
            int code = parsed.Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
            return (code, output.ToString(), errors.ToString());
        }
        finally { Console.SetOut(stdout); Console.SetError(stderr); }
    }

    internal static string Approve(string source, string dest, out string warnings, params string[] settings)
    {
        string[] args = ["export",source,"--out",dest,..settings];
        var review = Invoke([..args, "--dry-run"]);
        Assert.Equal(0, review.Code);
        Assert.False(Path.Exists(dest));
        using var doc = JsonDocument.Parse(review.Out);
        string receipt = doc.RootElement.GetProperty("disclosureDigest").GetString()!;
        var actual = Invoke([..args, "--approve",receipt]);
        Assert.Equal(0, actual.Code); Assert.True(Path.Exists(dest));
        warnings = actual.Err;
        return dest;
    }
}
