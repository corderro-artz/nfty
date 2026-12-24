using System.CommandLine;
using System.Text;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Model;

namespace Nfty.Cli.Tests;

public sealed class RichLooseManifestTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    public void Dispose() => temp.Delete(true);

    private string Save(RecipeManifest manifest, bool bom = false)
    {
        var path = Path.Combine(temp.FullName, "input.json");
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, Json.Options), new UTF8Encoding(bom));
        return path;
    }

    [Fact]
    public void Loose_manifest_accepts_plain_v4_and_enforces_its_actual_utf8_budget()
    {
        var path = Save(new RecipeManifest("r", "Café", [], []), bom: true);
        Assert.Equal("Café", ManifestFile.Read<RecipeManifest>(path).Name);
        long length = new FileInfo(path).Length;
        Assert.Equal("r", ArchiveIo.ReadLoose<RecipeManifest>(path, limits: new(ManifestBytes: length)).Id);
        var error = Assert.Throws<InvalidDataException>(() =>
            ArchiveIo.ReadLoose<RecipeManifest>(path, limits: new(ManifestBytes: length - 1)));
        Assert.Contains(path, error.Message);
        Assert.Contains("manifest bytes", error.Message);
        Assert.Throws<OperationCanceledException>(() => ArchiveIo.ReadLoose<RecipeManifest>(path, ct: new(true)));
    }

    [Fact]
    public void Legacy_unaware_manifest_consumer_still_refuses_supported_rich_grammar()
    {
        var path = Save(new RecipeManifest("r", "R", [], []) { ItemMetadata = new() { Format = 1 } });
        var error = Assert.Throws<InvalidDataException>(() => ManifestFile.Read<RecipeManifest>(path));
        Assert.Contains(path, error.Message);
        Assert.Contains("unavailable", error.Message);
    }

    [Theory]
    [InlineData(0, "requires 1; found 0")]
    [InlineData(2, "requires 1; found 2")]
    public void Executable_command_uses_shared_gate_before_loading_parts_or_creating_output(int format, string reason)
    {
        var path = Save(new RecipeManifest("r", "R", [], []) { ItemMetadata = new() { Format = format } });
        byte[] unchanged = File.ReadAllBytes(path);
        var output = Path.Combine(temp.FullName, "new.rcp");
        var error = Assert.Throws<InvalidDataException>(() => CommandFactory.Build()
            .Parse(["new", "recipe", output, "--manifest", path, "--ingredients", temp.FullName])
            .Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false }));
        Assert.Contains(path, error.Message);
        Assert.Contains(reason, error.Message);
        Assert.Equal(unchanged, File.ReadAllBytes(path));
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData("""{"schemaVersion":5,"displayName":"New name"}""")]
    [InlineData("""{"displayName":"New name","schemaVersion":5}""")]
    public void Loose_reader_refuses_future_schema_before_binding_current_fields(string json)
    {
        var path = Path.Combine(temp.FullName, "future.json");
        File.WriteAllText(path, json);
        var error = Assert.Throws<UnsupportedSchemaVersionException>(() => ManifestFile.Read<RecipeManifest>(path));
        Assert.Equal(5, error.Found); Assert.Equal(4, error.Supported); Assert.Contains(path, error.Message);
    }

    [Theory]
    [InlineData("""{"schemaVersion":4,"itemMetadata":{"labels":[],"format":2}}""", "found 2")]
    [InlineData("""{"schemaVersion":4,"itemMetadata":{"format":1,"format":1}}""", "Duplicate")]
    [InlineData("""{"schemaVersion":4,"schemaVersion":5}""", "Duplicate")]
    [InlineData("""{"displayName":"No schema"}""", "schemaVersion")]
    public void Loose_reader_names_ambiguous_or_missing_discriminators_before_binding(string json, string reason)
    {
        var path = Path.Combine(temp.FullName, "in.json");
        File.WriteAllText(path, json);
        var error = Assert.Throws<InvalidDataException>(() => ManifestFile.Read<RecipeManifest>(path));
        Assert.Contains(reason, error.Message); Assert.Contains(path, error.Message);
    }

    [Fact]
    public void Duplicate_or_unknown_rich_fields_are_refused_using_the_loose_source_name()
    {
        var path = Save(new RecipeManifest("r", "R", [], []));
        string plain = File.ReadAllText(path);
        foreach (string fields in new[] { "\"format\":1,\"format\":1", "\"format\":1,\"extra\":true" })
        {
            File.WriteAllText(path, plain.TrimEnd()[..^1] + ",\"itemMetadata\":{" + fields + "}}");
            var error = Assert.Throws<InvalidDataException>(() => ArchiveIo.ReadLoose<RecipeManifest>(path, true));
            Assert.Contains(path, error.Message);
        }
    }
}
