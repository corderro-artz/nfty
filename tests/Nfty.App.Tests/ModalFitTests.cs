using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// Every modal fits inside the smallest window the app allows, and Escape closes it.
/// </summary>
/// <remarks>
/// <para>The window minimum is set by the largest MODAL, not by the pages. A page can scroll or
/// reflow; a modal is a fixed card that either fits or is cut off, and a quick-reference sheet with
/// its footer sliced away is worse than no sheet. So the requirement is <em>derived</em> here from
/// the controls themselves — if a modal grows, this fails and names the number it now needs, rather
/// than the app quietly shipping a clipped one.</para>
/// </remarks>
public class ModalFitTests
{
    /// <summary>How much of the window the chrome takes before a modal gets any: titlebar, status
    /// bar and the frame's shadow gutter.</summary>
    private const double Chrome = ShellViewModel.ChromeReserve;

    private static Size Measure(Control view)
    {
        // Measured against infinity so the control reports what it WANTS, not what a host allowed.
        var window = new Window { Content = view, Width = 1600, Height = 1200 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            view.Measure(Size.Infinity);
            return view.DesiredSize;
        }
        finally { window.Close(); }
    }

    /// <summary>Both axes in ONE assertion, so a failure reports the whole requirement.</summary>
    /// <remarks>Two separate <c>Assert.True</c> calls stop at the first, which meant a width problem
    /// hid the height entirely and there was no way to read what the minimum actually had to be.
    /// </remarks>
    private static void Fits(string what, double needW, double needH)
    {
        var okW = ShellViewModel.MinWindowWidth >= needW;
        var okH = ShellViewModel.MinWindowHeight >= needH;
        Assert.True(okW && okH,
            $"{what} needs {needW:0} x {needH:0}; the minimum window is " +
            $"{ShellViewModel.MinWindowWidth:0} x {ShellViewModel.MinWindowHeight:0}");
    }

    private static LoadedSet CookedSet(out string dir)
    {
        dir = Directory.CreateTempSubdirectory().FullName;
        using var set = Generator.Generate(CoreTestBook.Tiny(), new GenerateOptions(2, "seed1"));
        SetWriter.Write(set, dir, pack: false);
        return SetReader.Read(dir);
    }

