using System.IO;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Models;
using Nfty.App.Services;
using Nfty.Core;
using Nfty.Core.Demo;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;

namespace Nfty.App.ViewModels;

/// <summary>The pre-open default screen: Create/Open groups plus a Recent list. Open/Import read a
/// real archive off disk and hand it to the <see cref="ICookBookSession"/>, then navigate into the
/// Explorer; Open .set reads a cooked Set and navigates to the Set browser; the Kitchen actions
/// open, create and leave a workspace through the <see cref="IKitchenSession"/>. Every action here
/// is wired — the summary described New Kitchen and Open-recent as stubs for some time after both
/// had shipped, which is the sort of comment that makes a reader distrust the rest of the file.</summary>
public partial class LandingViewModel : ViewModelBase
{
    [RelayCommand]
    private async Task OpenMetadata()
    {
        if (await _picker.OpenFileAsync("Item metadata · choose an archive, set.json or item",
            ".cbk", ".rcp", ".igt", ".set", ".json") is not {} path) return;
        try
        {
            var editor = Path.GetExtension(path).ToLowerInvariant() is ".json" or ".set" ? null :
                await BusyViewModel.RunAsync(_dialogs, "Opening metadata", Path.GetFileName(path),
                    (_, _) => Task.Run(() => new ItemMetadataService(path)));
            using var dialog = new ItemMetadataDialogViewModel(path, editor, _dialogs, _picker, _bridge, _publishing);
            var answer = _dialogs.ShowAsync<object>(dialog);
            if (editor is null) await dialog.Inspect();
            await answer;
        }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not open metadata", ErrorText.For(ex)); }
    }
    private readonly IPublishingSettings? _publishing;
    private readonly INavigationService _nav;
    private readonly IDialogService _dialogs;
    private readonly IFilePickerService _picker;
    private readonly IRecentsService _recents;
    private readonly ICookBookSession _session;
    private readonly Func<LoadedCookBook, ExplorerViewModel> _explorerFactory;
    private readonly Func<LoadedSet, SetBrowserViewModel> _setBrowserFactory;
    private readonly Func<LoadedIngredient, LoadedCookBook, string, IngredientEditorViewModel> _looseEditorFactory;
    private readonly IKitchenSession? _kitchen;
    private readonly LooseCreation _loose;
    private readonly IStateStore? _store;
    private readonly IAppSettings? _settings;

    /// <summary>The side a new canvas starts at: the Settings card's choice, else the built-in default.</summary>
    private int CanvasSide => _settings?.DefaultCanvasSide ?? CanvasAdvice.DefaultSide;
    private readonly Func<Nfty.App.Rise.RiseSource, RiseViewModel>? _rise;
    private readonly IStatusService? _status;
    private readonly IViewerHost? _viewer;
    private readonly Func<IEnumerable<string>>? _bookCandidates;
    private readonly IImageBridge _bridge;
    private readonly IParallelismSetting? _threads;
    private readonly Func<CommunityViewModel>? _community;
    private readonly ICommunityCache? _communityCache;
    private readonly ICommunitySeen? _communitySeen;

    /// <summary>Read at the START of each operation, so a change on the Settings card applies to the next open.</summary>
    private Parallelism Threads => _threads?.Current ?? Parallelism.Default;

    /// <summary>A snapshot, not the service's live list: bindings short-circuit when a property
    /// returns the same instance, so returning the live list would make OnPropertyChanged inert and
    /// a removed row would stay on screen.</summary>
    public IReadOnlyList<RecentItem> Recents => _recents.Items.ToArray();

    /// <summary>Drives the first-run empty state. Without it the whole right half of the start
    /// screen is blank on a fresh install, which reads as a failed load rather than as "no history
    /// yet".</summary>
    public bool HasNoRecents => Recents.Count == 0;

