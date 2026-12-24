using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Nfty.App.Services;
using Nfty.App.Viewer;
using Nfty.App.ViewModels;
using Nfty.App.Views;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.App.Tests;

public sealed class RichSourceViewerTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("nfty-rich-view-");
    public void Dispose() => _work.Delete(true);

    private static string Sample(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string path = Path.Combine(d.FullName, "samples", "Nfty.ItemReader.Sample", "data", name + ".cbk");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(name + ".cbk");
    }

    private string CopyBook(string name = "hardware")
    {
        string path = Path.Combine(_work.FullName, name + ".cbk");
        File.Copy(Sample(name), path);
        return path;
    }

    private static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static IReadOnlyList<(string Caption, Image<Rgba32> Art)> ExpectedRecipe(LoadedRecipe recipe) =>
        recipe.Ingredients.OrderBy(i => Array.IndexOf(recipe.Manifest.LayerOrder.ToArray(), i.Manifest.Id))
            .SelectMany(i => i.Manifest.Variants.Select(v => ($"{i.Manifest.Name} / {v.Name}", i.VariantImages[v.Id]))).ToArray();

    private static IReadOnlyList<(string Caption, Image<Rgba32> Art)> ExpectedBook(LoadedCookBook book) =>
        book.Recipes.OrderBy(r => r.Manifest.Id, StringComparer.Ordinal).SelectMany(ExpectedRecipe).ToArray();

    private static void EqualPixels(Image<Rgba32> expected, Image<Rgba32> actual)
    {
        Assert.Equal(expected.Size, actual.Size);
        for (int y = 0; y < expected.Height; y++)
            for (int x = 0; x < expected.Width; x++) Assert.Equal(expected[x, y], actual[x, y]);
    }

    private static async Task CheckGallery(string path, IReadOnlyList<(string Caption, Image<Rgba32> Art)> expected,
        string expectedTitle)
    {
        var script = new ArchiveGalleryTests.Scripted();
        var host = new ArchiveGalleryTests.Host();
        using var source = await ViewerOpener.OpenAsync(path, script, host: host);
        Assert.True(source is GallerySubject, string.Join(" | ", script.Errors));
        var gallery = ((GallerySubject)source!).Gallery;
        Assert.Equal(expectedTitle, source.Title);
        Assert.Equal(expected.Select(t => t.Caption), gallery.Items.Select(i => i.Caption));
        Assert.Equal(0, gallery.Gate.Decodes);
        Assert.All(gallery.Items, t => Assert.Equal(0, t.DecodesRun));
        for (int n = 0; n < expected.Count; n++)
        {
            var tile = gallery.Items[n];
            Assert.NotNull(tile.DecodeNow());
            Assert.False(tile.ImageMissing);
            await gallery.OpenTile(tile);
            Assert.Equal(n + 1, host.Opened.Count);
            Assert.NotNull(host.Opened[n].Art);
            EqualPixels(expected[n].Art, host.Opened[n].Art!);
        }
        Assert.Equal(expected.Count, gallery.Gate.Decodes);
        Assert.Empty(script.Errors);
        // Existing tile subjects are frozen copies, not views into a disposed container.
        source.Dispose();
        try
        {
            for (int n = 0; n < expected.Count; n++) EqualPixels(expected[n].Art, host.Opened[n].Art!);
        }
        finally { foreach (var subject in host.Opened) subject.Dispose(); }
    }

    [AvaloniaTheory]
    [InlineData("art", 4)]
    [InlineData("hardware", 4)]
    [InlineData("medical", 1)]
    public async Task Source_cookbooks_open_real_lazy_tiles_through_the_same_viewer_entrypoint(string name, int count)
    {
        string path = CopyBook(name), before = Digest(path);
        using var book = CookBookArchive.ReadForNativeItems(path);
        var expected = ExpectedBook(book);
        Assert.Equal(count, expected.Count);
        await CheckGallery(path, expected, book.Manifest.Name);
        Assert.Equal(before, Digest(path));
        // Closing releases any source read lease; a user can resume authoring their file.
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [AvaloniaFact]
    public async Task Portable_rich_recipe_and_variant_only_ingredient_open_their_actual_artwork()
    {
        using var book = CookBookArchive.ReadForNativeItems(Sample("medical"));
        using var recipe = PortableAssetEdits.ExtractRecipe(book, "afak");
        using var ingredient = PortableAssetEdits.ExtractIngredient(book, "afak", "pouch");
        string rcp = Path.Combine(_work.FullName, "medical.rcp"), igt = Path.Combine(_work.FullName, "medical.igt");
        RecipeArchive.WriteForNativeItems(rcp, recipe);
        IngredientArchive.WriteForNativeItems(igt, ingredient);
        Assert.NotNull(recipe.Manifest.ItemMetadata);
        Assert.NotNull(ingredient.Manifest.ItemMetadata);
        Assert.NotNull(ingredient.Manifest.Variants[0].ItemMetadata);
        await CheckGallery(rcp, ExpectedRecipe(recipe), recipe.Manifest.Name);
        await CheckGallery(igt, ingredient.Manifest.Variants.Select(v => (v.Name, ingredient.VariantImages[v.Id])).ToArray(),
            ingredient.Manifest.Name);
    }

    private static void ChangeManifest(string path, Action<JsonObject> mutate)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        var entry = zip.GetEntry("manifest.json")!;
        JsonObject value;
        using (var read = entry.Open()) value = JsonNode.Parse(read)!.AsObject();
        mutate(value);
        entry.Delete();
        using var write = zip.CreateEntry("manifest.json").Open();
        using var writer = new StreamWriter(write);
        writer.Write(value.ToJsonString());
    }

    [AvaloniaTheory]
    [InlineData("format", "requires 1; found 2")]
    [InlineData("schema", "schema.unresolved")]
    [InlineData("root", "Unresolved itemMetadata context")]
    [InlineData("member", "does not match its declared ID")]
    public async Task Malformed_rich_owner_contract_is_never_admitted_as_a_gallery(string kind, string diagnostic)
    {
        string path = CopyBook();
        switch (kind)
        {
            case "format": ChangeManifest(path, v => v["itemMetadata"]!["format"] = 2); break;
            case "schema": ChangeManifest(path, v => v["itemMetadata"]!["schemas"]!.AsObject().Remove("pc:gpu")); break;
            case "root": ChangeManifest(path, v => v.Remove("itemMetadata")); break;
            case "member":
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
                {
                    byte[] bytes;
                    var old = zip.GetEntry("recipes/gpu.rcp")!;
                    using (var read = old.Open()) { using var copy = new MemoryStream(); read.CopyTo(copy); bytes = copy.ToArray(); }
                    old.Delete();
                    using var write = zip.CreateEntry("recipes/wrong.rcp").Open();
                    write.Write(bytes);
                }
                break;
        }
        Assert.Contains(diagnostic, Assert.Throws<InvalidDataException>(() => GalleryBuilder.ForCookBook(path)).Message,
            StringComparison.OrdinalIgnoreCase);
        var script = new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(path, script));
        Assert.Single(script.Errors);
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [AvaloniaFact]
    public async Task Future_archive_schema_is_refused_with_supported_version_not_generic_corruption()
    {
        string path = CopyBook();
        ChangeManifest(path, v => v["schemaVersion"] = 5);
        var error = Assert.Throws<UnsupportedSchemaVersionException>(() => GalleryBuilder.ForCookBook(path));
        Assert.Equal(5, error.Found);
        Assert.Equal(4, error.Supported);
        var script = new ArchiveGalleryTests.Scripted();
        Assert.Null(await ViewerOpener.OpenAsync(path, script));
        Assert.Contains("schemaVersion 5", Assert.Single(script.Errors));
    }

    [AvaloniaFact]
    public async Task Native_snapshot_survives_atomic_save_and_opened_tiles_outlive_the_gallery()
    {
        string path = CopyBook();
        using var book = CookBookArchive.ReadForNativeItems(path);
        var expected = ExpectedBook(book);
        var gallery = GalleryBuilder.ForCookBook(path, new ThumbnailGate(2));
        ViewerSubject[] opened = [];
        try
        {
            // Even an external in-place edit of the loose source cannot alter the verified
            // generation in the viewer. Mutate only this test copy, never the pinned proof.
            using (var write = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                write.WriteByte(0);
            using (var oldSubject = await gallery.Items[0].Open()) EqualPixels(expected[0].Art, oldSubject.Art!);
            // Explorer saves by creating the replacement beside the destination and atomically
            // moving it over the original. The original gallery must not block that save.
            string replacement = Sample("medical");
            await AtomicFile.ReplaceAsync(path, temp => { File.Copy(replacement, temp); return Task.CompletedTask; });
            Assert.Equal(Digest(replacement), Digest(path));
            using (var newlyOpened = GalleryBuilder.ForCookBook(path, new ThumbnailGate(1)))
            using (var newBook = CookBookArchive.ReadForNativeItems(replacement))
            {
                Assert.NotEqual(gallery.Title, newlyOpened.Title);
                var newTile = Assert.Single(newlyOpened.Items);
                Assert.False(newTile.ImageMissing);
                using var newSubject = await newTile.Open();
                EqualPixels(Assert.Single(ExpectedBook(newBook)).Art, newSubject.Art!);
            }
            // Old gallery still uses its original immutable bytes, not the new file at the path.
            opened = await Task.WhenAll(gallery.Items.Select(i => i.Open()));
            Assert.Equal(expected.Count, opened.Length);
            gallery.Dispose();
            for (int i = 0; i < opened.Length; i++) EqualPixels(expected[i].Art, opened[i].Art!);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => gallery.Items[0].Open());
            using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            gallery.Dispose();
            foreach (var subject in opened) subject.Dispose();
        }
    }

    [Fact]
    public async Task Viewer_snapshot_is_private_and_deleted_when_disposed()
    {
        string path = CopyBook();
        string snapshot;
        using (var held = Assert.IsType<FileStream>(await new ArchiveInputBudget(path).OpenViewerSource(default)))
        {
            snapshot = held.Name;
            Assert.NotEqual(path, snapshot);
            if (OperatingSystem.IsWindows())
                Assert.ThrowsAny<IOException>(() => { using var write = new FileStream(snapshot, FileMode.Open,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); });
            using var source = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(source.Length, held.Length);
        }
        Assert.False(File.Exists(snapshot));
    }

    [AvaloniaFact]
    public async Task Malformed_native_png_is_refused_lazily_not_decoded_as_a_valid_tile()
    {
        using var book = CookBookArchive.ReadForNativeItems(Sample("medical"));
        using var ingredient = PortableAssetEdits.ExtractIngredient(book, "afak", "pouch");
        string path = Path.Combine(_work.FullName, "broken.igt");
        IngredientArchive.WriteForNativeItems(path, ingredient);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("variants/zip.png")!;
            // Actual valid source PNG with disallowed trailing data after IEND.
            using var image = entry.Open();
            image.Position = image.Length;
            image.WriteByte(1);
        }
        using var gallery = GalleryBuilder.ForIngredient(path, new ThumbnailGate(1));
        var tile = Assert.Single(gallery.Items);
        Assert.Equal(0, tile.DecodesRun);
        Assert.NotNull(tile.DecodeNow());
        Assert.True(tile.ImageMissing);
        Assert.Contains("one complete still PNG", (await Assert.ThrowsAsync<InvalidDataException>(() => tile.Open())).Message);
    }

    private sealed class Picker : IFilePickerService
    {
        public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string defaultExtension) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
    }

    // Optional visual replay of a private release proof. Pin the independent witness
    // using its local receipt; do not commit its identity, digest or archive.
    [AvaloniaFact]
    public async Task Capture_clockout_source_gallery_when_explicitly_requested()
    {
        static string Require(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Set {key} from the independently recorded proof receipt.");

        string? path = Environment.GetEnvironmentVariable("NFTY_RICH_SOURCE_CB");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Explicit private source and capture destination required.");
        string dir = Require("NFTY_RICH_SOURCE_CAPTURE_DIR");
        string digest = Require("NFTY_RICH_SOURCE_EXPECT_SHA256");
        string rootId = Require("NFTY_RICH_SOURCE_EXPECT_ROOT_ID");
        int variantCount = int.Parse(Require("NFTY_RICH_SOURCE_EXPECT_VARIANT_COUNT"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(digest, Digest(path!));
        using var book = CookBookArchive.ReadForNativeItems(path!);
        Assert.Equal(rootId, book.Manifest.Id);
        var expected = ExpectedBook(book);
        Assert.Equal(variantCount, expected.Count);
        Directory.CreateDirectory(dir);
        await CheckGallery(path!, expected, book.Manifest.Name);
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var script = new ArchiveGalleryTests.Scripted();
            using var source = Assert.IsType<GallerySubject>(await ViewerOpener.OpenAsync(path!, script));
            foreach (var tile in source.Gallery.Items) { tile.DecodeNow(); Assert.False(tile.ImageMissing); }
            using var model = new ViewerViewModel(source, new Picker(), new NoopClipboardService(), script);
            var view = new ViewerView { DataContext = model };
            var window = new Window { Content = view, Width = 1100, Height = 760, RequestedThemeVariant = theme };
            try
            {
                window.Show(); Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(dir, $"clockout-source-{theme.Key}.png"), PngBitmapEncoderOptions.Default);
            }
            finally { window.Content = null; window.Close(); }
            using var tileSource = await source.Gallery.Items[0].Open();
            using var tileVm = new ViewerViewModel(tileSource, new Picker(), new NoopClipboardService(), script);
            var tileWindow = new Window { Content = new ViewerView { DataContext = tileVm }, Width = 1100, Height = 760,
                RequestedThemeVariant = theme };
            try
            {
                tileWindow.Show(); Dispatcher.UIThread.RunJobs();
                using var frame = tileWindow.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(dir, $"clockout-tile-{theme.Key}.png"), PngBitmapEncoderOptions.Default);
            }
            finally { tileWindow.Content = null; tileWindow.Close(); }
        }
        Assert.Equal(digest, Digest(path!));
    }
}
