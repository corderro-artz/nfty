using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.App.Views;
using Nfty.Core.Formats;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.App.Tests;

public sealed class ItemMetadataDialogTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory();
    public void Dispose() => _temp.Delete(true);

    private ItemMetadataDialogViewModel Create(ExportUploadTests.FakePinning? service = null)
    {
        using var book = ExplorerViewModelTests.TwoRecipeBook();
        foreach (var ingredient in book.Recipes.SelectMany(r => r.Ingredients))
            ingredient.VariantImages["a"][3, 4] = new Rgba32(200, 100, 80, 255);
        string file = Path.Combine(_temp.FullName, "VaporPets.cbk");
        CookBookArchive.WriteForNativeItems(file, book);
        return new(file, new ItemMetadataService(file), new CookToExportJourneyTests.PathDialogs(true),
            new ExportUploadTests.FixedFolder(_temp.FullName), new ImageBridge(),
            service is null ? null : ExportUploadTests.Publishing(service));
    }

    [AvaloniaFact]
    public async Task Native_extend_restores_models_and_policy_from_the_packed_set()
    {
        using var vm = Create();
        vm.SetId = "test:clockout";
        vm.MakeModels = true;
        vm.Scale = "0.25";
        vm.Unique = false;
        vm.ForceRecipe = true;
        await vm.CookCommand.ExecuteAsync("new");
        Assert.Contains("test:clockout", vm.Report);
        string archive = Path.Combine(_temp.FullName, "models.set");
        await SetWriter.PackNativeAsync(vm.Source, archive, TestContext.Current.CancellationToken);
        vm.Source = archive;
        vm.MakeModels = vm.ForceRecipe = false;
        vm.Unique = true;
        vm.Folder = "extended";
        await vm.CookCommand.ExecuteAsync("extend");
        Assert.EndsWith("extended", vm.Source);
        var manifest = NativeSetContract.Read(SetLayout.ManifestPath(vm.Source), nativeItems: true);
        Assert.NotNull(manifest.Models);
        Assert.Equal(2, manifest.Count);
        Assert.Equal("test:clockout", manifest.SetId);
        Assert.False(manifest.UniqueDna);
        Assert.All(manifest.Lineage!.Runs, r => Assert.Equal(vm.Recipe, r.Policy.ForcedRecipeId));
    }

    [AvaloniaFact]
    public async Task Upload_is_explicit_and_review_expires_when_a_profile_input_changes()
    {
        var pinning = new ExportUploadTests.FakePinning(true);
        using var vm = Create(pinning);
        await vm.CookCommand.ExecuteAsync("new");
        vm.BareNames = true;
        vm.Upload = true;
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.True(vm.Reviewed, vm.Status);
        Assert.Equal("metadata/1", vm.Entry);
        Assert.Contains("ipfs://approved-image-directory/1.png", vm.Content);
        Assert.Contains(pinning.Provider, vm.Disclosure);
        Assert.Empty(pinning.Labels);
        vm.ZeroBased = true;
        Assert.False(vm.Reviewed);
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Empty(pinning.Labels);
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.Equal("metadata/0", vm.Entry);
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.True(pinning.Labels.Count == 2, vm.Status);
        Assert.Contains("ipfs://bafyfake", vm.Disclosure);
        Assert.DoesNotContain("approved-image-directory", File.ReadAllText(Path.Combine(_temp.FullName, "Marketplace", "metadata", "0")));
    }

    [AvaloniaFact]
    public async Task VisualCapture_metadata_tabs_and_stable_review_geometry()
    {
        using var vm = Create();
        await vm.CookCommand.ExecuteAsync("new");
        Assert.Contains("Observed", vm.Report);
        await vm.ResolveCommand.ExecuteAsync(null);
        Assert.True(vm.Art is not null, vm.Status);
        var dir = Environment.GetEnvironmentVariable("NFTY_CAPTURE") is null ? null :
            Environment.GetEnvironmentVariable("NFTY_CAPTURE_DIR") ?? Path.GetTempPath();
        if (dir is not null) Directory.CreateDirectory(dir);
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var window = new Window { Content = new ItemMetadataDialogView { DataContext = vm },
                RequestedThemeVariant = theme, Width = 1047, Height = 526 };
            try
            {
                window.Show();
                byte[] Capture(int page, string label)
                {
                    vm.Page = page;
                    Dispatcher.UIThread.RunJobs();
                    using var frame = window.CaptureRenderedFrame()!;
                    using var buffer = new MemoryStream();
                    frame.Save(buffer, PngBitmapEncoderOptions.Default);
                    var bytes = buffer.ToArray();
                    if (dir is not null) File.WriteAllBytes(Path.Combine(dir, $"items-{theme.Key}-{label}.png"), bytes);
                    return bytes;
                }
                Capture(0, "declarations");
                Capture(1, "selection");
                Capture(2, "cook");
                Capture(3, "details");
                vm.Single = !vm.Single;
                var before = Capture(4, "before");
                await vm.ReviewCommand.ExecuteAsync(null);
                Assert.True(vm.Reviewed, vm.Status);
                var after = Capture(4, "after");
                using var first = SixLabors.ImageSharp.Image.Load<Rgba32>(before);
                using var second = SixLabors.ImageSharp.Image.Load<Rgba32>(after);
                int changed = 0;
                for(int y = 0; y < first.Height - 70; y++)
                    for(int x = 0; x < first.Width; x++)
                        if (first[x,y] != second[x,y])
                        {
                            Assert.True(y > 90 && x > 405, $"Unexpected pixel change at {x}, {y}");
                            changed++;
                        }
                Assert.True(changed > 100);
            }
            finally { window.Close(); }
        }
        Assert.Contains("metadata/", vm.Entry!);
        string preview = vm.Content;
        string entry = vm.Entry!;
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Contains(File.ReadAllText(Path.Combine(_temp.FullName, "Marketplace", entry)), preview);
        vm.Recipe = "dog";
        Assert.Null(vm.Art);
        Assert.Empty(vm.Trace);
    }
}
