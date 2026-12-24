using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using Xunit;

namespace Nfty.App.Tests;

public sealed class Wave5NativeAppParityTests : IDisposable
{
    private const string LongOwner = "/recipes/gpu/ingredients/cooler/variants/long";
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    public void Dispose() => temp.Delete(true);

    private string PathOf(string name) => Path.Combine(temp.FullName, name);

    private string Sample(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string source = Path.Combine(dir.FullName, "samples", "Nfty.ItemReader.Sample", "data", name);
            if (!File.Exists(source)) continue;
            string dest = PathOf(name);
            File.Copy(source, dest);
            return dest;
        }
        throw new FileNotFoundException(name);
    }

    [AvaloniaFact]
    public async Task Exact_preview_follows_the_winning_owner_through_reset_and_undo()
    {
        string path = Sample("hardware.cbk");
        var gpu = NativeItem.Read(Sample("gpu.json"));
        var editor = new ItemMetadataService(path);
        using var vm = new ItemMetadataDialogViewModel(path, editor,
            new CookToExportJourneyTests.PathDialogs(true), new FilePickerService(), new ImageBridge());
        vm.Recipe = gpu.RecipeId;
        foreach (var layer in vm.Layers)
        {
            var chosen = gpu.Selection.Single(s => s.IngredientId == layer.Id);
            layer.Selected = layer.Options.Single(c => c.Id == chosen.VariantId);
        }

        async Task CheckPreview(string winner, string expected)
        {
            await vm.ResolveCommand.ExecuteAsync(null);
            Assert.True(vm.Art is not null, vm.Status);
            Assert.Equal(64, vm.Art.PixelSize.Width);
            Assert.Equal(32, vm.Art.PixelSize.Height);
            var book = editor.Book!;
            var selection = new ItemSelectionRequest(1, book.SourceSha256!, gpu.RecipeId, gpu.Selection);
            var core = ItemResolver.Preview(book, selection, localInspection: true).Result!;
            Assert.Equal(core.Trace.Select(t => (t.Owner, t.Path)), vm.Trace.Select(t => (t.Owner, t.Path)));
            var origin = vm.Trace.Last(t => t.Path == "/pc:gpu/lengthMm");
            Assert.Equal(winner, origin.Owner);
            Assert.Contains(expected, origin.Decision);
            var chance = SelectionOdds.Prepare(PeekedCookBook.Of(book), null).Of(gpu.RecipeId, gpu.Selection);
            Assert.Contains(SelectionOdds.Describe(chance, false), vm.Odds);
            vm.Origin = origin;
            vm.GoToOwnerCommand.Execute(null);
            Assert.Equal(winner, vm.Owner);
        }

        await CheckPreview(LongOwner, "285");
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.True(vm.CanUndo, vm.Status);
        Assert.Null(vm.Art);
        await CheckPreview("/recipes/gpu/ingredients/cooler", "199");
        await vm.UndoCommand.ExecuteAsync(null);
        Assert.False(vm.CanUndo);
        await CheckPreview(LongOwner, "285");
    }

    [Fact]
    public void Service_preserves_the_archive_on_cancellation_invalid_batch_and_stale_editor()
    {
        string path = Sample("hardware.cbk");
        using var editor = new ItemMetadataService(path);
        using var stale = new ItemMetadataService(path);
        byte[] original = File.ReadAllBytes(path);
        var invalid = new ItemEditRequest(1, [new(LongOwner, null), new("/recipes/missing", null)]);
        var diagnostic = Assert.Single(MetadataEdits.TryApply(editor.Book!, invalid).Diagnostics);
        var error = Assert.Throws<InvalidDataException>(() => editor.Apply(invalid));
        Assert.Contains(diagnostic.Code, error.Message);
        Assert.Contains(diagnostic.Owner, error.Message);
        var reset = new ItemEditRequest(1, [new(LongOwner, null)]);
        Assert.Throws<OperationCanceledException>(() => editor.Apply(reset, new CancellationToken(true)));
        Assert.False(editor.CanUndo);
        Assert.Equal(original, File.ReadAllBytes(path));
        editor.Apply(reset);
        byte[] changed = File.ReadAllBytes(path);
        Assert.NotEqual(original, changed);
        Assert.Throws<IOException>(() => stale.Apply(reset));
        Assert.Equal(changed, File.ReadAllBytes(path));
    }

    [Fact]
    public void Extracted_portable_ingredient_matches_the_committed_sample_declarations()
    {
        using var editor = new ItemMetadataService(Sample("hardware.cbk"));
        string extracted = PathOf("copy.igt");
        editor.Extract("gpu", "cooler", extracted);
        using var part = new ItemMetadataService(extracted);
        using var fixture = new ItemMetadataService(Sample("cooler.igt"));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(fixture.Owners, Json.Options),
            JsonSerializer.SerializeToUtf8Bytes(part.Owners, Json.Options));
        Assert.Contains(part.Owners.Edits, edit => edit.Owner == "/variants/long" && edit.Block is not null);

        string empty = PathOf("without-cooler.cbk"), dest = PathOf("restored.cbk");
        using var art = CookBookArchive.ReadForNativeItems(Sample("art.cbk"));
        CookBookArchive.WriteForNativeItems(empty, CookBookEdits.RemoveIngredient(art, "gpu", "cooler"));
        using var target = new ItemMetadataService(empty);
        using var imported = IngredientArchive.ReadForNativeItems(extracted);
        var missing = ItemMetadataService.Missing(target.Book!, imported);
        Assert.Equal("pc:gpu", Assert.Single(missing));
        Assert.Throws<InvalidDataException>(() => target.Import("gpu", imported, [], dest));
        var invalid = Assert.Throws<InvalidDataException>(() => target.Import("gpu", imported, missing, dest));
        Assert.Contains("field.required", invalid.Message);
        Assert.False(File.Exists(dest));

        // The source recipe contributed these required defaults. The new recipe contains only art.
        var root = part.Owners.Edits.Single(e => e.Owner == "/").Block!;
        var values = JsonSerializer.SerializeToNode(root, Json.Options)!;
        values["values"]!["pc:gpu"]!["boardW"] = 115;
        values["values"]!["pc:gpu"]!["memoryGB"] = 8;
        part.Apply(new ItemEditRequest(1, [new("/", values.Deserialize<ItemMetadataBlock>(Json.Options))]));
        using var complete = IngredientArchive.ReadForNativeItems(extracted);
        target.Import("gpu", complete, missing, dest);
        using var restored = new ItemMetadataService(dest);
        var local = restored.Owners.Edits.Single(edit => edit.Owner == LongOwner);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(editor.Owners.Edits.Single(edit => edit.Owner == LongOwner), Json.Options),
            JsonSerializer.SerializeToUtf8Bytes(local, Json.Options));
    }

    private sealed class FolderPicker(string parent) : IFilePickerService
    {
        public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string defaultExtension) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(parent);
    }

    [AvaloniaFact]
    public async Task Review_matches_public_bytes_and_changing_the_selection_revokes_approval()
    {
        string path = Sample("hardware.cbk");
        using var vm = new ItemMetadataDialogViewModel(path, new ItemMetadataService(path),
            new CookToExportJourneyTests.PathDialogs(true), new FolderPicker(temp.FullName), new ImageBridge())
        {
            Seed = "native-event-v1", Count = "20", Folder = "clockout", SetId = "test:clockout", Unique = false, Rates = Sample("rates.json")
        };
        await vm.CookCommand.ExecuteAsync("cook");
        Assert.Equal(PathOf("clockout"), vm.Source);
        Assert.Equal("test:clockout", NativeSetContract.Read(SetLayout.ManifestPath(vm.Source), true).SetId);
        vm.Number = "2";
        await vm.InspectCommand.ExecuteAsync(null);
        Assert.Contains(await NativeRateReport.RenderSetItemAsync(vm.Source, 2, default), vm.Report);
        Assert.Contains("lengthMm", vm.Report);

        string output = PathOf("Marketplace");
        vm.Single = true;
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.True(vm.Reviewed, vm.Status);
        vm.Number = "1";
        Assert.False(vm.Reviewed);
        Assert.Empty(vm.Content);
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.False(Path.Exists(output));

        vm.Number = "2";
        await vm.ReviewCommand.ExecuteAsync(null);
        var expected = await SetExporter.PlanNativeAsync(vm.Source,
            new NativePublishRequest(NativePackage.Marketplace, new(PublicTarget.OpenSea), output) { LogicalNumber = 2 });
        Assert.Contains(expected.DisclosureDigest, vm.Disclosure);
        Assert.Equal(expected.Entries.Select(e => e.Name), vm.Entries);
        Assert.Equal("metadata/0002.json", vm.Entry);
        Assert.EndsWith(Encoding.UTF8.GetString(expected.ReadEntry(vm.Entry!)), vm.Content);
        Assert.DoesNotContain("lengthMm", vm.Content);
        Assert.False(Path.Exists(output));
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.False(vm.Reviewed);
        foreach (var entry in expected.Entries)
            Assert.Equal(expected.ReadEntry(entry.Name), File.ReadAllBytes(Path.Combine(output, entry.Name)));
    }
}