    /// <summary>Builds the start screen.</summary>
    /// <param name="nav">The page stack.</param>
    /// <param name="dialogs">The dialog layer.</param>
    /// <param name="picker">Chooses files to open, import or create.</param>
    /// <param name="recents">The persisted Recent list.</param>
    /// <param name="session">Takes ownership of whatever is opened.</param>
    /// <param name="explorerFactory">Opens a CookBook in the Explorer.</param>
    /// <param name="setBrowserFactory">Opens a cooked Set in the browser.</param>
    /// <param name="looseEditorFactory">Opens a loose Ingredient in the editor.</param>
    /// <param name="kitchen">The workspace session; null leaves the Kitchen actions unavailable.</param>
    /// <param name="store">The <c>.nfty</c> store, used only to find a folder the demo CookBook can
    /// be unpacked into. Null falls back to a temp folder, which is what keeps a test that opens the
    /// demo off the developer's own build output.</param>
    /// <param name="rise">Builds the Rise page over a source. Null where Rise is not offered, which
    /// disables <c>Rise an asset…</c> rather than hiding it.</param>
    /// <param name="status">Where the page's opening line and the grid note are said.</param>
    /// <param name="bridge">Makes the Rise rail's thumbnails; the shipped bridge when null.</param>
    /// <param name="threads">The worker-thread setting, read at the start of each open; null runs at the default.</param>
    /// <param name="viewer">Where Open in viewer shows its subject; null leaves that button dim.</param>
    /// <param name="bookCandidates">CookBook paths the app can name, so a Set shown in the viewer can show its model.</param>
    /// <param name="settings">Where a new CookBook's or Ingredient's starting canvas comes from; null starts at 32.</param>
    /// <param name="community">Builds the Community page; null leaves Browse the community gallery dim.</param>
    /// <param name="communityCache">The gallery cache; only its CACHED list is read here, never the network.</param>
    /// <param name="communitySeen">Counts the cached entries the reader has not looked at.</param>
    /// <param name="publishing">Pinning destination for reviewed public metadata exports.</param>
    public LandingViewModel(INavigationService nav, IDialogService dialogs,
        IFilePickerService picker, IRecentsService recents, ICookBookSession session,
        Func<LoadedCookBook, ExplorerViewModel> explorerFactory,
        Func<LoadedSet, SetBrowserViewModel> setBrowserFactory,
        Func<LoadedIngredient, LoadedCookBook, string, IngredientEditorViewModel> looseEditorFactory,
        IKitchenSession? kitchen = null, IStateStore? store = null,
        Func<Nfty.App.Rise.RiseSource, RiseViewModel>? rise = null, IStatusService? status = null,
        IImageBridge? bridge = null, IParallelismSetting? threads = null,
        IViewerHost? viewer = null, Func<IEnumerable<string>>? bookCandidates = null,
        IAppSettings? settings = null, Func<CommunityViewModel>? community = null,
        ICommunityCache? communityCache = null, ICommunitySeen? communitySeen = null, IPublishingSettings? publishing = null)
    {
        _publishing = publishing;
        _community = community; _communityCache = communityCache; _communitySeen = communitySeen;
        _settings = settings;
        _viewer = viewer; _bookCandidates = bookCandidates;
        _threads = threads;
        _rise = rise; _status = status; _bridge = bridge ?? new ImageBridge();
        _nav = nav; _dialogs = dialogs; _picker = picker; _recents = recents;
        _session = session; _explorerFactory = explorerFactory; _setBrowserFactory = setBrowserFactory;
        _looseEditorFactory = looseEditorFactory;
        _kitchen = kitchen;
        _loose = new LooseCreation(dialogs, picker, kitchen);
        // Cleared from Settings while this screen is showing: the list redraws from the service.
        _recents.Changed += () =>
        {
            OnPropertyChanged(nameof(Recents));
            OnPropertyChanged(nameof(HasNoRecents));
        };
        _store = store;
        // Before the Changed subscription below, which loads it.
        KitchenShelf = new KitchenShelfViewModel(OpenKitchenCard);

        // The Kitchen can change from under this screen — NewKitchen and OpenKitchen both alter it,
        // and so does anything that closes one — so the row that names it, and CloseKitchen's own
        // availability, follow the session rather than a snapshot taken at construction.
        if (_kitchen is not null)
            _kitchen.Changed += () =>
            {
                OnPropertyChanged(nameof(KitchenName));
                OnPropertyChanged(nameof(HasKitchen));
                CloseKitchenCommand.NotifyCanExecuteChanged();
                LoadShelf();
            };

        LoadShelf();
    }

    /// <summary>
    /// The workspace shelf: the Kitchen's own contents, one row, paged by kind.
    /// </summary>
    /// <remarks>
    /// It exists whether or not a Kitchen is open — the band is a fixed part of this screen, and its
    /// three states swap the ink inside a box that never changes size. That is also what makes the
    /// Kitchen read as something the app always carries rather than something a CookBook has.
    /// </remarks>
    public KitchenShelfViewModel KitchenShelf { get; } = null!;

    /// <summary>Fills the shelf from the open workspace, or empties it when there is none.
    ///
    /// <para>Membership is DISCOVERED rather than recorded, so this re-reads whatever the session
    /// currently holds instead of trying to keep a list in step — the same rule
    /// <c>IKitchenSession.Rescan</c> exists to serve.</para></summary>
    private void LoadShelf()
    {
        var contents = _kitchen?.Current;
        KitchenShelf.Load(contents?.Manifest.Name,
            contents is null ? Array.Empty<KitchenCard>() : KitchenShelfViewModel.CardsFor(contents));
    }

    /// <summary>Opens whatever a shelf card stands for, through the routes this screen already has:
    /// a CookBook goes to the Explorer, a loose part to its editor. Same dispatch as Import, because
    /// it is the same question — what kind of archive is this?</summary>
    private void OpenKitchenCard(KitchenCard card)
    {
        switch (card.Kind)
        {
            case KitchenItemKind.CookBook: OpenPath(card.Path); break;
            case KitchenItemKind.Ingredient: OpenLooseIngredient(card.Path); break;
            case KitchenItemKind.Recipe: OpenLooseRecipe(card.Path); break;
        }
    }