    [AvaloniaTheory]
    [InlineData(LayerKind.Dynamic)]
    [InlineData(LayerKind.Static)]
    [InlineData(LayerKind.Custom)]
    public void Both_wizards_still_fit_the_smallest_window_with_the_model_row(LayerKind kind)
    {
        var fresh = new NewIngredientViewModel(new FakeDialogs()) { Name = "Aura", Kind = kind };
        var a = Measure(new Views.NewIngredientView { DataContext = fresh });
        using var import = VisualCapture.ImportImageForm(new FakeDialogs());
        import.Kind = kind;
        var b = Measure(new Views.ImportImageView { DataContext = import });

        Fits($"New Ingredient ({kind}) with the model row",
            a.Width * ShellViewModel.BaseScale + 24, a.Height * ShellViewModel.BaseScale + Chrome);
        Fits($"Import Image ({kind}) with the model row",
            b.Width * ShellViewModel.BaseScale + 24, b.Height * ShellViewModel.BaseScale + Chrome);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_cook_card_fits_the_smallest_window_with_the_model_options_open(bool twoDOnly)
    {
        // The EXPANDED card is the tallest it gets; the 2D-only note is the longest sentence on it.
        using var book = twoDOnly ? CookDialogModelsTests.Book(3, 128) : CookDialogModelsTests.Book();
        var vm = new CookDialogViewModel(book, new FilePickerService(), new NoopFolderRevealer(), new FakeDialogs())
        { IncludeModels = !twoDOnly, ShowModelOptions = true };
        vm.Landed();
        var size = Measure(new Views.CookDialogView { DataContext = vm });

        Fits("The cook card with model options open",
            size.Width * ShellViewModel.BaseScale + 24,
            size.Height * ShellViewModel.BaseScale + Chrome);
    }

    [AvaloniaTheory]
    [InlineData("extras")]
    [InlineData("replace")]
    [InlineData("already")]
    public async System.Threading.Tasks.Task The_share_card_fits_the_smallest_window(string state)
    {
        // NOT on the may-scroll list: only its block's row list scrolls, and that list is inside a fixed-height block.
        var (vm, rig) = await ShareDialogLayoutTests.StateAsync(state);
        using var _ = rig; using var __ = vm;
        var size = Measure(new Views.ShareDialogView { DataContext = vm });
        Fits($"The share card ({state})",
            size.Width * ShellViewModel.BaseScale + 24, size.Height * ShellViewModel.BaseScale + Chrome);
    }

    [AvaloniaFact]
    public void The_quick_reference_sheet_fits_the_smallest_window()
    {
        var sheet = Measure(new Views.HelpView { DataContext = new HelpViewModel(new FakeDialogs()) });

        var needW = sheet.Width * ShellViewModel.BaseScale + 24;        // gutter only, no side chrome
        var needH = sheet.Height * ShellViewModel.BaseScale + Chrome;

        Fits("The quick-reference sheet", needW, needH);
    }

    /// <summary>
    /// The two ADAPTIVE cards, which this file cannot ask its usual question about.
    /// </summary>
    /// <remarks>
    /// The export dialog and the asset inspector take the height they are GIVEN rather than
    /// demanding one, so "does the window fit the card" is not a question about them and measuring
    /// their desired size would assert a number that describes nothing. What replaces it is the
    /// guarantee that actually matters for an adaptive card, and it holds at every size: it never
    /// exceeds its host, so the footer can never be sliced.
    /// </remarks>
    [AvaloniaTheory]
    [InlineData("inspector")]
    [InlineData("export")]
    public void An_adaptive_card_never_exceeds_the_page_it_is_given(string which)
    {
        var loaded = CookedSet(out var dir);
        using var browser = new SetBrowserViewModel(loaded);
        using var ins = new SetInspectViewModel(browser.Items, 0, new FilePickerService(),
            new DialogService(), new StatusService());
        var export = new ExportDialogViewModel(VisualCapture.ExportCaptureSet(),
            new FilePickerService(), new NoopFolderRevealer(), new FakeDialogs()) { IsSealed = true };
        try
        {
            Control view = which == "inspector"
                ? new Views.SetInspectView { DataContext = ins }
                : new Views.ExportDialogView { DataContext = export };

            // The page area at the app's own minimum, which is the tightest it ever gets.
            var window = new Window
            {
                Content = view,
                Width = ShellViewModel.MinWindowWidth / ShellViewModel.BaseScale,
                Height = (ShellViewModel.MinWindowHeight - ShellViewModel.ChromeReserve)
                         / ShellViewModel.BaseScale,
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var card = view.GetVisualDescendants().OfType<Border>()
                    .First(b => b.Classes.Contains("modal") || b.Classes.Contains("inspect"));

                Assert.True(card.Bounds.Height <= view.Bounds.Height + 0.5,
                    $"the {which} card is {card.Bounds.Height:0} tall in {view.Bounds.Height:0} of page");
                Assert.True(card.Bounds.Width <= view.Bounds.Width + 0.5,
                    $"the {which} card is {card.Bounds.Width:0} wide in {view.Bounds.Width:0} of page");
                Assert.True(card.Bounds.Height > 0 && card.Bounds.Width > 0);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [AvaloniaFact]
    public void The_inspector_uses_the_room_a_larger_window_gives_it()
    {
        // The point of making it adaptive. A fixed card showed the same postage stamp of canvas on a
        // laptop and on a 4K monitor - on the one screen whose whole job is looking at art closely.
        var loaded = CookedSet(out var dir);
        using var browser = new SetBrowserViewModel(loaded);
        try
        {
            double Canvas(double pageHeight)
            {
                using var ins = new SetInspectViewModel(browser.Items, 0, new FilePickerService(),
                    new DialogService(), new StatusService());
                var view = new Views.SetInspectView { DataContext = ins };
                var window = new Window { Content = view, Width = 1200, Height = pageHeight };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                try
                {
                    return view.GetVisualDescendants().OfType<Border>()
                        .First(b => b.Classes.Contains("inspect")).Bounds.Height;
                }
                finally { window.Close(); }
            }

            Assert.True(Canvas(900) > Canvas(560),
                "the inspector should grow with its window, not stay a fixed card");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // `ExportDialogLayoutTests` carries the rest of the export card's geometry: the passphrase
    // boxes stay on screen when the form is taller than the window, and the manifest and the footer
    // sit outside the scroller entirely.

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_Rise_leave_card_fits_the_smallest_window(bool canSave)
    {
        // The message names the layer and the variant, and both are the author's words, so it is
        // measured with a long pair rather than the short one the capture uses.
        var size = Measure(new Views.LeaveDialogView
        {
            DataContext = new LeaveDialogViewModel(new FakeDialogs(), "Leave Rise?",
                "Background Scenery With A Very Long Layer Name / Sunset Over The Western Harbour has "
                + "unsaved depth on 12 variants. Leaving discards it.", canSave),
        });

        Fits("The Rise leave card",
            size.Width * ShellViewModel.BaseScale + 24,
            size.Height * ShellViewModel.BaseScale + Chrome);
    }

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("2")]
    public void The_settings_card_fits_the_smallest_window(string env)
    {
        // Auto and the environment-locked state: the two with the longest note.
        var setting = new ParallelismSettingService(StateStore.InMemory(), () => env);
        var size = Measure(new Views.SettingsDialogView
        {
            DataContext = new SettingsDialogViewModel(new FakeDialogs(), setting),
        });

        Fits("The settings card",
            size.Width * ShellViewModel.BaseScale + 24,
            size.Height * ShellViewModel.BaseScale + Chrome);
    }

    [AvaloniaFact]
    public void The_passphrase_prompt_fits_the_smallest_window()
    {
        // Small, but it carries a note written by whoever sealed the file - text this app does not
        // control the length of. Measured with a long one, since a card sized around a short note is
        // a card that fits until somebody writes a sentence.
        var header = new Nfty.Core.Publish.SealManifest(
            SealId: new string('a', 32), Collection: "Chest Demo", Count: 500,
            Note: "Draft for review - please do not redistribute this, or any part of it, to anyone "
                + "outside the studio until the drop is announced.",
            Policy: Nfty.Core.Publish.SealPolicy.ViewOnly, PolicyMac: new string('b', 64),
            Kdf: new Nfty.Core.Publish.SealKdf("pbkdf2-sha256", 600000, new string('c', 32)),
            Cipher: new Nfty.Core.Publish.SealCipher("aes-256-gcm", 1048576, 1, 100, new string('d', 8)));
        var size = Measure(new Views.PassphraseDialogView
        {
            DataContext = new PassphraseDialogViewModel(header, new FakeDialogs()),
        });

        Fits("The passphrase prompt",
            size.Width * ShellViewModel.BaseScale + 24,
            size.Height * ShellViewModel.BaseScale + Chrome);
    }

    /// <summary>The Recipe pane's Change size card, with a long recipe name.</summary>
    [AvaloniaFact]
    public void The_change_size_card_fits_the_smallest_window()
    {
        var size = Measure(new Views.RecipeCanvasDialogView
        {
            DataContext = new RecipeCanvasDialogViewModel(new FakeDialogs(),
                "A recipe with a rather long name for its card", new Nfty.Core.Model.Dimensions(16, 24),
                new Nfty.Core.Model.Dimensions(1000, 1000)),
        });

        Fits("The change size card",
            size.Width * ShellViewModel.BaseScale + 24,
            size.Height * ShellViewModel.BaseScale + Chrome);
    }

    /// <summary>
    /// A modal's footer band rounds its own bottom corners.
    /// </summary>
    /// <remarks>
    /// <c>ClipToBounds</c> clips to the layout RECTANGLE, not to the corner radius, so a band with
    /// its own background paints a square corner over the card's arc and the border reads as cut off
    /// at both bottom corners. Seen in a rendered frame; invisible in the markup, where the card
    /// plainly has a radius.
    /// </remarks>
    [AvaloniaTheory]
    [InlineData("sh-f")]
    [InlineData("ins-f")]
    [InlineData("rail-foot")]
    public void A_modal_footer_band_rounds_its_own_bottom_corners(string cls)
    {
        var loaded = CookedSet(out var dir);
        using var browser = new SetBrowserViewModel(loaded);
        try
        {
            using var ins = new SetInspectViewModel(browser.Items, 0, new FilePickerService(),
                new DialogService(), new StatusService());
            browser.SelectedItem = browser.Items[0];

            Control view = cls switch
            {
                "sh-f" => new Views.HelpView { DataContext = new HelpViewModel(new FakeDialogs()) },
                "ins-f" => new Views.SetInspectView { DataContext = ins },
                _ => new Views.SetBrowserView { DataContext = browser },
            };
            var window = new Window { Content = view, Width = 1400, Height = 1000 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var band = view.GetVisualDescendants().OfType<Border>()
                    .First(b => b.Classes.Contains(cls));
                Assert.True(band.CornerRadius.BottomLeft > 0 && band.CornerRadius.BottomRight > 0,
                    $".{cls} has square bottom corners, so it cuts the card's arc off");
                Assert.Equal(0, band.CornerRadius.TopLeft);
                Assert.Equal(0, band.CornerRadius.TopRight);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// Escape closes an open modal, and does nothing when none is open.
    /// </summary>
    /// <remarks>
    /// Both modals declared their own Escape <c>KeyBinding</c> and neither worked: the dialog layer
    /// hosts its content in a ContentControl that never takes focus, and a UserControl KeyBinding
    /// only fires for the focused element. The command lives on the shell instead — and it has to
    /// refuse when nothing is open, or Escape would stop reaching the editor's selection marquee.
    /// </remarks>
    [AvaloniaFact]
    public void Escape_closes_an_open_modal_and_is_inert_without_one()
    {
        var dialogs = new DialogService();
        var shell = new ShellViewModel(new FakeNav(), dialogs, new StubThemeService(), new StatusService());

        Assert.False(shell.CloseDialogCommand.CanExecute(null));   // nothing open: Escape falls through

        var loaded = CookedSet(out var dir);
        using var browser = new SetBrowserViewModel(loaded);
        try
        {
            using var ins = new SetInspectViewModel(browser.Items, 0, new FilePickerService(),
                dialogs, new StatusService());
            _ = dialogs.ShowAsync<object>(ins);

            Assert.True(shell.CloseDialogCommand.CanExecute(null));
            shell.CloseDialogCommand.Execute(null);

            Assert.Null(dialogs.Active);
            Assert.False(shell.CloseDialogCommand.CanExecute(null));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// Escape over a busy card never takes the card down: the job owns that. A card closed by Escape
    /// left the page live under work still reading it (the Rise export), and told the user the job had
    /// stopped while it ran on. A job that can be stopped is asked to stop instead.
    /// </summary>
    [AvaloniaFact]
    public void Escape_over_a_busy_card_asks_a_cancellable_job_to_stop_and_never_closes_the_card()
    {
        var dialogs = new DialogService();
        var shell = new ShellViewModel(new FakeNav(), dialogs, new StubThemeService(), new StatusService());

        var plain = new BusyViewModel("Opening", "Reading…");
        _ = dialogs.ShowAsync<object>(plain);
        shell.CloseDialogCommand.Execute(null);
        Assert.Same(plain, dialogs.Active);

        using var cts = new System.Threading.CancellationTokenSource();
        var stoppable = new BusyViewModel("Exporting", "Rising…", cts);
        _ = dialogs.ShowAsync<object>(stoppable);
        shell.CloseDialogCommand.Execute(null);
        Assert.Same(stoppable, dialogs.Active);
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal("Stopping…", stoppable.PhaseText);
    }

    private sealed class StubThemeService : IThemeService
    {
        public bool IsDark { get; private set; }
        public void Toggle() => IsDark = !IsDark;
    }

    /// <summary>
    /// V-1: the New Recipe card with a book of twelve recipes. The mix legend has a row per recipe,
    /// so it was the one list in a wizard that grew with the book, and at the smallest window it
    /// pushed DESTINATION behind a scrollbar. No scroller may hide anything, and the card must sit
    /// inside the page.
    /// </summary>
    [AvaloniaFact]
    public void New_recipe_fits_the_smallest_window_with_a_many_recipe_book()
    {
        var siblings = Enumerable.Range(1, 12).Select(i => ($"Recipe number {i}", 100.0)).ToList();
        // With a book canvas, so the CANVAS field is drawn too: the wizard opened from the Explorer.
        var vm = new NewRecipeViewModel(new FakeDialogs(), siblings, new Nfty.Core.Model.Dimensions(32, 32)) { Name = "Cat" };
        Assert.True(vm.ShowShare, "the fixture no longer reaches the mix legend");
        var view = new Views.NewRecipeView { DataContext = vm };
        var pageW = ShellViewModel.MinWindowWidth / ShellViewModel.BaseScale;
        var pageH = (ShellViewModel.MinWindowHeight - Chrome) / ShellViewModel.BaseScale;
        var window = new Window { Content = view, Width = pageW, Height = pageH };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<ScrollViewer>(),
                sv => sv.Extent.Height - sv.Viewport.Height > 0.5);
            var card = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("modal"));
            Assert.True(card.Bounds.Height <= view.Bounds.Height - 12,
                $"the card is {card.Bounds.Height:0} of {view.Bounds.Height:0} — no room to spare");
            var dest = view.GetVisualDescendants().OfType<RadioButton>().First();
            var bottom = dest.TranslatePoint(new Point(0, dest.Bounds.Height), card)!.Value.Y;
            Assert.True(bottom <= card.Bounds.Height, "DESTINATION runs past the card");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// V-4: the modals allowed to scroll, each with the reason, so the exemption is a decision on
    /// record and not an omission. "No modal scrolls" is about a card being cut off where its height
    /// is a property of the DESIGN; these three hold lists whose length is the user's data.
    /// </summary>
    private static readonly (string Name, string Reason)[] ScrollingModals =
    {
        ("export", "its three tabs' content varies with seal and shape; the manifest and footer stay outside the scroller"),
        ("validity", "how many problems a book has is the book's business; heading and footer stay outside"),
        ("voxel-ready", "how many variants carry partial alpha is the book's business; heading and footer stay outside"),
    };

    /// <summary>The voxel-ready card is the third allowed scroller: its list scrolls (so the exemption
    /// is not stale), and the card still sits inside the smallest page.</summary>
    [AvaloniaFact]
    public void Only_the_named_modals_may_scroll()
    {
        Assert.All(ScrollingModals, m => Assert.False(string.IsNullOrWhiteSpace(m.Reason), m.Name));
        Assert.Contains(ScrollingModals, m => m.Name == "voxel-ready");

        using var card = RiseVoxelReadyTests.PreviewCard(new FakeDialogs(), 60);
        var view = new Views.VoxelReadyDialogView { DataContext = card };
        var area = RisePages.MinArea;
        var window = new Window { Content = view, Width = area.Width, Height = area.Height };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var scroll = view.FindControl<ScrollViewer>("RowsScroll")!;
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height,
                "voxel-ready no longer scrolls - drop it from the exemption list");
            var cardBorder = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("modal"));
            Assert.True(cardBorder.Bounds.Height <= view.Bounds.Height + 0.5);
        }
        finally { window.Close(); }
    }
}
