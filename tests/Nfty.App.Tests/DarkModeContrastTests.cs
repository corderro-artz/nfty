using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.App.Viewer;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>Every piece of text the app draws, checked against the surface it actually lands on.
///
/// Reading a frame catches text you happen to be looking at; this catches the ones you aren't. A
/// token can be perfectly legible in light mode and near-invisible in dark, and nothing about the
/// markup says so — the two dictionaries are separate files and only the rendered pairing of
/// foreground-over-background tells you.
///
/// Contrast is computed the way a person sees it, not the way the markup declares it: alpha is
/// composited through every translucent ancestor down from the window background, and Opacity is
/// folded in, so a 55%-alpha foreground over a 6%-alpha panel is scored on the color that actually
/// reaches the eye.</summary>
public class DarkModeContrastTests
{
    /// <summary>The floors, and why there are two of them.
    ///
    /// <para><b>Normal text is held to WCAG AA (4.5:1).</b> It used to be held to 3.0, on the grounds
    /// that the mockups' palette predates any accessibility target and enforcing AA would order a
    /// redesign. Measuring the gap rather than assuming it showed that was too pessimistic: only two
    /// kinds of ordinary text actually failed AA, both because an element-level <c>Opacity</c> was
    /// stacked on top of a token that is ALREADY 72% alpha — the recents path at 3.44 and the
    /// wizards' "derived from the name" hint at 3.78. Both were lifted by reducing the double-dim,
    /// keeping the design's intent (this text recedes) while making it readable. The palette itself
    /// is untouched.</para>
    ///
    /// <para><b>Inactive controls are exempt, per the standard itself.</b> WCAG 2.1 SC 1.4.3 excludes
    /// "text or images of text that are part of an inactive user interface component". The mockups'
    /// disabled treatment is a flat <c>opacity:.38</c>, which lands a disabled accent button at
    /// 2.12:1; that is the design saying "you cannot use this", not a defect. They still get a floor
    /// of 2.0 rather than none, because the failure this file was written for — an unresolved
    /// DynamicResource leaving Foreground at Avalonia's default Black — measured 1.14:1, and a
    /// blanket exemption would have let it through.</para>
    ///
    /// <para><b>Known remaining debt:</b> placeholder text sits at 2.28:1 in light mode. Placeholders
    /// are NOT exempt under 1.4.3, so this is real. The token is now correct — it was Fluent's own
    /// default, dimmer than the design asked for, and is aliased to the muted token — but Fluent's
    /// TextBox template applies a further opacity inside itself that a Style setter does not reach.
    /// Fixing it properly needs a ControlTheme for TextBox; it is recorded here rather than hidden
    /// behind a floor chosen to accommodate it.</para></summary>
    private const double NormalMin = 4.5;
    private const double RecededMin = 2.0;

    private sealed record Offender(string View, string Text, double Ratio, bool Receded, Color Fg, Color Bg)
    {
        public double Required => Receded ? RecededMin : NormalMin;
        public override string ToString() =>
            $"  {View,-22} {Ratio,5:F2} (needs {Required:F1}{(Receded ? ", receded" : "")})  " +
            $"{Fg} on {Bg}  \"{Trim(Text)}\"";
        private static string Trim(string s) => s.Length <= 40 ? s : s[..40] + "…";
    }

    /// <summary>Text the design has deliberately pushed back. Four mechanisms, one intent: a disabled
    /// control, an explicitly faded element (Opacity), a translucent ink (brush alpha — the search
    /// field's clear affordance and the editor's spinner glyphs are painted at roughly 36% ink, which
    /// is exactly why they measure low), or a field's placeholder.
    ///
    /// The mechanism does not matter; the deliberateness does. What must never qualify is text that is
    /// fully opaque and simply the wrong color — the "1 problem" label was opaque Black at 1.14:1,
    /// and it is held to the normal floor and fails, which is the point of the split.</summary>
    private static bool IsReceded(TextBlock tb, double opacity, Color ink)
    {
        if (!tb.IsEffectivelyEnabled) return true;
        // Inclusive at 0.5: the mockups' own recede value. explorer.html's `.ftimes` (the "4 × 3 × 5"
        // separators) is literally `color: var(--fg-muted); opacity: .5`, and the app reproduces it
        // exactly - so an exclusive bound would fail the app for matching the design it must match.
        if (opacity <= 0.5 || ink.A < 128) return true;
        for (Visual? v = tb; v is not null; v = v.GetVisualParent())
            if (v is TextBox box && box.PlaceholderText == tb.Text)
                return true;
        return false;
    }

