using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// What the app will and will not do with a Set that came out of a sealed export.
/// </summary>
/// <remarks>
/// <b>Every exit is gated, not just the obvious one.</b> Save image is an export of one asset, and
/// the inspector has a second copy of that button — a seal that closed the Export button while
/// leaving either of those working would be a label rather than a rule. These are the tests that
/// say so; <c>SetExporter</c> refuses a sealed source independently, so the screen agrees with the
/// engine rather than being the only thing enforcing it.
/// </remarks>
public class SealedSetGatingTests
{
    private const string Pass = "correct-horse-battery-staple";

    private static string CookedSet()
    {
        var dir = Path.Combine(Directory.CreateTempSubdirectory("nfty-seal-").FullName, "Chest Demo");
        var ids = new[] { "a", "b", "c", "d" };
        var ing = new LoadedIngredient
        {
            Manifest = new IngredientManifest("bg", "Background", LayerKind.Custom, null,
                ids.Select(v => new Variant(v, v.ToUpperInvariant(), 1)).ToList()),
            VariantImages = ids.ToDictionary(v => v,
                v => new Image<Rgba32>(4, 4, new Rgba32((byte)v[0], 2, 3, 255))),
        };
        using var book = new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Chest Demo", new Dimensions(4, 4),
                new Collection("Chest Demo", "d", "CHST"),
                new Dictionary<string, double> { ["chest"] = 100 }),
            Recipes = new[]
            {
                new LoadedRecipe
                {
                    Manifest = new RecipeManifest("chest", "Chest", new[] { "bg" },
                        Array.Empty<IncompatibilityRule>()),
                    Ingredients = new[] { ing },
                },
            },
        };
        CurrentSetFixtures.Cook(book, new GenerateOptions(3, "launch"), dir);
        return dir;
    }

    private static Task<string> Critique(string? note = "Draft for review") =>
        CurrentSetFixtures.SealCritique(CookedSet(), Pass, note);

    private static SetBrowserViewModel Browser(LoadedSet set) =>
        new(set, new FilePickerService(), new FakeDialogs(), new StatusService(),
            new NoopFolderRevealer());

    [Fact]
    public void An_ordinary_set_can_be_exported_and_its_assets_saved()
    {
        // The control case. Without it the assertions below could pass on a browser that simply
        // never enables anything.
        using var set = SetReader.ReadCurrent(CookedSet());
        var vm = Browser(set);

        Assert.False(vm.IsSealed);
        Assert.True(vm.CanExport);
        Assert.True(vm.ExportCommand.CanExecute(null));
        Assert.True(vm.SaveImageCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task A_sealed_set_refuses_export_and_both_save_paths()
    {
        using var gallery = await CurrentSetFixtures.OpenCritique(await Critique(), Pass);
        Assert.False(gallery.AllowExport);
        using var tile = await gallery.Gallery.Items[0].Open();
        using var vm = new ViewerViewModel(tile, new FilePickerService(), new NoopClipboardService(), new FakeDialogs());
        Assert.True(vm.IsSealed);
        Assert.False(vm.CanExport);
        Assert.False(vm.SaveImageCommand.CanExecute(1));
        Assert.False(vm.ExportModelCommand.CanExecute(null));
        Assert.False(vm.SaveStillCommand.CanExecute(null));
        Assert.False(vm.CopyCommand.CanExecute(null));
    }

    [Fact]
    public void The_inspector_allows_saving_from_an_ordinary_set()
    {
        // The other half of the pair above: allowExport defaults to true, so an ordinary Set is
        // unaffected by the gate.
        using var set = SetReader.ReadCurrent(CookedSet());
        var vm = Browser(set);
        using var inspector = new SetInspectViewModel(vm.Items, 0, new FilePickerService(),
            new FakeDialogs(), new StatusService(), allowExport: vm.CanExport);

        Assert.True(inspector.SaveCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_critique_dialog_carries_the_senders_note_so_the_recipient_can_read_it()
    {
        var vm = new PassphraseDialogViewModel(Seal.Peek(await Critique("Please do not redistribute")), new FakeDialogs());
        Assert.True(vm.HasNote);
        Assert.Equal("Please do not redistribute", vm.Note);
    }

    [Fact]
    public async Task A_sealed_export_with_no_note_says_nothing_rather_than_showing_an_empty_chip()
    {
        var vm = new PassphraseDialogViewModel(Seal.Peek(await Critique(null)), new FakeDialogs());
        Assert.False(vm.AllowsExport);
        Assert.False(vm.HasNote);
    }

    [Fact]
    public async Task The_engine_refuses_a_sealed_source_independently_of_the_screen()
    {
        string file = await Critique();
        string unused = Path.Combine(Path.GetDirectoryName(file)!, "private");
        await Assert.ThrowsAsync<InvalidDataException>(() => SetExporter.PlanCurrentAsync(file,
            new(NativePackage.AssetPack, new(Nfty.Core.Publish.Profiles.PublicTarget.OpenSea), unused)));
        Assert.False(Directory.Exists(unused));
    }

    [AvaloniaFact]
    public void The_export_button_in_the_rendered_browser_opens_the_dialog()
    {
        // A command with a body is not a button that reaches it. `WiringCoverageTests` proves the
        // binding resolves and the ViewModel tests prove the command works; neither can say the
        // control in the header is wired to THAT command - which is exactly how Landing shipped a
        // "+ Recipe" button whose wizard result was dropped on the floor.
        using var set = SetReader.ReadCurrent(CookedSet());
        var dialogs = new FakeDialogs();
        var vm = new SetBrowserViewModel(set, new FilePickerService(), dialogs, new StatusService(),
            new NoopFolderRevealer());
        var view = new Views.SetBrowserView { DataContext = vm };
        var window = new Window { Content = view, Width = 1180, Height = 720 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var button = view.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Content is StackPanel p
                && p.Children.OfType<TextBlock>().Any(t => t.Text == "Export…"));

        Assert.True(button.IsEffectivelyEnabled);
        Assert.NotNull(button.Command);
        button.Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.IsType<ItemMetadataDialogViewModel>(dialogs.Active);
        window.Close();
    }

    [AvaloniaFact]
    public async Task The_export_button_is_dead_on_a_sealed_set()
    {
        using var gallery = await CurrentSetFixtures.OpenCritique(await Critique(), Pass);
        using var tile = await gallery.Gallery.Items[0].Open();
        using var vm = new ViewerViewModel(tile, new FilePickerService(), new NoopClipboardService(), new FakeDialogs());
        var view = new Views.ViewerView { DataContext = vm };
        var window = new Window { Content = view, Width = 1180, Height = 720 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SaveImageButton");
            Assert.False(button.IsEffectivelyEnabled);
            Assert.False(vm.ExportModelCommand.CanExecute(null));
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task The_passphrase_prompt_says_what_the_file_is_before_asking_for_the_key()
    {
        // The reason the seal's header sits outside the encryption at all. A recipient meeting a
        // bare password box has been told nothing; this dialog names the collection, its size, the
        // sender's note and what they will be allowed to do with it.
        var tin = await Critique("Have a look");
        var vm = new PassphraseDialogViewModel(Seal.Peek(tin), new FakeDialogs());

        Assert.Equal("Chest Demo", vm.Collection);
        Assert.Equal(3, vm.Count);
        Assert.Equal("Have a look", vm.Note);
        Assert.True(vm.HasNote);
        Assert.False(vm.AllowsExport);
        Assert.Contains("View only", vm.Policy);

        // And it cannot be submitted empty, so an accidental Return does not count as an attempt.
        Assert.False(vm.OpenCommand.CanExecute(null));
        vm.Passphrase = "x";
        Assert.True(vm.OpenCommand.CanExecute(null));
    }
}