    [RelayCommand]
    private async Task NewCookBook()
    {
        var wizard = new NewCookBookViewModel(_dialogs, CanvasSide);
        var result = await _dialogs.ShowAsync<NewCookBookViewModel>(wizard);
        if (result is null) return;   // canceled
        if (string.IsNullOrWhiteSpace(result.DerivedId))
        {
            await _dialogs.ShowErrorAsync("Invalid cookbook", "The cookbook needs a name.");
            return;
        }
        string? path;
        try { path = await _picker.SaveFileAsync("Save new cookbook", ".cbk"); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not save", ErrorText.For(ex)); return; }
        if (path is null) return;   // canceled the picker

        var manifest = new CookBookManifest(result.DerivedId, result.Name,
            new Dimensions(result.Width, result.Height),
            new Collection(result.Name, result.Description, result.Symbol),
            new Dictionary<string, double>(),   // no recipes yet
            TargetSupply: result.TargetSupplyOrNull);
        try { CookBookPersistence.WriteNew(path, manifest, Array.Empty<LoadedRecipe>()); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not save", ErrorText.For(ex)); return; }

        OpenPath(path);   // reads it back (fresh hash), session.Open(book, path), → Explorer
    }
    /// <summary>Creates a Kitchen: a .ktn naming the folder it is saved into. The folder becomes the
    /// workspace, so this deliberately picks a FILE location rather than a folder — the user names
    /// the workspace and chooses where it lives in one step, and Kitchen.Create makes the folder if
    /// it is missing.
    ///
    /// This was CanExecute=Never with a "Not wired yet" report for as long as Kitchens were unbuilt,
    /// which was the honest state then and is not now.</summary>
    [RelayCommand(CanExecute = nameof(CanNewKitchen))]
    private async Task NewKitchen()
    {
        string? path;
        try { path = await _picker.SaveFileAsync("New Kitchen", Nfty.Core.Formats.Kitchen.Extension); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not create", ErrorText.For(ex)); return; }
        if (path is null) return;   // canceled

        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(name)) { await _dialogs.ShowErrorAsync("Invalid Kitchen", "The Kitchen needs a name."); return; }

        try
        {
            Nfty.Core.Formats.Kitchen.Create(path,
                new KitchenManifest(DeriveId(name), name));
            _kitchen!.Open(path);
        }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not create", ErrorText.For(ex)); }
    }

    /// <summary>Only offered when a Kitchen session exists to hold the result. Composition supplies
    /// one; a ViewModel constructed without it (some tests) keeps the old disabled behavior rather
    /// than throwing at click time.</summary>
    private bool CanNewKitchen() => _kitchen is not null;

    /// <summary>
    /// Opens an existing Kitchen.
    ///
    /// <para>Without this a Kitchen was a one-session object: <c>IKitchenSession.Open</c> was called
    /// from exactly one place — the CREATE flow — so a workspace made on Monday was unreachable on
    /// Tuesday. The titlebar chip stayed empty and loose saves stopped defaulting into it, with
    /// nothing on screen to explain why.</para>
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanNewKitchen))]
    private async Task OpenKitchen()
    {
        string? path;
        try { path = await _picker.OpenFileAsync("Open Kitchen", Nfty.Core.Formats.Kitchen.Extension); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); return; }
        if (path is null) return;   // canceled

        try { _kitchen!.Open(path); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); }
    }

    /// <summary>Leaves the open Kitchen without opening another. The counterpart to
    /// <see cref="OpenKitchenCommand"/>: a workspace you can enter and never leave is a trap, and
    /// <c>IKitchenSession.Close</c> otherwise had no caller anywhere in the app.</summary>
    [RelayCommand(CanExecute = nameof(HasKitchen))]
    private void CloseKitchen() => _kitchen!.Close();

    /// <summary>The open Kitchen's name, or null. Drives the Landing row that reports which workspace
    /// loose saves will default into — the titlebar chip only exists once a CookBook is open, so
    /// without this the Landing screen could not say which Kitchen was active.</summary>
    public string? KitchenName => _kitchen?.Current?.Manifest.Name;

    /// <summary>Whether a Kitchen is open.</summary>
    public bool HasKitchen => _kitchen?.Current is not null;

    /// <summary>Same rule the wizards derive ids by — now literally the same code.</summary>
    private static string DeriveId(string name) => WizardViewModelBase.DeriveId(name);
    /// <summary>
    /// Landing's "+ Recipe": a loose <c>.rcp</c>, saved and then opened.
    /// </summary>
    /// <remarks>
    /// This used to be <c>_dialogs.ShowAsync&lt;object&gt;(new NewRecipeViewModel(_dialogs))</c> - the
    /// wizard was shown and its result dropped on the floor, so the button collected a name, a
    /// weight and a destination and then did nothing at all. Its sibling "+ Ingredient" beside it
    /// was fully wired, which is what made the gap invisible: the two buttons look the same and only
    /// one of them worked. Found by driving, not by a test - nothing referenced the command.
    ///
    /// Shaped like <see cref="NewIngredient"/> on purpose, including forcing the destination:
    /// Landing has no CookBook open, so "This CookBook" has nothing to add to. The recipe is written
    /// EMPTY and not validated, exactly as the Explorer's own loose branch does it - a fresh recipe
    /// has no layers yet, and the user fills it in the editor next.
    /// </remarks>
    [RelayCommand]
    private async Task NewRecipe()
    {
        var wizard = new NewRecipeViewModel(_dialogs) { Destination = RecipeDestination.LooseKitchen };
        var result = await _dialogs.ShowAsync<NewRecipeViewModel>(wizard);
        if (result is null) return;   // canceled

        if (result.Destination == RecipeDestination.IntoCookBook)
        {
            await _dialogs.ShowErrorAsync("No cookbook open", "Open or create a cookbook, then add recipes from the Explorer.");
            return;
        }

        var path = await _loose.NewRecipeAsync(result);
        if (path is null) return;   // canceled, or refused with an error card

        OpenLooseRecipe(path);
    }
    [RelayCommand]
    private async Task NewIngredient()
    {
        var wizard = new NewIngredientViewModel(_dialogs, CanvasSide) { Destination = RecipeDestination.LooseKitchen };
        var result = await _dialogs.ShowAsync<NewIngredientViewModel>(wizard);
        if (result is null) return;   // canceled

        if (result.Destination == RecipeDestination.IntoCookBook)
        {
            await _dialogs.ShowErrorAsync("No cookbook open", "Open or create a cookbook, then add ingredients from the Explorer.");
            return;
        }
        var path = await _loose.NewIngredientAsync(result);
        if (path is null) return;   // canceled, or refused with an error card

        OpenLooseIngredient(path);   // B1: reads it back + opens the editor with a loose-save path
    }

    [RelayCommand]
    private async Task OpenCookBook()
    {
        var path = await _picker.OpenFileAsync("Open CookBook", ".cbk");
        if (path is null) return;
        OpenPath(path);
    }

    /// <summary>
    /// Opens the demo CookBook that ships inside the app, unpacking it first if it is not already
    /// on disk.
    /// </summary>
    /// <remarks>
    /// <para><b>It is unpacked rather than opened in place.</b> The whole point of the demo is that
    /// it can be edited — added to, reordered, cooked — and an archive read out of the assembly has
    /// nowhere to save back to. So the first "open the demo" writes a real <c>.cbk</c> into a real
    /// folder and every route after that is the ordinary one: the same Explorer, the same edit lock,
    /// the same Recent row, the same Save.</para>
    ///
    /// <para><b>A second open does NOT restore it.</b> <see cref="DemoCookBook.WriteTo"/> leaves an
    /// existing copy alone, so someone who spent an evening in the demo finds their evening still
    /// there. Getting a clean one back is deleting the file, or <c>nfty demo --force</c>.</para>
    ///
    /// <para>It lands in a <c>demo</c> folder BESIDE the app rather than inside <c>.nfty</c>: the
    /// store folder is dot-prefixed because nothing in it is meant for the user to open, and this
    /// file is the one thing here that is. Nowhere writable falls back to the temp folder, which is
    /// worse but is not nothing.</para>
    /// </remarks>
    [RelayCommand]
    private void OpenDemo()
    {
        string path;
        try { path = DemoCookBook.WriteTo(DemoFolder()); }
        catch (Exception)
        {
            // One retry, somewhere that is writable on every platform. A demo that cannot be
            // unpacked beside the app is still worth having in a temp folder.
            try { path = DemoCookBook.WriteTo(VersionedDemoFolder(DemoFallbackRoot)); }
            catch (Exception ex)
            {
                _ = _dialogs.ShowErrorAsync("Could not unpack the demo",
                    $"The demo CookBook could not be written anywhere on this machine. {ErrorText.For(ex)}");
                return;
            }
        }
        OpenPath(path);
    }

    // App-managed demos are versioned; never replace an earlier copy that might contain edits.
    // The CLI demo <directory> argument remains user-selected with its existing no-overwrite semantics.
    internal string DemoFallbackRoot { get; init; } = Path.Combine(Path.GetTempPath(), "nfty-demo");

    private static string VersionedDemoFolder(string root) =>
        Path.Combine(root, FormattableString.Invariant($"v{Schema.Current}"));

    private string DemoFolder() => VersionedDemoFolder(
        _store?.Resolution.Directory is { } dir && Path.GetDirectoryName(dir) is { Length: > 0 } root
            ? Path.Combine(root, "demo")
            : DemoFallbackRoot);

    [RelayCommand]
    private async Task Import()
    {
        var path = await _picker.OpenFileAsync("Import", ".cbk", ".rcp", ".igt");
        if (path is null) return;
        // Same reason as OpenRecent's: a Set folder has no extension to resolve.
        ArchiveKind kind;
        try
        {
            if (File.Exists(Path.Combine(path, SetLayout.ManifestFile)) || Directory.Exists(path) && MarketplaceBundle.IsBundle(path)) { OpenSetPath(path); return; }
            kind = Archives.KindOf(path);
        }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not import", ErrorText.For(ex)); return; }

        if (kind == ArchiveKind.CookBook) { OpenPath(path); return; }
        if (kind == ArchiveKind.Ingredient) { OpenLooseIngredient(path); return; }
        if (kind == ArchiveKind.Recipe) { OpenLooseRecipe(path); return; }
        // A cooked Set is openable with no side effect beyond navigating, so it is OPENED rather
        // than refused — which is what this button already does for a .cbk. The Kitchen below is
        // refused instead, and the difference is not an oversight: opening a Kitchen changes
        // app-wide session state (the workspace every loose save defaults into), and a button
        // labelled Import must not do that behind the user's back.
        if (kind == ArchiveKind.Set) { OpenSetPath(path); return; }
        if (kind == ArchiveKind.Sealed) { _ = OpenSealedAsync(path); return; }

        // REACHABLE, and it used to lie about itself. There are FOUR known kinds, not three: the
        // picker is filtered to .cbk/.rcp/.igt but a typed filename is not, and Archives.KindOf
        // resolves a .ktn happily — so importing one fell through to the unbuilt-action channel, which
        // renders as "Not wired yet: …". That told the user a working feature was unbuilt, which is
        // the exact mistake IStatusService was split out to stop. A Kitchen is openable; just not
        // from here, so say which action does it.
        await _dialogs.ShowErrorAsync("That's a Kitchen",
            "A Kitchen (.ktn) is a workspace rather than something to import. Use “Open Kitchen…” to "
            + "open it, and its CookBooks and loose parts appear on the shelf below.");
    }

    private void OpenLooseRecipe(string path)
    {
        LoadedRecipe recipe;
        try { recipe = RecipeArchive.ReadForNativeItems(path); }
        catch (Exception ex) { _ = _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); return; }
        var book = LooseWorkspace.WrapRecipe(recipe);
        _session.Open(book, null);            // no source .cbk → the Explorer is read-only; session owns `book`
        _nav.To(_explorerFactory(book));
        RecordRecent(new RecentItem(recipe.Manifest.Name, $"loose recipe · {recipe.Ingredients.Count} ingredients", path, true));
    }

    private void OpenLooseIngredient(string path)
    {
        LoadedIngredient ing;
        try { ing = IngredientArchive.ReadForNativeItems(path); }
        catch (Exception ex) { _ = _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); return; }
        if (ing.VariantImages.Count == 0)
        {
            _ = _dialogs.ShowErrorAsync("Can't open", "This ingredient has no variants to edit.");
            ing.Dispose(); return;
        }
        var book = LooseWorkspace.WrapIngredient(ing);   // the editor owns + disposes this
        // The loose-editor factory records the recent itself (see ServiceRegistration) so that every
        // route into a loose editor does, not just this one.
        _nav.To(_looseEditorFactory(ing, book, path));
        OnPropertyChanged(nameof(Recents));
        OnPropertyChanged(nameof(HasNoRecents));
    }

    /// <summary>
    /// Opens a CookBook, off the UI thread and behind a busy card.
    /// </summary>
    /// <remarks>
    /// Reading a book decodes every variant PNG, so a real one froze the window for as long as it
    /// takes - the defect <see cref="OpenSetPathAsync"/> fixed for Sets, with the same fix and the
    /// same observable handle, <see cref="PendingOpen"/>.
    /// </remarks>
    private void OpenPath(string path) => PendingOpen = OpenPathAsync(path);

    private async Task OpenPathAsync(string path)
    {
        LoadedCookBook book;
        var par = Threads;
        try
        {
            book = await BusyViewModel.RunAsync(_dialogs, "Opening CookBook", "Reading the book…",
                (_, ct) => CookBookArchive.ReadForNativeItemsAsync(path, ct, par), cancellable: true);
        }
        catch (OperationCanceledException) { return; }   // the user stopped it: nothing opened
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); return; }
        _session.Open(book, path);
        _nav.To(_explorerFactory(book));
        RecordRecent(new RecentItem(book.Manifest.Name, RecentMeta(book), path, false));
    }

    /// <summary>The subtitle a remembered CookBook carries. Singular where it should be: "1 recipes"
    /// was on the Landing screen every time a book had one.</summary>
    /// <param name="book">The book being remembered.</param>
    /// <returns>Its subtitle line.</returns>
    /// <remarks>Leads with the kind, as every other remembered thing does — "set · 300 assets",
    /// "loose recipe · 3 ingredients". A CookBook was the one row that did not, so the list read as
    /// three conventions instead of one, and "2 recipes · 512×512" beside "set · 300 assets" left
    /// the reader to infer which of the four kinds an unlabeled row was.</remarks>
    public static string RecentMeta(LoadedCookBook book) =>
        $"cookbook · {book.Recipes.Count} {(book.Recipes.Count == 1 ? "recipe" : "recipes")} · "
        + CanvasWords.Subtitle(CookBookCanvas.Distinct(book));

    private async Task OpenMenuInViewerAsync(string path)
    {
        if (_viewer is not { } host) return;
        var subject = await Nfty.App.Viewer.ViewerOpener.OpenAsync(path, _dialogs, host: host,
            bookCandidates: _bookCandidates);
        if (subject is not null) host.Open(subject);
    }

    /// <summary>Whether a viewer is there to open into.</summary>
    public bool CanOpenInViewer => _viewer is not null;

    /// <summary>Picks any file the viewer understands and shows it there, routed by extension. Nothing
    /// is opened for editing and nothing is added to Recents: the viewer only reads.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenInViewer))]
    private async Task OpenInViewer()
    {
        if (_viewer is not { } host) return;
        var path = await _picker.OpenFileAsync("Open in viewer", Nfty.App.Viewer.ViewerOpener.Extensions);
        if (path is null) return;
        var subject = await Nfty.App.Viewer.ViewerOpener.OpenAsync(path, _dialogs, host: host,
            bookCandidates: _bookCandidates);
        if (subject is not null) host.Open(subject);
    }

    [RelayCommand]
    private async Task OpenSet()
    {
        // Both, from one control. A .tin is a Set somebody sent you, and making the recipient
        // discover a second "Open sealed export…" button before they can read the file in their
        // downloads folder would be an obstacle with nothing behind it.
        var path = await _picker.OpenFileAsync("Open a cooked Set",
            Archives.SetExtension, Archives.SealedExtension);
        if (path is null) return;
        if (string.Equals(Path.GetExtension(path), Archives.SealedExtension,
                StringComparison.OrdinalIgnoreCase))
        {
            _ = OpenSealedAsync(path);
            return;
        }
        OpenSetPath(path);
    }

    /// <summary>
    /// Opens a cooked Set, off the UI thread and behind a busy card.
    /// </summary>
    /// <param name="path">The <c>.set</c> or the folder.</param>
    /// <remarks>
    /// <para><b>It used to be <c>SetReader.Read</c> on the UI thread.</b> That unpacks a <c>.set</c>
    /// into a temporary directory and reads a JSON file per asset, so a real collection froze the
    /// window for seconds with nothing on screen saying why. The async twin has always existed;
    /// nothing was calling it, which is the whole class of defect the sync/async pairs exist to
    /// prevent and the reason they are worth keeping in step.</para>
    ///
    /// <para>Gesture callers retain the task in <see cref="PendingOpen"/> so tests and callers can
    /// observe completion before inspecting navigation or starting dependent work.</para>
    /// </remarks>
    private async Task OpenSetPathAsync(string path)
    {
        // An upload bundle (a marketplace export without set.json) is not a Set: it opens read-only in
        // the pop-out viewer's gallery, marked as a bundle, and is recorded in Recents after opening.
        if (_viewer is { } viewerHost && MarketplaceBundle.IsBundle(path))
        {
            var bundle = await Nfty.App.Viewer.ViewerOpener.OpenAsync(path, _dialogs, host: viewerHost,
                bookCandidates: _bookCandidates);
            if (bundle is null) return;
            viewerHost.Open(bundle);
            if (bundle is Nfty.App.Viewer.GallerySubject g)
                RecordRecent(new RecentItem(g.Title, $"upload bundle · {g.Gallery.Items.Count} items", path, false));
            return;
        }

        LoadedSet set;
        var par = Threads;
        try
        {
            // Cancellable: Escape never closes a busy card (the job owns it), so a read that stalls
            // - a Set on a network share - is stopped from the card, and its unpacked copy goes too.
            set = await BusyViewModel.RunAsync(_dialogs, "Opening Set",
                Directory.Exists(path) ? "Reading the collection…" : "Unpacking…",
                (busy, ct) => SetReader.ReadCurrentAsync(path, ct), cancellable: true);
        }
        catch (OperationCanceledException)
        {
            return;     // the user stopped it: nothing opened, nothing to report
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not open the set", ErrorText.For(ex));
            return;
        }
        _nav.To(_setBrowserFactory(set));
        RecordRecent(new RecentItem(set.Manifest.Name, $"set · {set.Manifest.Count} assets", path, false));
    }

    /// <summary>
    /// The open this screen last started, which is the one observable trace a fire-and-forget
    /// gesture leaves.
    /// </summary>
    /// <remarks>
    /// <b>The same handle <c>ExplorerView.PendingReorder</c> is, for the same reason.</b> Opening a
    /// Set is now a task nobody awaits - every caller is a gesture - and a test that asserted on the
    /// navigation right after the click would simply be looking before the read had finished, which
    /// on a fast machine passes and on a slow one does not. <c>Dispatcher.RunJobs</c> cannot help: it
    /// drains what has been POSTED and returns, so a continuation landing a microsecond later is
    /// missed. Awaiting this is the only thing that is not a race.
    /// </remarks>
    internal Task? PendingOpen { get; private set; }

    private void OpenSetPath(string path) => PendingOpen = OpenSetPathAsync(path);

    private bool CanRisePicture() => _rise is not null;

    private bool CanBrowseCommunity() => _community is not null;

    /// <summary>Opens the Community gallery page.</summary>
    [RelayCommand(CanExecute = nameof(CanBrowseCommunity))]
    private void BrowseCommunity()
    {
        if (!CanBrowseCommunity()) return;   // a disabled button is a label
        _nav.To(_community!());
    }

    /// <summary>What the Community button's chip says: how many entries in the CACHED list are new
    /// and updated since the reader last looked. Reads the cache the page last wrote and never the
    /// network, so opening this screen costs no request; empty when nothing is cached or nothing
    /// changed (the chip's slot is reserved either way, only its ink toggles).</summary>
    public string CommunityChip
    {
        get
        {
            var index = _communityCache?.Cached?.Index;
            if (index is null || _communitySeen is null) return "";
            var (n, u) = _communitySeen.Count(index);
            return n + u == 0 ? "" : $"{n} new · {u} updated";
        }
    }

    /// <summary>True when <see cref="CommunityChip"/> has something to say; the view inks on it.</summary>
    public bool HasCommunityChip => CommunityChip.Length > 0;

    /// <summary>The chip's ink: 1 when it says something, 0 otherwise (its slot stays laid out).</summary>
    public double CommunityChipOpacity => HasCommunityChip ? 1 : 0;

    /// <summary>Picks a <c>.png</c> and opens the Rise page on it: one picture, or a sheet cut into cells.</summary>
    /// <remarks>Reading the picture, finding its grid and writing that grid back into the file are all
    /// file work, so they run behind the busy card. Fire-and-forget like opening a Set, with the same
    /// observable handle, <see cref="PendingOpen"/>.</remarks>
    [RelayCommand(CanExecute = nameof(CanRisePicture))]
    private async Task RisePicture()
    {
        if (!CanRisePicture()) return;   // a disabled button is a label
        string? path;
        try { path = await _picker.OpenFileAsync("Rise an asset", ".png"); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); return; }
        if (path is null) return;        // canceled
        PendingOpen = RisePicturePathAsync(path);
    }

    private async Task RisePicturePathAsync(string path)
    {
        Nfty.App.Rise.PictureRiseSource source;
        try
        {
            source = await BusyViewModel.RunAsync(_dialogs, "Opening picture", "Reading the picture…",
                (_, _) => Task.Run(() => Nfty.App.Rise.PictureRiseSource.Open(path, _bridge,
                    () => _picker.SaveFileAsync("Save as Ingredient", ".igt"))));
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not open the picture", ErrorText.For(ex));
            return;
        }

        RiseViewModel page;
        try { page = _rise!(source); }
        catch { source.Dispose(); throw; }
        _nav.To(page);
        // Said AFTER navigation (the page says its own opening line on arrival), and as one sentence:
        // the status bar holds the last message only.
        if (source.GridWriteNote is { } note) _status?.Say($"{source.OpeningLine} {note}");
    }

    /// <summary>
    /// Opens a sealed export: shows what it is, asks for the passphrase, then browses what is inside.
    /// </summary>
    /// <remarks>
    /// <para>The header goes up BEFORE the passphrase is asked for, which is the whole reason it
    /// sits outside the encryption — a recipient holding a file they cannot open is told what it is
    /// and who sent it, rather than meeting a bare password box.</para>
    ///
    /// <para>A wrong passphrase re-asks rather than closing, because it is the expected outcome the
    /// first time and starting over from the file picker for a typo is a punishment. The message is
    /// the engine's own, which says both things it could be: nothing can tell a wrong passphrase
    /// from an altered file, and neither should pretend to.</para>
    /// </remarks>
    /// <param name="path">The sealed export.</param>
    private async Task OpenSealedAsync(string path)
    {
        SealManifest header;
        try { header = Seal.Peek(path); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not read the sealed export", ErrorText.For(ex)); return; }

        var prompt = new PassphraseDialogViewModel(header, _dialogs);
        while (true)
        {
            var passphrase = await _dialogs.ShowAsync<string>(prompt);
            if (string.IsNullOrEmpty(passphrase)) return;      // canceled

            try
            {
                if (prompt.Payload?.Target is {} target)
                {
                    if (_viewer is null) throw new InvalidOperationException("A viewer is required to open this public critique.");
                    var subject = await Viewer.ViewerOpener.OpenNativeCritiqueAsync(path, passphrase, target, _dialogs);
                    subject.Gallery.Host = _viewer;
                    subject.Gallery.Dialogs = _dialogs;
                    _viewer.Open(subject);
                    RecordRecent(new RecentItem(subject.Title, $"sealed critique · {subject.Gallery.Items.Count} assets", path, false));
                    return;
                }
                var set = SealedSetReader.Open(path, passphrase);
                _nav.To(_setBrowserFactory(set));
                RecordRecent(new RecentItem(set.Manifest.Name,
                    $"sealed · {set.Manifest.Count} assets", path, false));
                return;
            }
            catch (SealedSetException ex)
            {
                prompt.Error = ErrorText.For(ex);
                prompt.Passphrase = "";
            }
            catch (Exception ex)
            {
                await _dialogs.ShowErrorAsync("Could not open the sealed export", ErrorText.For(ex));
                return;
            }
        }
    }

    private void RecordRecent(RecentItem item)
    {
        _recents.Add(item);
        OnPropertyChanged(nameof(Recents));
        OnPropertyChanged(nameof(HasNoRecents));
    }

    [RelayCommand]
    private void OpenRecent(RecentItem item)
    {
        if (!File.Exists(item.Path) && !Directory.Exists(item.Path))   // a Set may be a folder
        {
            _recents.Remove(item.Path);
            OnPropertyChanged(nameof(Recents));
            OnPropertyChanged(nameof(HasNoRecents));
            _ = _dialogs.ShowErrorAsync("Missing file", $"“{item.Path}” is no longer there, so it was removed from Recents.");
            return;
        }
        OpenKnownPath(item.Path);
    }

    /// <summary>
    /// Opens a path given on the command line (<c>nfty book.cbk</c>, or a file dropped on the
    /// executable), through the SAME routing a Recent row uses, so the two cannot disagree about
    /// what a <c>.set</c> folder or a <c>.tin</c> is.
    /// </summary>
    /// <param name="path">The path the process was started with.</param>
    /// <returns>Completes when the open has finished (or failed onto the ordinary error card).
    /// A path that is not there, or of a kind the app does not open, is reported, never thrown.</returns>
    public async Task OpenFromCommandLineAsync(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            await _dialogs.ShowErrorAsync("Missing file", $"“{path}” is not there, so there is nothing to open.");
            return;
        }
        OpenKnownPath(path);
        if (PendingOpen is { } open) await open;
    }

    /// <summary>The routing every route into "open this path" shares: Recent rows and the command line.</summary>
    private void OpenKnownPath(string path)
    {
        // BEFORE KindOf, because a Set is the one kind that is also a FOLDER and KindOf resolves an
        // EXTENSION. `generate --out ./collection` writes a folder, `--pack` is optional, and an
        // export can be folder-shaped too - so a recent entry can legitimately name a directory.
        // The guard above already says "a Set may be a folder"; this is the line that makes that
        // true. Without it the next statement threw "has no extension", which describes the
        // mechanism rather than the situation, and the entry could never be reopened.
        // `CommandFactory.Inspect` has done it in this order since the CLI learned to read a Set.
        ArchiveKind kind;
        try
        {
            if (File.Exists(Path.Combine(path, SetLayout.ManifestFile)) || Directory.Exists(path) && MarketplaceBundle.IsBundle(path)) { OpenSetPath(path); return; }
            kind = Archives.KindOf(path);
        }
        catch (Exception ex) { _ = _dialogs.ShowErrorAsync("Can't open", ErrorText.For(ex)); return; }
        switch (kind)
        {
            case ArchiveKind.CookBook: OpenPath(path); return;
            case ArchiveKind.Ingredient: OpenLooseIngredient(path); return;
            case ArchiveKind.Recipe: OpenLooseRecipe(path); return;
            // This used to be an extension compare ABOVE the dispatch, because .set was not one of
            // the kinds Archives.KindOf knew. That is the second copy of the mapping the TryKindOf
            // note warns about, and it is gone now that the enum names every archive this app opens.
            case ArchiveKind.Set: OpenSetPath(path); return;
            case ArchiveKind.Sealed: _ = OpenSealedAsync(path); return;
            // A Kitchen double-clicked in Explorer becomes the open workspace, as Open Kitchen… does.
            case ArchiveKind.Kitchen when _kitchen is not null:
                try { _kitchen.Open(path); }
                catch (Exception ex) { _ = _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); }
                return;
            // The app does not edit a Menu; the viewer shows one, so the open goes there.
            case ArchiveKind.Menu when _viewer is not null: _ = OpenMenuInViewerAsync(path); return;
            default:
                _ = _dialogs.ShowErrorAsync("Can't open", $"nfty does not open a {kind} from here: “{path}”.");
                return;
        }
    }

    [RelayCommand] private void ShowHelp() => _dialogs.ShowAsync<object>(new HelpViewModel(_dialogs));
}
