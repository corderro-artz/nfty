using System.IO.Compression;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish.Community;

namespace Nfty.Core.Tests;

public sealed class NativeCommunityIsolationTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData("bookDigest", "\"private-book\"")]
    [InlineData("selection", "[]")]
    [InlineData("resources", "[]")]
    [InlineData("hueQuantize", "1")]
    [InlineData("satQuantize", "1")]
    [InlineData("visualTraits", "[]")]
    [InlineData("generatorVersion", "\"private-build\"")]
    public async Task Ordinary_records_cannot_smuggle_individual_native_fields(string field, string value)
    {
        string folder = CurrentSetFixture.ExtractPreCutoverCommunity(root.CreateSubdirectory("source").FullName);
        Assert.Null(ShareRules.SourceRefusal(folder));

        string row = Path.Combine(folder, "nfty", "0001.json");
        var item = JsonNode.Parse(File.ReadAllBytes(row))!.AsObject();
        var owner = field.EndsWith("Quantize", StringComparison.Ordinal) ? item["layers"]![0]!.AsObject() : item;
        owner.Add(field, JsonNode.Parse(value));
        File.WriteAllText(row, item.ToJsonString(Json.Options));
        string packed = Path.Combine(root.FullName, "input.set");
        using (var zip = ZipFile.Open(packed, ZipArchiveMode.Create))
            foreach (string file in SetLayout.FilesIn(folder))
                zip.CreateEntryFromFile(file, Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'));

        Assert.Equal(ShareRules.NotASet, ShareRules.SourceRefusal(folder));
        Assert.Equal(ShareRules.NotASet, ShareRules.SourceRefusal(packed));
        Assert.Equal([ShareRules.NotASet], (await ShareCheck.CheckAsync(packed)).Problems);
    }
}