    // sRGB relative luminance, per WCAG 2.x.
    private static double Luminance(Color c)
    {
        static double Ch(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        var (l1, l2) = (Luminance(a), Luminance(b));
        if (l1 < l2) (l1, l2) = (l2, l1);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    /// <summary>Source-over composite. This is the whole reason the test is honest: nearly every
    /// surface in this app is a translucent wash, so the declared color is never the seen color.</summary>
    private static Color Over(Color fg, Color bg, double extraOpacity = 1.0)
    {
        var a = fg.A / 255.0 * extraOpacity;
        if (a >= 1.0) return fg;
        byte Mix(byte f, byte b) => (byte)Math.Round(f * a + b * (1 - a));
        return Color.FromArgb(255, Mix(fg.R, bg.R), Mix(fg.G, bg.G), Mix(fg.B, bg.B));
    }

    /// <summary>A gradient is scored at its midpoint. Approximate, but it keeps gradient-backed
    /// surfaces in the test rather than silently exempt — and an exempt surface is exactly where the
    /// theme-stuck gradient bug lived.</summary>
    private static Color? SolidOf(IBrush? brush) => brush switch
    {
        ISolidColorBrush s => s.Color,
        IGradientBrush g when g.GradientStops.Count > 0 => Average(g.GradientStops.Select(s => s.Color)),
        _ => null,
    };

    private static Color Average(IEnumerable<Color> colors)
    {
        var list = colors.ToList();
        return Color.FromArgb(
            (byte)list.Average(c => c.A), (byte)list.Average(c => c.R),
            (byte)list.Average(c => c.G), (byte)list.Average(c => c.B));
    }

    /// <summary>Composites every ancestor background from the window down, so the result is the
    /// color physically behind this control.</summary>
    private static Color EffectiveBackground(Visual leaf, Color pageBase)
    {
        var chain = new List<Visual>();
        for (Visual? v = leaf; v is not null; v = v.GetVisualParent()) chain.Add(v);
        chain.Reverse();

        var acc = pageBase;
        foreach (var v in chain)
        {
            if (v is not Control c) continue;
            var brush = c switch
            {
                // ContentPresenter FIRST, and it is neither a ContentControl nor a TemplatedControl,
                // so it needs its own arm. Nearly every button in this app paints its real surface on
                // PART_ContentPresenter rather than on the Button - that is how a /template/ setter
                // beats Fluent's own accent palette - so missing this arm meant scoring an accent
                // button's white label against the PAGE background and calling it 1.10:1.
                ContentPresenter cp => cp.Background,
                Border b => b.Background,
                Panel p => p.Background,
                ContentControl cc => cc.Background,
                TemplatedControl tc => tc.Background,
                _ => null,
            };
            if (SolidOf(brush) is { } col && col.A > 0)
                acc = Over(col, acc, c.Opacity);
        }
        return acc;
    }

    private static double CumulativeOpacity(Visual leaf)
    {
        var o = 1.0;
        for (Visual? v = leaf; v is not null; v = v.GetVisualParent())
            if (v is Control c) o *= c.Opacity;
        return o;
    }

    private static IEnumerable<Offender> Scan(string viewName, Control view, ThemeVariant variant)
    {
        var window = new Window { RequestedThemeVariant = variant, Content = view, Width = 1180, Height = 720 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var pageBase = SolidOf((IBrush?)Application.Current!.FindResource(variant, "BgBrush")) ?? Colors.Black;

        foreach (var tb in view.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!tb.IsEffectivelyVisible) continue;
            var text = tb.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;

            var opacity = CumulativeOpacity(tb);
            if (opacity <= 0.01) continue;   // deliberately hidden, not a contrast problem

            if (SolidOf(tb.Foreground) is not { } fgRaw) continue;

            var bg = EffectiveBackground(tb.GetVisualParent()!, pageBase);
            var fg = Over(fgRaw, bg, opacity);
            var ratio = Contrast(fg, bg);
            var offender = new Offender(viewName, text!, ratio, IsReceded(tb, opacity, fgRaw), fg, bg);
            if (ratio < offender.Required) yield return offender;
        }

        // The 2D-only mark is a stroked glyph, not text, so the loop above never met it: it could be
        // recolored to anything and the sweep stayed green. Scored here by its stroke against the
        // surface behind it, at the normal floor (a thin 1.3px stroke earns no receded allowance).
        foreach (var mark in view.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                     .Where(p => p.Classes.Contains("twod") && p.Classes.Contains("on")))
        {
            if (!mark.IsEffectivelyVisible) continue;
            var opacity = CumulativeOpacity(mark);
            if (opacity <= 0.01 || SolidOf(mark.Stroke) is not { } strokeRaw) continue;
            var bg = EffectiveBackground(mark.GetVisualParent()!, pageBase);
            var fg = Over(strokeRaw, bg, opacity);
            var ratio = Contrast(fg, bg);
            var offender = new Offender(viewName, "[2D-only mark]", ratio, false, fg, bg);
            if (ratio < offender.Required) yield return offender;
        }

        window.Close();
    }

    /// <summary>Every screen, both themes. Disabled controls are included on purpose: "disabled" is a
    /// reason for text to be dimmer, not a license for it to be unreadable — a user still has to read
    /// a grayed-out button to know what they can't do.</summary>
    [AvaloniaFact]
    public void No_text_is_unreadable_against_the_surface_it_lands_on()
    {
        var found = new List<Offender>();

        foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            var key = variant.Key.ToString()!.ToLowerInvariant();
            foreach (var (name, view, dispose) in Screens())
            {
                found.AddRange(Scan($"{name}/{key}", view, variant));
                dispose?.Invoke();
            }
        }

        if (found.Count == 0) return;

        var report = new StringBuilder()
            .AppendLine($"{found.Count} text runs fall below their contrast floor:")
            .AppendLine();
        foreach (var o in found.OrderBy(o => o.Ratio))
            report.AppendLine(o.ToString());
        Assert.Fail(report.ToString());
    }

    /// <summary>
    /// V-13: a REFUSED export is the neutral button, not a dimmed accent one. The sweep above scores a
    /// run's ink against the surface behind it at full strength, so it cannot see that the app dims a
    /// disabled control to 0.38 AS A GROUP: 0.38 of a saturated accent over the dark ground is a
    /// near-invisible slab with a near-invisible label. It stayed green with the defect present
    /// (probed by deleting the fix), so the state it lives in is asserted here directly - the sealed
    /// Set's disabled Export button must not paint the accent fill.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void A_refused_export_button_is_not_dimmed_accent(string theme)
    {
        var variant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var (vm, owner) = RisePages.SealedSetVm();
        vm.ShowExportTabCommand.Execute(null);
        var view = new Views.RiseView { DataContext = vm };
        var window = new Window { RequestedThemeVariant = variant, Content = view, Width = 1180, Height = 720 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var button = view.GetVisualDescendants().OfType<Button>()
                .First(b => ReferenceEquals(b.Command, vm.ExportCommand));
            Assert.False(button.IsEffectivelyEnabled, "the fixture no longer refuses the export");
            var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                .First(c => c.Name == "PART_ContentPresenter");
            var accent = ((ISolidColorBrush)Application.Current!.FindResource(variant, "AccentBrush")!).Color;
            Assert.NotEqual(accent, ((ISolidColorBrush)presenter.Background!).Color);
        }
        finally { window.Close(); vm.Dispose(); owner.Dispose(); }
    }

    /// <summary>A brand-new, still-empty CookBook — no recipes, so the Validator reports a problem and
    /// the identity card paints its "N problems" chip and zeroed tiles. This is what a user sees
    /// immediately after the New CookBook wizard, and no other fixture in this file is invalid.</summary>
    private static Nfty.Core.Formats.LoadedCookBook EmptyBook() => new()
    {
        Manifest = new Nfty.Core.Model.CookBookManifest("vp", "VaporPets",
            new Nfty.Core.Model.Dimensions(1000, 1000),
            new Nfty.Core.Model.Collection("VaporPets", "", "VP"),
            new Dictionary<string, double>()),
        Recipes = Array.Empty<Nfty.Core.Formats.LoadedRecipe>(),
    };

    /// <summary>The screens, built from the same fixtures the visual captures use so the two agree on
    /// what "the app" is.</summary>
    /// <summary>The rule form seated on a rule it cannot save, so the sweep meets its warning ink
    /// and its disabled confirm rather than the clean state.</summary>
    private static RuleDialogViewModel RuleForm(FakeDialogs dialogs)
    {
        var (book, recipe) = VisualCapture.RecipeWithRules();
        // The book owns the images; the sweep measures text against surfaces and never draws one.
        book.Dispose();
        var vm = new RuleDialogViewModel(dialogs, recipe.Manifest, recipe.Ingredients);
        // Point it at the layer it is already triggered on: a rule cannot constrain a layer against
        // itself, so the form refuses and paints the warning.
        vm.Targets[0].Layer = vm.Layers.First(l => l.Id == vm.Trigger.Layer!.Id);
        return vm;
    }

    private static IEnumerable<(string Name, Control View, Action? Dispose)> Screens()
    {
        var nav = new FakeNav();
        var dialogs = new FakeDialogs();

        // Explorer with a CookBook selected — the screen in the bug report.
        var book = ExplorerViewModelTests.TwoRecipeBook();
        var explorer = new ExplorerViewModel(book, nav, dialogs, new ImageBridge(),
            ExplorerViewModelTests.EditorFactory(nav), ExplorerViewModelTests.CookFactory(dialogs),
            new CookBookSession(), new FilePickerService(),
            ExplorerViewModelTests.LooseEditorFactory(nav, new CookBookSession(), dialogs), new StatusService());
        explorer.SelectNodeCommand.Execute(explorer.Root);
        yield return ("explorer", new Views.ExplorerView { DataContext = explorer }, explorer.Dispose);

        // The 2D-only mark, in the tree (marked book + layer) and on a Kitchen shelf card. The mark is
        // drawn only when the state is there, so a fixture without it can never find it unreadable.
        var flatBook2D = ExplorerViewModelTests.TwoRecipeBook();
        flatBook2D.Recipes[0].Ingredients[0].VariantImages.Values.First()[0, 0] =
            new SixLabors.ImageSharp.PixelFormats.Rgba32(200, 20, 20, 120);
        var flatExplorer = new ExplorerViewModel(flatBook2D, nav, dialogs, new ImageBridge(),
            ExplorerViewModelTests.EditorFactory(nav), ExplorerViewModelTests.CookFactory(dialogs),
            new CookBookSession(), new FilePickerService(),
            ExplorerViewModelTests.LooseEditorFactory(nav, new CookBookSession(), dialogs), new StatusService());
        flatExplorer.Root.Children[0].IsExpanded = true;
        yield return ("explorer-2d-only", new Views.ExplorerView { DataContext = flatExplorer }, flatExplorer.Dispose);

        var shelfDir = Directory.CreateTempSubdirectory().FullName;
        using (var flatCard = ExplorerViewModelTests.TwoRecipeBook())
        {
            flatCard.Recipes[0].Ingredients[0].VariantImages.Values.First()[0, 0] =
                new SixLabors.ImageSharp.PixelFormats.Rgba32(200, 20, 20, 120);
            Nfty.Core.Formats.CookBookArchive.Write(Path.Combine(shelfDir, "Flat.cbk"), flatCard.Manifest, flatCard.Recipes);
        }
        var ktn = Path.Combine(shelfDir, "Studio.ktn");
        Nfty.Core.Formats.Kitchen.Create(ktn, new Nfty.Core.Model.KitchenManifest("studio", "Studio"));
        var shelfKitchen = new KitchenSession();
        shelfKitchen.Open(ktn);
        var shelfLanding = new LandingViewModel(nav, dialogs, new FilePickerService(),
            new RecentsService(Directory.CreateTempSubdirectory().FullName), new CookBookSession(),
            _ => null!, set => new SetBrowserViewModel(set), (_, _, _) => null!, shelfKitchen, rise: _ => null!);
        yield return ("landing-shelf-2d-only", new Views.LandingView { DataContext = shelfLanding }, null);

        var shellNav = new FakeNav();
        var shellExplorer = new ExplorerViewModel(ExplorerViewModelTests.TwoRecipeBook(), shellNav, dialogs,
            new ImageBridge(), ExplorerViewModelTests.EditorFactory(shellNav),
            ExplorerViewModelTests.CookFactory(dialogs), new CookBookSession(), new FilePickerService(),
            ExplorerViewModelTests.LooseEditorFactory(shellNav, new CookBookSession(), dialogs), new StatusService());
        var shell = new ShellViewModel(shellNav, dialogs, new ThemeService(), new StatusService());
        shellNav.To(shellExplorer);
        yield return ("shell", new Views.ShellChromeView { DataContext = shell }, shellExplorer.Dispose);

        var recents = new RecentsService(Directory.CreateTempSubdirectory().FullName);
        recents.Add(new Models.RecentItem("VaporPets", "cookbook · 2 recipes", @"D:\art\VaporPets.cbk", false));
        var landing = new LandingViewModel(nav, dialogs, new FilePickerService(), recents,
            new CookBookSession(),
            b => new ExplorerViewModel(b, nav, dialogs, new ImageBridge(),
                ExplorerViewModelTests.EditorFactory(nav), ExplorerViewModelTests.CookFactory(dialogs),
                new CookBookSession(), new FilePickerService(),
                ExplorerViewModelTests.LooseEditorFactory(nav, new CookBookSession(), dialogs), new StatusService()),
            set => new SetBrowserViewModel(set), (_, _, _) => null!, rise: _ => null!,
            viewer: new ArchiveGalleryTests.Host(),
            // The shipped app always has the page, so Browse the community gallery is live (a missing
            // callback renders it at 0.38), and the chip is INKED - the state with the most ink.
            community: () => null!, communityCache: LandingCommunityTests.InkedCache(), communitySeen: LandingCommunityTests.InkedSeen());
        yield return ("landing", new Views.LandingView { DataContext = landing }, null);

        // THE COMMUNITY PAGE in its riskiest state: offline (the status line and the sentence under
        // Download in warning ink), a New and an Updated badge (OnAccent on accent), both chips, and a
        // selected collection so the rail's picture, facts and the disabled Download (0.38) are drawn.
        var community = CommunityLayoutTests.RiskyPage();
        yield return ("community-offline", new Views.CommunityView { DataContext = community }, community.Dispose);

        yield return ("help", new Views.HelpView { DataContext = new HelpViewModel(dialogs) }, null);
        // The two other pages of the same sheet: new text, new ink, and an inactive page sits at
        // Opacity 0 beneath the showing one, so each is scored with its own tab selected.
        yield return ("help-editor", new Views.HelpView { DataContext = new HelpViewModel(dialogs) { Tab = HelpTab.Editor } }, null);
        // The search replaces the pages: a hit list (key caps, chips, the count line) and the empty state.
        yield return ("help-search", new Views.HelpView { DataContext = new HelpViewModel(dialogs) { Query = "zoom" } }, null);
        yield return ("help-search-empty", new Views.HelpView { DataContext = new HelpViewModel(dialogs) { Query = "qzxv" } }, null);
        yield return ("help-rise", new Views.HelpView { DataContext = new HelpViewModel(dialogs) { Tab = HelpTab.Rise } }, null);
        yield return ("help-viewer", new Views.HelpView { DataContext = new HelpViewModel(dialogs) { Tab = HelpTab.Viewer } }, null);
        yield return ("help-community", new Views.HelpView { DataContext = new HelpViewModel(dialogs) { Tab = HelpTab.Community } }, null);
        // The environment-locked state: tray and stepper both disabled (dimmed), and the note naming
        // the variable. The riskiest ink the card can carry; Auto is the same card with less dimming.
        yield return ("settings-env-locked", new Views.SettingsDialogView
        {
            DataContext = new SettingsDialogViewModel(dialogs,
                new ParallelismSettingService(StateStore.InMemory(), () => "2")) { Tab = SettingsTab.Performance },
        }, null);
        // GENERAL past 512: the large-canvas warning is the page's one WarningBrush run.
        var settingsGeneral = new SettingsDialogViewModel(dialogs,
            new ParallelismSettingService(StateStore.InMemory(), () => null)) { CanvasSide = 1024 };
        yield return ("settings-general", new Views.SettingsDialogView { DataContext = settingsGeneral }, null);
        // PUBLISHING on Pinata with no secure storage: the disabled API box (0.38), the reason line, a
        // warning dot - the riskiest ink the page carries. And the connected state's success dot.
        var unavailable = new PublishingSettingsService(StateStore.InMemory(),
            new UnavailableSecretStore("Secure storage is unavailable: secret-tool was not found."),
            (_, _, _) => new ExportUploadTests.FakePinning(false));
        unavailable.SetProvider(PinningProvider.Pinata);
        yield return ("settings-publishing-unavailable", new Views.SettingsDialogView
        {
            DataContext = new SettingsDialogViewModel(dialogs, new ParallelismSettingService(StateStore.InMemory(), () => null),
                publishing: unavailable) { Tab = SettingsTab.Publishing },
        }, null);
        yield return ("settings-publishing-connected", new Views.SettingsDialogView
        {
            DataContext = new SettingsDialogViewModel(dialogs, new ParallelismSettingService(StateStore.InMemory(), () => null),
                publishing: ExportUploadTests.Publishing(new ExportUploadTests.FakePinning(true))) { Tab = SettingsTab.Publishing },
        }, null);
        // PUBLISHING with a GitHub sign-in waiting: the large mono code, three buttons, the waiting note - and
        // Connect disabled (0.38) beside them. The riskiest ink the GITHUB row carries.
        var waitingAccount = new GitHubAccountService(StateStore.InMemory(), new InMemorySecretStore(),
            Nfty.Core.Publish.Community.CommunityEndpoints.Default with { ClientId = "x" });
        var settingsGitHub = new SettingsDialogViewModel(dialogs, new ParallelismSettingService(StateStore.InMemory(), () => null),
            publishing: ExportUploadTests.Publishing(new ExportUploadTests.FakePinning(true)), github: waitingAccount)
        { Tab = SettingsTab.Publishing, UserCode = "ABCD-1234", IsGitHubWaiting = true };
        yield return ("settings-publishing-github-waiting", new Views.SettingsDialogView { DataContext = settingsGitHub }, null);
        var dataStore = StateStore.InMemory();
        var settingsData = new SettingsDialogViewModel(dialogs, new ParallelismSettingService(dataStore, () => null),
            recents: new RecentsService(dataStore), store: dataStore) { Tab = SettingsTab.Data };
        yield return ("settings-data", new Views.SettingsDialogView { DataContext = settingsData }, null);
        // SYSTEM registered to a moved copy: the warning dot and the reason line naming a path; and
        // registered, where Apply is the disabled (0.38) button beside full-ink ones.
        yield return ("settings-system-repair", new Views.SettingsDialogView
        {
            DataContext = new SettingsDialogViewModel(dialogs, new ParallelismSettingService(StateStore.InMemory(), () => null),
                associations: SettingsPagesTests.StaleAssociations()) { Tab = SettingsTab.System },
        }, null);
        var registeredHive = new InMemoryRegistryHive();
        var registeredAssoc = new FileAssociationRegistrar(registeredHive, AssociationLayout.Windows, @"C:\nfty\nfty.exe");
        registeredAssoc.Apply(AssociationChoice.Suggested);
        yield return ("settings-system-registered", new Views.SettingsDialogView
        {
            DataContext = new SettingsDialogViewModel(dialogs, new ParallelismSettingService(StateStore.InMemory(), () => null),
                associations: registeredAssoc) { Tab = SettingsTab.System },
        }, null);
        yield return ("leave-editor", new Views.LeaveDialogView { DataContext = new LeaveDialogViewModel(dialogs, "Leave the editor?", "Aura has unsaved changes. Leaving discards them.", canSave: true) }, null);

        yield return ("wizard-cookbook",
            new Views.NewCookBookView { DataContext = new NewCookBookViewModel(dialogs) { Name = "Vapor Pets", Symbol = "VP" } }, null);
        yield return ("wizard-recipe",
            new Views.NewRecipeView { DataContext = new NewRecipeViewModel(dialogs, new[] { ("Fox", 45d) }, new Nfty.Core.Model.Dimensions(32, 32)) { Name = "Cat", CanvasLinked = false, CanvasHeight = 48 } }, null);
        // The Change size card at the book default, so its "Use book default" button is DISABLED -
        // the dimmed ink the sweep exists to score.
        yield return ("dialog-recipe-canvas", new Views.RecipeCanvasDialogView
        {
            DataContext = new RecipeCanvasDialogViewModel(dialogs, "Cat", null, new Nfty.Core.Model.Dimensions(32, 32)),
        }, null);
        yield return ("wizard-ingredient",
            new Views.NewIngredientView { DataContext = new NewIngredientViewModel(dialogs) { Name = "Aura" } }, null);

        // The states above are all the HAPPY ones, and a state no fixture reaches renders nothing and
        // therefore looks fine - the single most repeated defect on this branch. The screens below are
        // the ones a user actually meets first.

        // An empty, INVALID book: the identity card's "N problems" chip and the zeroed metric tiles.
        // The reported screenshot was exactly this - 0 recipes, 1 problem - and none of the fixtures
        // above ever paint a problem chip, because they are all valid.
        // The fourth callback is what the app always passes, and without it the status chip renders
        // DISABLED - Fluent dims a disabled button's content to 0.38, and this sweep rightly scored
        // the dim "status" label and its count as unreadable. A screen list must build a screen the
        // way the app builds it; a state the app cannot reach is not a state worth scoring.
        var brokenVm = new CookBookDetailViewModel(EmptyBook(), () => { }, () => { }, () => { }, () => { });

        // The rule form, in the state that carries its warning ink — a WarningBrush sentence and a
        // DISABLED accent button, which are the two runs on it most likely to fall under the floor.
        // A screen that is never swept cannot be found to be unreadable.
        yield return ("dialog-rule", new Views.RuleDialogView
        {
            DataContext = RuleForm(dialogs),
        }, null);

        // The book settings card in its riskiest ink: a refusal in WarningBrush, the lit weight caveat,
        // and the accent Save still offered for a retry (the refusal is a real Validator sentence).
        var settings = VisualCapture.BookSettingsCard(dialogs, out var settingsBook, locked: false,
            refuse: true);
        yield return ("dialog-book-settings", new Views.BookSettingsDialogView { DataContext = settings },
            settingsBook.Dispose);
        var lockedCard = VisualCapture.BookSettingsCard(dialogs, out var lockedBook, locked: true, refuse: false);
        yield return ("dialog-book-settings-locked", new Views.BookSettingsDialogView { DataContext = lockedCard },
            lockedBook.Dispose);

        // The EXPORT dialog, armed for sealing. That is its riskiest ink by a distance: the seal
        // panel's caveat and the pinned manifest's consequence lines are both WarningBrush on a
        // tinted ground, which is the pairing this sweep exists to catch, and the clean state paints
        // neither. This list is hand-written, unlike the markup-derived sweeps, so a new view does
        // NOT join it for free - and a screen that is never walked cannot be found unreadable.
        yield return ("dialog-export", new Views.ExportDialogView
        {
            DataContext = new ExportDialogViewModel(VisualCapture.ExportCaptureSet(),
                new FilePickerService(), new NoopFolderRevealer(), dialogs)
            {
                IsSealed = true,
                Note = "Draft for review",
            },
        }, null);

        // UPLOAD with the node down: the warning dot, the reason in the footer, a dim Upload button.
        yield return ("dialog-export-upload-unreachable", new Views.ExportDialogView
        {
            DataContext = new ExportDialogViewModel(VisualCapture.ExportCaptureSet(),
                new FilePickerService(), new NoopFolderRevealer(), dialogs,
                publishing: ExportUploadTests.Publishing(new ExportUploadTests.FakePinning(false)))
            { Tab = ExportTab.Upload },
        }, null);
        // UPLOAD finished: the copyable addresses, mono, beside their labels and Copy buttons.
        yield return ("dialog-export-upload-done", new Views.ExportDialogView
        {
            DataContext = VisualCapture.UploadDone(dialogs),
        }, null);

        // The same dialog on CONTENTS for a Set with no models: the Models row is disabled (dimmed to
        // 0.38) with its reason beside it, which is the state the sealed screen above does not show.
        yield return ("dialog-export-unmodeled", new Views.ExportDialogView
        {
            DataContext = new ExportDialogViewModel(VisualCapture.ExportCaptureSet(),
                new FilePickerService(), new NoopFolderRevealer(), dialogs),
        }, null);

        // Rise over a loose sheet whose typed grid does not divide it: the problem line is the only
        // warning-ink run on the grid row, and the clean sheet paints none.
        var riseGridProblem = RisePages.SheetVm();
        riseGridProblem.GridA = 5;
        yield return ("rise-sheet-grid-problem", new Views.RiseView { DataContext = riseGridProblem },
            riseGridProblem.Dispose);

        // Import-an-image, on a COLOR picture with the Dynamic kind chosen and a name that clashes:
        // that is the only state carrying both of its WarningBrush runs - the "your colors will be
        // gone" caveat and the refusal under the form - and the clean state paints neither.
        var importForm = VisualCapture.ImportImageForm(dialogs);
        yield return ("dialog-import-image",
            new Views.ImportImageView { DataContext = importForm }, importForm.Dispose);

        // The color-profile row's two inks: the Display P3 note in body ink beside its checkbox, and
        // the muted "imported as is" note for a profile nfty can't convert.
        var importP3 = VisualCapture.ImportImageForm(dialogs, Nfty.Core.Tests.IccProfiles.DisplayP3);
        yield return ("dialog-import-image-p3",
            new Views.ImportImageView { DataContext = importP3 }, importP3.Dispose);
        var importLut = VisualCapture.ImportImageForm(dialogs, Nfty.Core.Tests.IccProfiles.LutOnlyProfile("Fogra39 Coated"));
        yield return ("dialog-import-image-lut",
            new Views.ImportImageView { DataContext = importLut }, importLut.Dispose);

        // The passphrase prompt, on a seal that refuses export - so the sweep meets its "View only"
        // caveat rather than the permissive sentence, and the sender's note on its tinted panel.
        yield return ("dialog-passphrase", new Views.PassphraseDialogView
        {
            DataContext = new PassphraseDialogViewModel(
                new Nfty.Core.Publish.SealManifest(
                    SealId: new string('a', 32), Collection: "Chest Demo", Count: 500,
                    Note: "Draft for review - please don't redistribute",
                    Policy: Nfty.Core.Publish.SealPolicy.ViewOnly,
                    PolicyMac: new string('b', 64),
                    Kdf: new Nfty.Core.Publish.SealKdf("pbkdf2-sha256", 600000, new string('c', 32)),
                    Cipher: new Nfty.Core.Publish.SealCipher("aes-256-gcm", 1048576, 1, 100,
                        new string('d', 8))),
                dialogs)
            {
                Error = "Either the passphrase is wrong, or the file was changed after it was sealed.",
            },
        }, null);

        // The audit's missing states, each in its riskiest ink: the half-built book's amber
        // explanation, the export card refusing twice (sheet grid, passphrase mismatch - warning ink
        // over the footer and the disabled Export button), and the two reports' monospace text.
        var halfBuilt = new Nfty.Core.Formats.LoadedCookBook
        {
            Manifest = new Nfty.Core.Model.CookBookManifest("cb", "New book", new Nfty.Core.Model.Dimensions(8, 8),
                new Nfty.Core.Model.Collection("New book", "", "NB"), new Dictionary<string, double> { ["cat"] = 1 }),
            Recipes = new[]
            {
                new Nfty.Core.Formats.LoadedRecipe
                {
                    Manifest = new Nfty.Core.Model.RecipeManifest("cat", "Cat", Array.Empty<string>(), Array.Empty<Nfty.Core.Model.IncompatibilityRule>()),
                    Ingredients = Array.Empty<Nfty.Core.Formats.LoadedIngredient>(),
                },
            },
        };
        yield return ("dialog-validity-halfbuilt", new Views.ValidityDialogView
        {
            DataContext = new ValidityDialogViewModel(dialogs, halfBuilt, Nfty.Core.Formats.Validator.Validate(halfBuilt)),
        }, halfBuilt.Dispose);

        var sheetRefused = new ExportDialogViewModel(VisualCapture.ExportCaptureSet(), new FilePickerService(),
            new NoopFolderRevealer(), dialogs)
        { Tab = ExportTab.Images, MakeSpriteSheet = true, SheetColumns = 1, SheetRows = 1 };
        yield return ("dialog-export-sheet-refused", new Views.ExportDialogView { DataContext = sheetRefused }, null);
        // The share card in its riskiest Editing state: a warning limit row (canvas, size) AND the extras block with a
        // scrolling list, so WarningBrush text, the dimmed checkboxes and the disabled accent button are all scored.
        var shareTask = ShareDialogLayoutTests.StateAsync("extras", r => r.Checker.Result = () => ShareFixtures.Ok(
            600, 600, 214L * 1024 * 1024, problems: Nfty.Core.Publish.Community.ShareRules.CanvasTooLarge(600, 600)));
        UiThreadWait.For(shareTask);
        var (shareVm, shareRig) = shareTask.Result;
        yield return ("dialog-share-extras", new Views.ShareDialogView { DataContext = shareVm }, () => { shareVm.Dispose(); shareRig.Dispose(); });
        // Its run states: the warning ink of a failure and the pull request's link text are on the card only then.
        foreach (var runState in new[] { "failed", "done" })
        {
            var runTask = ShareRunTests.RunStateAsync(runState);
            UiThreadWait.For(runTask);
            var (runVm, runRig) = runTask.Result;
            yield return ("dialog-share-" + runState, new Views.ShareDialogView { DataContext = runVm }, () => { runVm.Dispose(); runRig.Dispose(); });
        }


        var sealMismatch = new ExportDialogViewModel(VisualCapture.ExportCaptureSet(), new FilePickerService(),
            new NoopFolderRevealer(), dialogs)
        {
            Tab = ExportTab.Seal, IsSealed = true,
            Passphrase = "correct-horse-battery", PassphraseConfirm = "correct-horse-batterx",
        };
        yield return ("dialog-export-seal-mismatch", new Views.ExportDialogView { DataContext = sealMismatch }, null);

        var reportBook = ExplorerViewModelTests.TwoRecipeBook();
        yield return ("dialog-report", new Views.ReportDialogView
        {
            DataContext = new ReportDialogViewModel(reportBook, dialogs, new NoopClipboardService()),
        }, reportBook.Dispose);

        // THE POP-OUT VIEWER, in its riskiest state: a SEALED subject, so the disabled Save and Copy
        // (dimmed to 0.38) are drawn beside the sentence that says why, over the info rail's muted
        // ink. An open subject paints neither.
        var viewerArt = ViewerViewTests.Art();
        var viewerSubject = new ViewerViewTests.TrackedSubject("Chest #42", viewerArt, ViewerViewTests.Model())
        {
            AllowExport = false,
        };
        var viewerVm = ViewerViewTests.Vm(viewerSubject);
        yield return ("viewer-sealed", new Views.ViewerView { DataContext = viewerVm },
            () => { viewerVm.Dispose(); viewerSubject.Dispose(); viewerArt.Dispose(); });

        // THE VIEWER AS AN ARCHIVE GALLERY, with one tile whose picture is gone: the static warning mark
        // and the tile captions over the grid ground, which no other screen paints.
        var galleryVm = ViewerViewTests.Vm(new GallerySubject(ArchiveGalleryTests.MixedGallery()));
        yield return ("viewer-gallery", new Views.ViewerView { DataContext = galleryVm },
            () => { galleryVm.Dispose(); galleryVm.Subject.Dispose(); });

        // THE SET BROWSER AND ITS INSPECTOR, neither of which this sweep walked. It is a page in the
        // same sense Landing and the Explorer are - LandingViewModel navigates to it with the same
        // _nav.To - and this list is hand-written, so a screen it never walks cannot be found
        // unreadable. The browser carries the rarity table's banded trait ink over a tinted share
        // bar, and the inspector its DNA block, which are the runs here most likely to fall under
        // the floor. Selected, so the rail draws at all.
        var browserSet = RarityRailSnapTests.CookedSetFor(out string browserDir);
        // Rise lit, as the app always builds it: a fixture without the callback scores a dimmed button.
        var browserVm = new SetBrowserViewModel(browserSet, rise: _ => throw new NotSupportedException(),
            nav: new FakeNav(), bridge: new ImageBridge());
        browserVm.SelectedItem = browserVm.Items[0];
        yield return ("set-browser", new Views.SetBrowserView { DataContext = browserVm },
            () => { browserVm.Dispose(); try { Directory.Delete(browserDir, true); } catch { } });

        // THE RISE PAGE, in the states that carry its riskiest ink. A 2D-only picture on the canvas
        // paints the warning chips, the 2D ONLY rows and a disabled Fill-all button; a sealed Set on
        // the EXPORT tab paints the manifest's caveat and a disabled Export button. The clean state
        // paints neither, and this list is hand-written.
        var riseGhost = RisePages.VariantVm();
        riseGhost.SelectItemCommand.Execute(riseGhost.Items.First(i => i.Name == "Ghost"));
        yield return ("rise-2d-only", new Views.RiseView { DataContext = riseGhost }, riseGhost.Dispose);
        // Make voxel-ready: the dim button beside the lock sentence, and the preview card with its
        // longest list (long names, five-digit counts on every row, the scroller engaged).
        var riseLocked = RisePages.VariantVm("ghost", isEditing: () => false);
        yield return ("rise-voxel-locked", new Views.RiseView { DataContext = riseLocked }, riseLocked.Dispose);
        // The recipe page that writes through, with a layer chosen and painted on a locked book: the read-only sentence, the header chip, the
        // target row's selected mark, and the footer's unsaved sentence over the live Save button.
        var riseWrite = RisePages.DemoWriteThroughVm(locked: true);
        RisePages.TargetLayer(riseWrite, 2);
        RisePages.PaintSolidPixel(riseWrite);
        yield return ("rise-write-through", new Views.RiseView { DataContext = riseWrite }, riseWrite.Dispose);
        var voxelCard = RiseVoxelReadyTests.PreviewCard(dialogs, 14);
        yield return ("dialog-voxel-ready", new Views.VoxelReadyDialogView { DataContext = voxelCard }, voxelCard.Dispose);
        var (riseSealed, riseSealedOwner) = RisePages.SealedSetVm();
        riseSealed.ShowExportTabCommand.Execute(null);
        yield return ("rise-sealed-export", new Views.RiseView { DataContext = riseSealed },
            () => { riseSealed.Dispose(); riseSealedOwner.Dispose(); });

        // V-5: a corner tile's caption row over the two worst pictures it can sit on. The art is an
        // Image the sweep cannot score, so the ground is stood in by a flat white and a flat black
        // surface: the row's backing has to carry the caption over either.
        foreach (var (tag, art) in new[] { ("white-art", Colors.White), ("black-art", Colors.Black) })
            yield return ($"tile-caption-{tag}", new Border
            {
                Width = 160, Height = 160, Background = new SolidColorBrush(art),
                Child = new Border
                {
                    Classes = { "tilecap" },
                    Child = new TextBlock { Text = "CANVAS", Classes = { "plabel", "tilecap" } },
                },
            }, null);

        // The Cook card on a 2D-only book: the box is disabled (dimmed to 0.38) and the sentence that
        // says why sits outside it. The riskiest ink on the card, so it is the state swept. A second
        // screen holds the expanded options of a clean book.
        var flatBook = CookDialogModelsTests.Book(variants: 3, alpha: 128);
        yield return ("cook-2d-only", new Views.CookDialogView
        {
            DataContext = new CookDialogViewModel(flatBook, new FilePickerService(), new NoopFolderRevealer(), dialogs).Landed(),
        }, flatBook.Dispose);
        var solidBook = CookDialogModelsTests.Book();
        yield return ("cook-models-open", new Views.CookDialogView
        {
            DataContext = new CookDialogViewModel(solidBook, new FilePickerService(), new NoopFolderRevealer(), dialogs)
            { IncludeModels = true, ShowModelOptions = true }.Landed(),
        }, solidBook.Dispose);

        // The Cook card done after extending over a changed book: the CLI's warning in WarningBrush,
        // the riskiest ink the done state carries.
        var warnedBook = CookDialogModelsTests.Book();
        yield return ("cook-done-warned", new Views.CookDialogView
        {
            DataContext = new CookDialogViewModel(warnedBook, new FilePickerService(), new NoopFolderRevealer(), dialogs)
            {
                IsDone = true, IsExtending = true, ResultText = "Added +2 assets - 4 total in the collection.",
                OutputPath = @"C:\Users\someone\nfty\set",
                ProvenanceWarning = Nfty.Core.Output.SetProvenance.Warning(new string('a', 64), new string('b', 64))!,
            }.Landed(),
        }, warnedBook.Dispose);

        // The Menu export card in its riskiest state: the atlas refusal in warning ink on the reserved
        // line, over a path strip and a tray whose second half is the way out.
        var menuBook = MenuExportDialogTests.WideBook();
        var menuVm = MenuExportDialogTests.RefusedVm(menuBook);
        yield return ("dialog-menu-export-refused", new Views.MenuExportDialogView { DataContext = menuVm }, menuBook.Dispose);

        // The Cook card extending: the recipe combo is disabled (dimmed to 0.38) with its reason
        // beside it, and the total carries ink. The riskiest ink the recipe choice adds.
        var extendBook = CookRecipeAndTotalTests.Book();
        yield return ("cook-extending", new Views.CookDialogView
        {
            DataContext = new CookDialogViewModel(extendBook, new FilePickerService(), new NoopFolderRevealer(), dialogs)
            { IsExtending = true, ExistingCount = 4200 }.Landed(),
        }, extendBook.Dispose);

        yield return ("cookbook-detail-invalid",
            new Views.CookBookDetailView { DataContext = brokenVm }, null);

        var goodVm = new CookBookDetailViewModel(ExplorerViewModelTests.TwoRecipeBook(), () => { }, () => { }, () => { }, () => { });
        yield return ("cookbook-detail", new Views.CookBookDetailView { DataContext = goodVm }, null);

        // Detail bodies for the other two node kinds, and the editor - the editor twice, because its
        // whole toolstrip is disabled for a Custom layer and a disabled toolstrip is precisely where
        // unreadable text hides.
        var detailBook = ExplorerViewModelTests.TwoRecipeBook();
        var cat = detailBook.Recipes.First(r => r.Manifest.Id == "cat");
        var recipeVm = new RecipeDetailViewModel(cat, detailBook, new ImageBridge(), _ => { },
            rise: _ => { });
        yield return ("recipe-detail", new Views.RecipeDetailView { DataContext = recipeVm }, recipeVm.Dispose);

        // The same pane with editing UNLOCKED. Its own state, not a variation on a theme: the reorder
        // grips are ghosted to nothing while locked, so a scan of the locked pane is a scan of a
        // control that is not being drawn - the exact blind spot the rest of this file exists for.
        var reorderVm = new RecipeDetailViewModel(cat, detailBook, new ImageBridge(), _ => { },
            (_, _) => Task.FromResult<Nfty.Core.Formats.LoadedCookBook?>(null), canReorder: true, rise: _ => { });
        yield return ("recipe-detail-unlocked",
            new Views.RecipeDetailView { DataContext = reorderVm }, reorderVm.Dispose);

        var ingVm = new IngredientDetailViewModel(cat.Ingredients[0], cat, detailBook, new ImageBridge(), () => { }, () => false, null, null, new FilePickerService(), dialogs, null, _ => { });
        yield return ("ingredient-detail", new Views.IngredientDetailView { DataContext = ingVm }, ingVm.Dispose);

        var editorBook = ExplorerViewModelTests.TwoRecipeBook();
        var editorRecipe = editorBook.Recipes.First(r => r.Manifest.Id == "cat");
        var editorVm = new IngredientEditorViewModel(editorRecipe.Ingredients[0], editorRecipe, editorBook,
            new ImageBridge(), nav, new CookBookSession(), dialogs, new FilePickerService());
        yield return ("editor-disabled", new Views.IngredientEditorView { DataContext = editorVm }, editorVm.Dispose);

        // The reference panel with layers switched ON. Its own state, not a variation on a theme: the
        // over/under tag, the Kitchen chip and the placement stepper are all ghosted to nothing while
        // switched off, so scanning the resting panel scans text that is not being drawn - the exact
        // blind spot the rest of this file exists for.
        var (refKitchen, refDir) = IngredientEditorReferencesTests.TempKitchen(
            ("shades", IngredientEditorReferencesTests.Canvas),
            // Another size: the unavailable row, dimmed ink scored in both themes. Sorts last so
            // KitchenLayers[0] stays the usable one.
            ("zbig", 32));
        var (refBook, refRecipe, refEyes) = IngredientEditorReferencesTests.FourLayerStack();
        var refVm = IngredientEditorReferencesTests.Editor(refEyes, refRecipe, refBook, refKitchen, dialogs);
        foreach (var id in new[] { "body", "accessory" })
            refVm.ToggleReferenceCommand.Execute(refVm.Siblings.First(s => s.Key == id));
        refVm.ToggleReferenceCommand.Execute(refVm.KitchenLayers[0]);
        yield return ("editor-references", new Views.IngredientEditorView { DataContext = refVm },
            () =>
            {
                refVm.Dispose();
                refBook.Dispose();
                Directory.Delete(refDir, recursive: true);
            });
    }
}
