using System.IO.Compression;
using Nfty.Core.Formats;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Tests;

/// <summary>The no-decode size probe of a loose ingredient: every variant's PNG header, nothing else.</summary>
public class IngredientSizesPeekTests
{
    private static string WriteIgt(string dir, int w, int h, int variants)
    {
        var images = new Dictionary<string, Image<Rgba32>>(StringComparer.Ordinal);
        var vs = new List<Variant>();
        for (int i = 1; i <= variants; i++)
        {
            images[$"v{i}"] = new Image<Rgba32>(w, h, new Rgba32(1, 2, 3, 255));
            vs.Add(new Variant($"v{i}", $"V{i}", 1));
        }
        var path = Path.Combine(dir, "x.igt");
        IngredientArchive.Write(path, new IngredientManifest("x", "X", LayerKind.Custom, null, vs),
            images, new Dictionary<string, DepthMap>());
        foreach (var i in images.Values) i.Dispose();
        return path;
    }

    [Fact]
    public void One_size_when_every_variant_agrees()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try { Assert.Equal(new[] { new Dimensions(6, 4) }, ArchivePeek.IngredientSizes(WriteIgt(dir, 6, 4, 2))); }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void No_variants_is_no_sizes()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try { Assert.Empty(ArchivePeek.IngredientSizes(WriteIgt(dir, 6, 4, 0))!); }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Variants_that_disagree_report_every_size_in_manifest_order()
    {
        // The first variant fits a 6x4 canvas, the second does not: a first-variant probe would
        // call the part 6x4. Every header is read, so the disagreement is reported.
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var a = new Image<Rgba32>(6, 4);
            using var b = new Image<Rgba32>(8, 8);
            using var c = new Image<Rgba32>(6, 4);
            var path = Path.Combine(dir, "m.igt");
            IngredientArchive.Write(path, new IngredientManifest("m", "M", LayerKind.Custom, null,
                    new[] { new Variant("a", "A", 1), new Variant("b", "B", 1), new Variant("c", "C", 1) }),
                new Dictionary<string, Image<Rgba32>> { ["a"] = a, ["b"] = b, ["c"] = c },
                new Dictionary<string, DepthMap>());
            Assert.Equal(new[] { new Dimensions(6, 4), new Dimensions(8, 8) }, ArchivePeek.IngredientSizes(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_damaged_later_variant_is_null()
    {
        // A size the probe cannot vouch for is not reported, whichever variant is damaged.
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = WriteIgt(dir, 6, 4, 3);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                zip.GetEntry("variants/v3.png")!.Delete();
                using var w = zip.CreateEntry("variants/v3.png").Open();
                w.Write(new byte[] { 1, 2, 3 });
            }
            Assert.Null(ArchivePeek.IngredientSizes(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_damaged_png_is_null()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = WriteIgt(dir, 6, 4, 1);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                zip.GetEntry("variants/v1.png")!.Delete();
                using var w = zip.CreateEntry("variants/v1.png").Open();
                w.Write(new byte[] { 1, 2, 3 });
            }
            Assert.Null(ArchivePeek.IngredientSizes(path));
            Assert.Null(ArchivePeek.IngredientSizes(Path.Combine(dir, "missing.igt")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_newer_schema_is_refused_like_every_other_peek()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = WriteIgt(dir, 6, 4, 1);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                var entry = zip.GetEntry("manifest.json")!;
                string json;
                using (var r = new StreamReader(entry.Open())) json = r.ReadToEnd();
                json = json.Replace($"\"schemaVersion\": {Schema.Current}",
                    $"\"schemaVersion\": {Schema.Current + 1}", StringComparison.Ordinal);
                entry.Delete();
                using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
                w.Write(json);
            }
            Assert.Throws<UnsupportedSchemaVersionException>(() => ArchivePeek.IngredientSizes(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_header_reader_rejects_short_and_non_png_input()
    {
        Assert.Null(PngHeader.TryReadSize(new MemoryStream(new byte[30])));
        Assert.Null(PngHeader.TryReadSize(new MemoryStream(new byte[5])));
    }
}
