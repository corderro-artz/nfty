using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Viewer;
using Nfty.App.ViewModels;
using Nfty.App.Views;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Stats;
using Nfty.Model;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>The private cooked item viewer uses the verified reader, not neighboring marketplace JSON.</summary>
public sealed class NativeSetViewerInfoTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("nfty-viewer-info-");
    private string PathOf(string name) => Path.Combine(_temp.FullName, name);
    private static string Sample(string file)
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(CurrentSetFixtures.ProtocolFixture("fixtures"))!)!;
        return Path.Combine(root, "samples", "Nfty.ItemReader.Sample", "data", file);
    }

    private string Cook(string? rates = null, bool models = false)
    {
        string source = PathOf("hardware");
        SetWriter.CookCurrent(Sample("hardware.cbk"), new GenerateOptions(20, "native-event-v1", EnforceUniqueDna: false),
            source, "test:clockout", rates, models ? (book, _) => new SetModeler(book, new RiseOptions()) : null);
        return source;
    }

    private static async Task<ViewerSubject> OpenItem(string path, int index)
    {
        var dialogs = new ArchiveGalleryTests.Scripted();
        using var collection = Assert.IsType<GallerySubject>(await ViewerOpener.OpenAsync(path, dialogs));
        Assert.Empty(dialogs.Errors);
        return await collection.Gallery.Items[index].Open();
    }

    private static ViewerFact Fact(ViewerSubject subject, string label)
        => Assert.Single(subject.Facts, f => f.Label == label);

    private static void AssertFact(ViewerSubject subject, string label, string value, string group)
    {
        ViewerFact fact = Fact(subject, label);
        Assert.Equal(value, fact.Value);
        Assert.Equal(group, ViewerFact.GroupTitle(fact.Group));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verified_folder_and_packed_set_tile_show_native_traits_attributes_and_independent_rates(bool packed)
    {
        string source = Cook(Sample("rates.json"), models: true);
        string path = source;
        if (packed)
        {
            path = PathOf("hardware.set");
            SetWriter.PackCurrent(source, path);
        }
        // The private Set is self-contained: no public metadata folder to join.
        Assert.False(Directory.Exists(Path.Combine(source, "metadata")));
        using var item = await OpenItem(path, 1);
        Assert.Equal(64, item.Art!.Width);
        Assert.NotNull(item.Model);
        AssertFact(item, "TYPE", "GPU (25%)", "TRAITS");
        AssertFact(item, "COOLER", "Long (20%)", "TRAITS");
        AssertFact(item, "BADGE", "None (5%)", "TRAITS");
        Assert.True(Fact(item, "pc:gpu").IsComponent);
        Assert.Equal("memoryGB", Fact(item, "pc:gpu / memoryGB").LabelText);
        AssertFact(item, "pc:gpu / memoryGB", "8 GB", "ATTRS");
        AssertFact(item, "pc:gpu / lengthMm", "285 mm", "ATTRS");
        AssertFact(item, "GENERATION", "6.25%", "RATES");
        AssertFact(item, "OBSERVED", "1 of 20 (5%)", "RATES");
        AssertFact(item, "GAME / fixture:parts", "5%", "RATES");
        Assert.Contains(item.Facts, f => f.Label == "GENERATION BASIS" && f.Value.Contains("before uniqueness"));
        Assert.Contains(item.Facts, f => f.Label == "GAME CONTEXT" && f.Value.Contains("standard") && f.Value.Contains("1 draw"));
    }

    [AvaloniaFact]
    public async Task No_manifest_has_no_game_rate_not_zero()
    {
        using var item = await OpenItem(Cook(), 1);
        AssertFact(item, "GAME", "Not configured (no game rate manifest)", "RATES");
        Assert.Equal(new[] { "GENERATION", "OBSERVED", "GAME" }, item.Facts.Where(f => ViewerFact.GroupTitle(f.Group) == "RATES").Take(3).Select(f => f.Label));
        Assert.DoesNotContain(item.Facts, f => f.Label.StartsWith("GAME /", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task Supplied_zero_lower_bound_and_unknown_rates_keep_each_context()
    {
        var manifest = JsonNode.Parse(File.ReadAllText(Sample("rates.json")))!;
        var rows = manifest["rows"]!.AsArray();
        var original = rows[0]!;
        foreach (var (pool, certainty, key, amount, reason) in new[]
        {
            ("fixture:zero", "exact", "probability", (decimal?)0m, (string?)null),
            ("fixture:floor", "atLeast", "lowerBound", (decimal?)0.0125m, null),
            ("fixture:unknown", "unknown", "", (decimal?)null, "Requires eligibility")
        })
        {
            var row = original.DeepClone();
            var rate = row["rate"]!.AsObject();
            rate.Remove("probability");
            rate["poolId"] = pool;
            rate["certainty"] = certainty;
            if (amount is {} n) rate[key] = n;
            if (reason is not null) rate["reason"] = reason;
            rows.Add(row);
        }
        string ratePath = PathOf("scoped-rates.json");
        File.WriteAllText(ratePath, manifest.ToJsonString());
        using var item = await OpenItem(Cook(ratePath), 1);
        AssertFact(item, "GAME / fixture:zero", "0%", "RATES");
        AssertFact(item, "GAME / fixture:floor", "At least 1.25%", "RATES");
        AssertFact(item, "GAME / fixture:unknown", "Unknown: Requires eligibility", "RATES");
        Assert.Equal(4, item.Facts.Count(f => f.Label == "GAME CONTEXT"));
    }

    [AvaloniaFact]
    public async Task Art_only_still_has_observed_trait_rarity_but_not_a_definition_or_game_odds()
    {
        string source = PathOf("art-only");
        CurrentSetFixtures.Tiny(new GenerateOptions(4, "viewer-art"), source);
        using var item = await OpenItem(source, 0);
        AssertFact(item, "TYPE", "Cat (100%)", "TRAITS");
        AssertFact(item, "GAME", "Not applicable (no definition key)", "RATES");
        Assert.DoesNotContain(item.Facts, f => ViewerFact.GroupTitle(f.Group) == "ATTRS");
    }

    [AvaloniaFact]
    public async Task Marketplace_and_critique_do_not_gain_private_fields_or_rate_facts()
    {
        string source = Cook(Sample("rates.json"));
        string output = PathOf("marketplace");
        var plan = await SetExporter.PlanCurrentAsync(source,
            new(NativePackage.Marketplace, new(Nfty.Core.Publish.Profiles.PublicTarget.OpenSea), output));
        string bundle = await SetExporter.CommitCurrentAsync(plan, plan.Approve(plan.DisclosureDigest));
        using var market = await OpenItem(bundle, 1);
        string seal = await CurrentSetFixtures.SealCritique(source, "correct-horse-battery");
        try
        {
            using var critique = await CurrentSetFixtures.OpenCritique(seal, "correct-horse-battery");
            using var sealedItem = await critique.Gallery.Items[1].Open();
            foreach (var item in new[] { market, sealedItem })
            {
                Assert.Contains(item.Facts, f => f.Label.Equals("TYPE", StringComparison.OrdinalIgnoreCase) && f.Value == "GPU");
                Assert.Contains(item.Facts, f => f.Label.Equals("VRAM (GB)", StringComparison.OrdinalIgnoreCase) && f.Value == "8");
                Assert.DoesNotContain(item.Facts, f => ViewerFact.GroupTitle(f.Group) is "ATTRS" or "RATES");
                string copied = ViewerFact.AsText(item.Title, item.Facts);
                Assert.DoesNotContain("pc:gpu", copied);
                Assert.DoesNotContain("fixture:parts", copied);
                Assert.DoesNotContain("285 mm", copied);
            }
            Assert.False(sealedItem.AllowExport);
        }
        finally { Directory.Delete(Path.GetDirectoryName(seal)!, true); }
    }

    // Opt-in exact release proof: CI's ordinary test fixture above exercises the same path.
    // Supply the private Set's independent receipt as environment expectations; do not
    // commit its identity, digest, or archive into the public repository.
    [AvaloniaFact]
    public async Task Exact_clockout_release_proof_has_readable_cpu_info()
    {
        static string Require(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
            ? value : throw new InvalidOperationException($"Set {key} from the independently recorded proof receipt.");
        static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

        string? proof = Environment.GetEnvironmentVariable("NFTY_VIEWER_CLOCKOUT_PROOF");
        Assert.SkipWhen(string.IsNullOrEmpty(proof), "Set NFTY_VIEWER_CLOCKOUT_PROOF for the local immutable release-provenance test.");
        string digest = Require("NFTY_VIEWER_CLOCKOUT_EXPECT_SHA256");
        string setId = Require("NFTY_VIEWER_CLOCKOUT_EXPECT_SET_ID");
        string bookDigest = Require("NFTY_VIEWER_CLOCKOUT_EXPECT_BOOK_SHA256");
        string recipe = Require("NFTY_VIEWER_CLOCKOUT_EXPECT_RECIPE");
        Assert.Equal(digest, Digest(proof!));
        using var item = await OpenItem(proof!, 0);
        Assert.NotNull(item.Model);
        Assert.Equal(setId, Fact(item, "SOURCE SET").Value);
        Assert.Equal(bookDigest, Fact(item, "BOOK DIGEST").Value);
        Assert.Equal(recipe, Fact(item, "RECIPE").Value);
        AssertFact(item, "TYPE", "CPU (50%)", "TRAITS");
        AssertFact(item, "MARKING", "R0 (25%)", "TRAITS");
        AssertFact(item, "pc:cpu / cores", "8 count", "ATTRS");
        AssertFact(item, "pc:cpu / tdp", "95 W", "ATTRS");
        AssertFact(item, "pc:cpu / socket", "LGA1151", "ATTRS");
        AssertFact(item, "GENERATION", "25%", "RATES");
        AssertFact(item, "OBSERVED", "1 of 4 (25%)", "RATES");
        AssertFact(item, "GAME", "Not configured (no game rate manifest)", "RATES");
        Assert.Contains(item.Facts, f => f.Label == "pc:catalog / sourceUrl" && f.Value.Contains("intel.com"));
        string folder = Path.Combine(Path.GetDirectoryName(proof!)!, "native");
        Assert.True(Directory.Exists(folder), "The exact release witness must include its adjacent verified native folder.");
        using var folderItem = await OpenItem(folder, 0);
        Assert.Equal(item.Facts, folderItem.Facts);
        RenderInfo(item, "clockout-cpu");
        Assert.Equal(digest, Digest(proof!));
    }


    [AvaloniaTheory]
    [InlineData("exact", 0.0, null, null, "0%")]
    [InlineData("atLeast", null, 0.000000001, null, "At least 1E-07%")]
    [InlineData("unknown", null, null, "enumerationBudget", "Unknown: enumerationBudget")]
    public void Generation_certainty_never_invents_zero_or_an_exact_value(string certainty, double? p, double? floor,
        string? reason, string expected)
    {
        var facts = new List<ViewerFact>();
        SetItemViewerFacts.AddRates(facts, new NativeDropRates(1,
            new("forcedRecipe", true, certainty, p, floor, reason), new("test:rate", 1, 10), [], "noMatchingGameRate"));
        Assert.Equal(expected, Assert.Single(facts, f => f.Label == "GENERATION").Value);
        Assert.Equal("Unavailable (no matching game rate)", Assert.Single(facts, f => f.Label == "GAME").Value);
        Assert.Contains(facts, f => f.Label == "GENERATION BASIS" && f.Value.StartsWith("Forced recipe;", StringComparison.Ordinal));
    }

    // Drive the actual rendered viewer window, with its real tabs and model. Capture the
    // normal rail at both allowed sizes, and the full information panel, in both themes.
    // The same procedure runs on source-pinned CPU proof or the regular CI GPU witness.
    private static void RenderInfo(ViewerSubject asset, string witness)
    {
        string? captureDir = Environment.GetEnvironmentVariable("NFTY_CAPTURE_DIR");
        foreach (bool dark in new[] { false, true })
        foreach (bool minimum in new[] { false, true })
        {
            using var snapshot = new SnapshotSubject(asset.Title, asset.Facts, asset.Art, asset.Model);
            var host = new Nfty.Desktop.DesktopViewerHost(new CurrentSetFixtures.FolderSequence(),
                new Nfty.App.Services.NoopClipboardService(),
                new Nfty.App.Services.ViewerWindowStateService(Nfty.App.Services.StateStore.InMemory()),
                new Nfty.App.Services.ImageBridge(), () => null);
            Nfty.Desktop.ViewerWindow? window = null;
            double width = minimum ? Nfty.App.Services.ViewerWindowState.MinWidth : 1280;
            double height = minimum ? Nfty.App.Services.ViewerWindowState.MinHeight : 720;
            host.Opened += opened =>
            {
                window = opened;
                opened.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                opened.Width = width;
                opened.Height = height;
            };
            host.Open(snapshot);
            try
            {
                Assert.NotNull(window);
                window.Width = width; window.Height = height;
                Dispatcher.UIThread.RunJobs();
                var preview = window.GetVisualDescendantsOfType<ModelPreviewView>();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 5000 && !(preview is {} p && p.RepaintCount > 0 && !p.RepaintPending))
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(1);
                    preview = window.GetVisualDescendantsOfType<ModelPreviewView>();
                }
                Assert.True(preview is { RepaintCount: > 0 }, "The real model must render before capture.");
                var view = Assert.IsType<ViewerView>(window.GetVisualDescendantsOfType<ViewerView>());
                var vm = window.ViewModel;
                var strip = view.FindControl<Border>("FactTabs")!;
                var buttons = strip.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("facttab")).ToList();
                Assert.Equal(5, buttons.Count);
                foreach (var button in buttons)
                {
                    var origin = button.TranslatePoint(default, strip)!.Value;
                    Assert.True(origin.X >= -0.5 && origin.X + button.Bounds.Width <= strip.Bounds.Width + 0.5,
                        $"Fact tab {button.CommandParameter} is horizontally clipped.");
                    Assert.True(origin.Y >= -0.5 && origin.Y + button.Bounds.Height <= strip.Bounds.Height + 1.5,
                        $"Fact tab {button.CommandParameter} is vertically clipped.");
                }
                string tag = $"{witness}-{(minimum ? "min" : "normal")}-{(dark ? "dark" : "light")}";
                void Capture(string name)
                {
                    Dispatcher.UIThread.RunJobs();
                    using var frame = window.CaptureRenderedFrame()!;
                    if (captureDir is not null)
                    {
                        Directory.CreateDirectory(captureDir);
                        frame.Save(Path.Combine(captureDir, $"{tag}-{name}.png"), PngBitmapEncoderOptions.Default);
                    }
                }
                foreach (var group in new[] { ViewerFactGroup.Traits, ViewerFactGroup.Attributes, ViewerFactGroup.Rates })
                {
                    // Real click at the tab's center, not the view-model command.
                    var tab = Assert.Single(strip.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("facttab") && Equals(b.CommandParameter, group));
                    var center = tab.TranslatePoint(new Avalonia.Point(tab.Bounds.Width / 2, tab.Bounds.Height / 2), window)!.Value;
                    using (window.CaptureRenderedFrame()) { }
                    window.MouseDown(center, Avalonia.Input.MouseButton.Left);
                    window.MouseUp(center, Avalonia.Input.MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(group, vm.SelectedGroup);
                    Assert.NotEmpty(vm.TabFacts);
                    var rows = view.FindControl<ScrollViewer>("FactRows")!;
                    Assert.True(rows.Bounds.Height > 0, "Tab wrapping must leave room for the data.");
                    Capture(group.ToString().ToLowerInvariant());

                    // Walk through all rows using the same whole-row paging the viewer uses.
                    // Prove the final page is reachable even in the minimum window.
                    for (int i = 0; vm.RowsBelow > 0 && i < 100; i++)
                    {
                        int before = vm.RowsBelow;
                        view.StepRows(1);
                        Dispatcher.UIThread.RunJobs();
                        if (group == ViewerFactGroup.Attributes && vm.TabFacts[vm.RowsAbove].FieldPath is not null)
                            Assert.Equal(vm.TabFacts.Take(vm.RowsAbove).Last(f => f.IsComponent).Label, vm.ContinuedComponent);
                        Assert.True(vm.RowsBelow < before || vm.RowsAbove > 0);
                    }
                    Assert.Equal(0, vm.RowsBelow);
                    Capture(group.ToString().ToLowerInvariant() + "-last");
                }
                vm.IsInfoExtended = true;
                Dispatcher.UIThread.RunJobs();
                var panel = view.FindControl<Border>("InfoPanel")!;
                Assert.True(panel.IsVisible);
                var full = panel.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Where(t => t.Classes.Contains("factfull")).ToList();
                Assert.Equal(vm.Facts.Count, full.Count);
                foreach (var value in full)
                {
                    Assert.Equal(Avalonia.Media.TextWrapping.Wrap, value.TextWrapping);
                    Assert.Equal(Avalonia.Media.TextTrimming.None, value.TextTrimming);
                }
                Capture("full");
                if (full.FirstOrDefault(t => t.Text?.Contains("intel.com/", StringComparison.Ordinal) == true) is {} evidence)
                {
                    evidence.BringIntoView();
                    Dispatcher.UIThread.RunJobs();
                    Capture("full-evidence");
                }
            }
            finally { window?.Close(); }
        }
    }

    [AvaloniaFact]
    public async Task Native_hardware_viewer_tabs_fit_and_every_fact_remains_accessible()
    {
        using var item = await OpenItem(Cook(Sample("rates.json"), models: true), 1);
        RenderInfo(item, "sample-gpu");
    }

    public void Dispose() => _temp.Delete(true);
}
