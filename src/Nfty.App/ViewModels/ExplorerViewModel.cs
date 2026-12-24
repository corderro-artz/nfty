using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Models;
using Nfty.App.Services;
using Nfty.App.Viewer;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using Nfty.Core.Output;
using PixelImage = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;

namespace Nfty.App.ViewModels;

/// <param name="Text">The segment's label.</param>
/// <param name="Active">The segment for the current selection — the trail's last entry.</param>
/// <param name="Leading">Whether to draw a "›" separator before this segment.</param>
/// <param name="Target">The node this segment stands for, so clicking it selects that node.
/// explorer.html's crumbs are <c>role="link" tabindex="0"</c> and handle both click and Enter/Space;
/// ours were display-only text, so the trail showed where you were and offered no way back up.</param>
public record Crumb(string Text, bool Active, bool Leading, ExplorerNode? Target = null);

/// <summary>Borrows the session graph, owns its detail pane and generated display images.</summary>
public partial class ExplorerViewModel : ViewModelBase, IDisposable, IUnsavedWork
{
    private readonly INavigationService _nav;
    private readonly IDialogService _dialogs;
    private readonly IImageBridge _bridge;
    private LoadedCookBook _book;
    private ExplorerNode _fullRoot = default!;
    private readonly Func<LoadedIngredient, LoadedRecipe, LoadedCookBook, Func<bool>, IngredientEditorViewModel> _editorFactory;
    private readonly Func<LoadedCookBook, CookDialogViewModel> _cookFactory;
    private readonly Func<LoadedSet, SetBrowserViewModel>? _setBrowserFactory;
    private readonly IParallelismSetting? _threads;
    private readonly ICookBookSession _session;
    private readonly IFilePickerService _picker;
    private readonly LooseCreation _loose;
    private readonly Func<LoadedCookBook, ExplorerViewModel>? _looseRecipeFactory;
    private readonly IRecentsService? _recents;
    private readonly IStatusService _status;
    private readonly IKitchenSession? _kitchen;
    private readonly IClipboardService? _clipboard;
    private readonly IPaletteService? _palette;
    private readonly Func<LoadedIngredient, LoadedCookBook, string, IngredientEditorViewModel> _looseEditorFactory;
    private readonly Func<Nfty.App.Rise.RiseSource, RiseViewModel>? _riseFactory;

    [ObservableProperty] private ExplorerNode? _selectedNode;
    [ObservableProperty] private ViewModelBase? _currentDetail;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditSelectedCommand))]
    [NotifyPropertyChangedFor(nameof(LockTip))]
    [NotifyPropertyChangedFor(nameof(LockStateText))]
    private bool _isEditing;

    /// <summary>The edit lock, pushed into the open detail pane rather than polled by it: the Recipe
    /// detail's reorder grips have to ghost and un-ghost as the lock flips, and that happens while
    /// the pane is open. Rebuilding the pane to refresh it would be a reflow, and would throw away
    /// the row selection the keyboard reorder moves.</summary>
    partial void OnIsEditingChanged(bool value)
    {
        if (CurrentDetail is RecipeDetailViewModel recipe) recipe.CanReorder = value;
        (CurrentDetail as IngredientDetailViewModel)?.RaiseCanExecuteChanged();
        // The lock's owner pushes it into whatever page is open on top of this one. Both read it on
        // demand and nothing else tells them it moved: the editor's Save and note, and the Rise page's
        // Save, footer and depth note, would otherwise stay as they were until the next edit.
        _openRise?.Source.NotifyLockChanged();
        _openEditor?.NotifyLockChanged();
        // The tree's own drag affordance follows the same lock, and the tree stays put while it
        // flips - so this is a notification rather than a rebuild, exactly as the line above is.
        OnPropertyChanged(nameof(CanReorderTree));
        OnPropertyChanged(nameof(ReorderTip));
    }

    [ObservableProperty] private ExplorerNode _root = default!;

    [ObservableProperty] private string _searchQuery = "";

    partial void OnSearchQueryChanged(string value)
    {
        ApplyFilter();
        // A filtered tree shows a SUBSET of each parent's children, so a drop slot in it names a
        // position the reader cannot see; CanReorderTree goes false while a query is running.
        OnPropertyChanged(nameof(CanReorderTree));
        OnPropertyChanged(nameof(ReorderTip));
    }

    /// <summary>Wraps the single Root as a one-element sequence so a TreeView (which binds to a
    /// collection of roots) can display it.</summary>
    public IReadOnlyList<ExplorerNode> Roots => new[] { Root };

    partial void OnRootChanged(ExplorerNode value) => OnPropertyChanged(nameof(Roots));

    /// <summary>Test hook: the cookbook the tree is currently built from (swapped on editor save).</summary>
    internal LoadedCookBook BookForTest => _book;

    /// <summary>The titlebar breadcrumb for the current selection.</summary>
    public IReadOnlyList<Crumb> Crumbs { get; private set; } = Array.Empty<Crumb>();

    /// <summary>Status bar's lock-state label (explorer.html .statusbar .state: "read-only"/"editing"),
    /// distinct from <see cref="LockTip"/> which phrases the same state as a click instruction.</summary>
    public string LockStateText => IsEditing ? "editing" : "read-only";

    /// <summary>Status bar counts (explorer.html #rTotal/#iTotal/#varTotal), recomputed from
    /// <see cref="_book"/> — refreshed via <see cref="RefreshCounts"/> whenever the book is swapped.</summary>
    public string RecipeCountText => Pluralize(_book.Recipes.Count, "recipe");
    /// <summary>"N ingredients" for the status bar.</summary>
    public string IngredientCountText => Pluralize(_book.Recipes.Sum(r => r.Ingredients.Count), "ingredient");
    /// <summary>"N variants" for the status bar.</summary>
    public string VariantCountText =>
        Pluralize(_book.Recipes.Sum(r => r.Ingredients.Sum(i => i.Manifest.Variants.Count)), "variant");

    private static string Pluralize(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    // ---- validity ------------------------------------------------------------------------------
    // The status bar used to print a hardcoded green "Valid" for every book it was handed, without
    // ever running Validator - so a book with a missing image or a rule pointing at a deleted layer
    // still announced itself as fine. Reading an archive deliberately does NOT validate it (see the
    // note on CookBookDetailViewModel's best-effort counting), so the shell has to ask.
    private IReadOnlyList<string> _problems = Array.Empty<string>();

    /// <summary>Whether the open book validates — the status bar's dot and label.</summary>
    public bool IsValid => _problems.Count == 0;
    /// <summary>"Valid" or the problem count.</summary>
    public string ValidityText => IsValid
        ? "Valid"
        : _problems.Count == 1 ? "1 problem" : $"{_problems.Count} problems";

    /// <summary>The problems themselves, on the status pill's tooltip - "3 problems" is only useful
    /// if you can find out what they are without running the CLI's validate command.</summary>
    public string? ValidityTip => IsValid ? null : Problems.Join(_problems);

    /// <summary>What the status bar's validity button promises. It says the same thing in both
    /// states, because the point of the button is that the answer is worth opening either way.</summary>
    public string ValidityButtonTip => IsValid
        ? "The book validates - open the report to see what was checked"
        : "Open the full report and read every problem";

    /// <summary>
    /// Opens the full validation report — what the status bar's count is a count OF.
    /// </summary>
    /// <remarks>
    /// The count was on a tooltip and four of the problems were on the CookBook card; past that the
    /// only way to read the rest was to run the CLI's <c>validate</c>. A screen that reports a count
    /// owes the reader the thing it counted, and a tooltip is not a place a list of sentences can
    /// live. It opens on a VALID book too, and says what was checked: a green light nobody can
    /// interrogate is a green light nobody should trust.
    /// </remarks>
    [RelayCommand]
    private Task ShowValidity() =>
        _dialogs.ShowAsync<object>(new ValidityDialogViewModel(_dialogs, _book, _problems));

    /// <summary>
    /// Opens the book settings card. It opens on a LOCKED book too, because reading the settings is
    /// not an edit; the card dims Save and says why, and the commit re-checks the lock itself.
    /// </summary>
    /// <returns>A task that completes when the card closes.</returns>
    internal Task ShowBookSettingsAsync() =>
        ShowBookSettingsCore();

    /// <summary>Book settings from the keyboard (Ctrl+B), the CookBook card's title click.</summary>
    /// <returns>A task that completes when the card closes.</returns>
    [RelayCommand]
    private Task ShowBookSettings() => ShowBookSettingsCore();

    /// <summary>Cook from the keyboard (Ctrl+Enter), the CookBook card's Cook button.</summary>
    /// <returns>A task that completes when the cook dialog closes.</returns>
    [RelayCommand]
    private Task Cook()
    {
        // The card's Cook button is gated on the same fact; the key says why instead of opening a
        // dialog Generator would refuse at the end.
        if (!IsValid) { _status.Warn("This CookBook has problems to fix before it can cook."); return Task.CompletedTask; }
        return OpenCookDialogAsync();
    }

    private Task ShowBookSettingsCore() =>
        _dialogs.ShowAsync<object>(new BookSettingsDialogViewModel(
            _dialogs, _book, _palette, () => IsEditing, CommitBookSettingsAsync));

    /// <summary>
    /// Applies the settings card's edit to the LIVE book, validates it, writes it and swaps it in -
    /// the same seam every structural edit uses, so the edit lock, the in-flight flag and
    /// <see cref="CookBookPersistence"/> govern it exactly as they govern a reorder.
    /// </summary>
    /// <param name="edit">The card's edit, applied to the book as it is NOW.</param>
    /// <returns>Whether it was written, and what the card should print when it was not.</returns>
    /// <remarks>
    /// Validation refuses only problems the edit INTRODUCED. A half-built book is already "invalid"
    /// (zero total recipe weight on a new one), and refusing every save on it would make the card
    /// unusable exactly when an author is setting a new book up.
    /// </remarks>
    internal async Task<BookSettingsOutcome> CommitBookSettingsAsync(Func<LoadedCookBook, LoadedCookBook> edit)
    {
        if (!IsEditing)
            return new BookSettingsOutcome(false, ["Editing is locked. Unlock the book to save changes."]);
        if (_session.SourcePath is null)
            return new BookSettingsOutcome(false,
                ["This view isn't backed by a .cbk file on disk, so there is nowhere to save to."]);
        using var write = _session.TryBeginWrite();
        if (write is null)
            return new BookSettingsOutcome(false, ["Still saving the last change - try again in a moment."]);
        try
        {
            var edited = edit(_book);
            var known = _problems.ToHashSet(StringComparer.Ordinal);
            var after = await Task.Run(() => Validator.Validate(edited));
            var introduced = after.Where(p => !known.Contains(p)).ToList();
            if (introduced.Count > 0) return new BookSettingsOutcome(false, introduced);

            var saved = await CookBookPersistence.PersistAsync(_session, edited);
            ApplyBook(saved, SelectedNode?.Id, revalidate: true);
            return new BookSettingsOutcome(true, Array.Empty<string>());
        }
        catch (Exception ex)
        {
            return new BookSettingsOutcome(false, [ErrorText.For(ex)]);
        }
    }

    private void RefreshValidity()
    {
        // Validator REPORTS, never throws - that is its contract, precisely so a broken book can be
        // opened and explained rather than being unopenable.
        _problems = Validator.Validate(_book);
        OnPropertyChanged(nameof(IsValid));
        OnPropertyChanged(nameof(ValidityText));
        OnPropertyChanged(nameof(ValidityTip));
        OnPropertyChanged(nameof(ValidityButtonTip));
    }

    private void RefreshCounts()
    {
        OnPropertyChanged(nameof(RecipeCountText));
        OnPropertyChanged(nameof(IngredientCountText));
        OnPropertyChanged(nameof(VariantCountText));
        OnPropertyChanged(nameof(TreeCountText));
    }

    /// <summary>What the Add button offers for the current selection: a Recipe, an Ingredient or a
    /// Variant. One button whose meaning follows the tree, as the mockup has it.</summary>
    public string AddLabel => SelectedNode?.Kind switch
    {
        ExplorerNodeKind.CookBook => "Add recipe",
        ExplorerNodeKind.Recipe => "Add ingredient",
        ExplorerNodeKind.Ingredient => "Add variant",
        _ => "Add",
    };

    // ---- detail pane header (explorer.html .pane-h.detail-h) ----------------------------------
    // The detail pane had no header at all, so its content started 25px above the Contents pane's
    // and the two panes visibly failed to line up. Derived from the selection rather than from a
    // surface each detail ViewModel implements: the Explorer already holds both the node and its
    // domain object, and the mockup's own header is likewise a function of what is selected.

    /// <summary>Drives which type glyph the header shows; null hides the whole band.</summary>
    public ExplorerNodeKind? DetailKind => SelectedNode?.Kind;
    /// <summary>Whether the detail pane is showing the CookBook card.</summary>
    public bool IsDetailCookBook => DetailKind == ExplorerNodeKind.CookBook;
    /// <summary>Whether the detail pane is showing a Recipe.</summary>
    public bool IsDetailRecipe => DetailKind == ExplorerNodeKind.Recipe;
    /// <summary>Whether the detail pane is showing an Ingredient.</summary>
    public bool IsDetailIngredient => DetailKind == ExplorerNodeKind.Ingredient;

    /// <summary>Mockup: the cookbook/recipe name, and for an ingredient "recipe › ingredient".
    /// Uppercased here because Avalonia has no text-transform and the mockup's .pane-h applies
    /// `text-transform: uppercase` to this band. That it is deliberate rather than incidental is
    /// clear from .dcount, which explicitly opts back OUT with `text-transform: none` while the
    /// title does not — confirmed against the rendered mockup, where "Aurora › Body" computes to
    /// uppercase. Invariant casing so the display never varies by machine locale.</summary>
    public string DetailTitle => (SelectedNode?.Domain switch
    {
        LoadedCookBook b => b.Manifest.Name,
        LoadedRecipe r => r.Manifest.Name,
        (LoadedRecipe r, LoadedIngredient i) => $"{r.Manifest.Name} › {i.Manifest.Name}",
        _ => SelectedNode?.Name ?? "",
    }).ToUpperInvariant();

    /// <summary>Mockup: "N recipes" / "N layers" / "N variants" beside the title.</summary>
    public string DetailCount => SelectedNode?.Domain switch
    {
        LoadedCookBook b => Pluralize(b.Recipes.Count, "recipe"),
        LoadedRecipe r => Pluralize(r.Ingredients.Count, "layer"),
        (LoadedRecipe, LoadedIngredient i) => Pluralize(i.Manifest.Variants.Count, "variant"),
        _ => "",
    };

    /// <summary>The right-aligned .vtag chip. Written already-uppercased — Avalonia has no
    /// text-transform, and the mockup uppercases this in CSS.</summary>
    public string DetailTag => SelectedNode?.Kind switch
    {
        ExplorerNodeKind.CookBook => "COOKBOOK",
        ExplorerNodeKind.Recipe => "RECIPE",
        ExplorerNodeKind.Ingredient => "INGREDIENT",
        _ => "",
    };

    private void RefreshDetailHeader()
    {
        OnPropertyChanged(nameof(DetailKind));
        OnPropertyChanged(nameof(IsDetailCookBook));
        OnPropertyChanged(nameof(IsDetailRecipe));
        OnPropertyChanged(nameof(IsDetailIngredient));
        OnPropertyChanged(nameof(DetailTitle));
        OnPropertyChanged(nameof(DetailCount));
        OnPropertyChanged(nameof(DetailTag));
    }

    /// <summary>Opens a CookBook in the Explorer.</summary>
    /// <param name="book">The open book.</param>
    /// <param name="nav">The page stack.</param>
    /// <param name="dialogs">The dialog layer.</param>
    /// <param name="bridge">Converts an ImageSharp frame to an Avalonia bitmap.</param>
    /// <param name="editorFactory">Opens the editor for an ingredient inside this book.</param>
    /// <param name="cookFactory">Opens the cook dialog.</param>
    /// <param name="session">Holds the open book.</param>
    /// <param name="picker">Chooses files to import or save.</param>
    /// <param name="looseEditorFactory">Opens the editor for a loose ingredient.</param>
    /// <param name="status">The status bar's guidance channel.</param>
    /// <param name="kitchen">The open workspace, if any.</param>
    /// <param name="clipboard">Where the report dialog's Copy writes.</param>
    /// <param name="riseFactory">Builds the Rise page over a source. Null where Rise is not offered,
    /// which disables the buttons rather than hiding them.</param>
    /// <param name="setBrowserFactory">Opens a cooked Set, so a finished cook can hand you the
    /// browser the export dialog lives on.</param>
    /// <param name="looseRecipeFactory">Opens a new loose recipe in its own page. Null leaves a saved
    /// loose recipe unopened (a status line says where it went).</param>
    /// <param name="recents">Where an opened loose recipe is remembered.</param>
    /// <param name="threads">The worker-thread setting, read when a Set is opened.</param>
    /// <param name="palette">The editor's saved palette, offered by the book settings card.</param>
    public ExplorerViewModel(LoadedCookBook book, INavigationService nav, IDialogService dialogs,
        IImageBridge bridge,
        Func<LoadedIngredient, LoadedRecipe, LoadedCookBook, Func<bool>, IngredientEditorViewModel> editorFactory,
        Func<LoadedCookBook, CookDialogViewModel> cookFactory, ICookBookSession session,
        IFilePickerService picker,
        Func<LoadedIngredient, LoadedCookBook, string, IngredientEditorViewModel> looseEditorFactory,
        IStatusService status,
        IKitchenSession? kitchen = null,
        IClipboardService? clipboard = null,
        Func<LoadedSet, SetBrowserViewModel>? setBrowserFactory = null,
        Func<Nfty.App.Rise.RiseSource, RiseViewModel>? riseFactory = null,
        Func<LoadedCookBook, ExplorerViewModel>? looseRecipeFactory = null,
        IRecentsService? recents = null, IParallelismSetting? threads = null,
        IPaletteService? palette = null)
    {
        _palette = palette;
        _looseRecipeFactory = looseRecipeFactory; _recents = recents; _threads = threads;
        _loose = new LooseCreation(dialogs, picker, kitchen);
        _riseFactory = riseFactory;
        _book = book; _nav = nav; _dialogs = dialogs; _bridge = bridge;
        _editorFactory = editorFactory;
        _cookFactory = cookFactory;
        _session = session;
        _picker = picker;
        _status = status;
        _kitchen = kitchen;
        _clipboard = clipboard;
        _setBrowserFactory = setBrowserFactory;
        _looseEditorFactory = looseEditorFactory;
        _fullRoot = BuildTree(book);
        Root = _fullRoot;
        // Select the cookbook on open. Without this nothing is selected, so AddLabel is a bare "Add"
        // and Add itself has no target - it fell through to the stub and reported "not wired", which
        // is exactly the dead end a user hits the moment they open a cookbook.
        SelectedNode = Root;
        // The root open on arrival: a collapsed tree on a book you just opened says nothing about
        // what is in it, and every author's first action was to click the chevron.
        Root.IsExpanded = true;
        RebuildCrumbs();
        RefreshValidity();
        // The lock badges carry the mode; clear any previous action message on open.
        _status.Say("");
    }

    private static ExplorerNode BuildTree(LoadedCookBook book)
    {
        // One pixel scan per ingredient per rebuild; the book's flag is the OR of those results, so
        // the book is never scanned a second time.
        var anyPartial = false;
        var recipeNodes = book.Recipes.Select(r =>
        {
            var ingById = r.Ingredients.ToDictionary(i => i.Manifest.Id, StringComparer.Ordinal);
            var ingNodes = r.Manifest.LayerOrder
                .Where(ingById.ContainsKey)
                .Select(id =>
                {
                    var partial = PartialAlphaCache.HasPartialAlpha(ingById[id]);
                    anyPartial |= partial;
                    return new ExplorerNode(id, ingById[id].Manifest.Name,
                        ExplorerNodeKind.Ingredient, Array.Empty<ExplorerNode>(), (r, ingById[id]),
                        ingById[id].Manifest.Kind, partial);
                })
                .ToList();
            return new ExplorerNode(r.Manifest.Id, r.Manifest.Name, ExplorerNodeKind.Recipe, ingNodes, r);
        }).ToList();
        return new ExplorerNode(book.Manifest.Id, book.Manifest.Name, ExplorerNodeKind.CookBook, recipeNodes, book,
            IsTwoDOnly: anyPartial);
    }

    partial void OnSelectedNodeChanged(ExplorerNode? oldValue, ExplorerNode? newValue)
    {
        // Filtering rebuilds every kept node via `record with`, so the same logical node arrives as a
        // NEW instance on each keystroke. Rebuilding the detail then costs a full generation pass per
        // character (RecipeDetail renders a hero) and resets the user's Reroll seed — so re-selecting
        // the same domain object under the same id is a no-op. A real graph swap (ApplyBook) builds new
        // domain objects, so it still rebuilds.
        if (oldValue is not null && newValue is not null
            && oldValue.Id == newValue.Id && ReferenceEquals(oldValue.Domain, newValue.Domain)) return;

        OnPropertyChanged(nameof(AddLabel));
        RefreshDetailHeader();
        // Identity, not a bare flag. A reorder swapped the graph under a detail pane that has ALREADY
        // applied the move to itself (see MoveLayerAsync): rebuilding it here would destroy the row
        // selection and the grip focus the drag and the keyboard both hold, and would render the hero
        // twice. But the pane being preserved must be the pane that ASKED — a flag alone kept whatever
        // happened to be on screen, so navigating away mid-write left the CookBook card sitting under
        // a "CAT / RECIPE" header.
        if (_keepDetailFor is not null && ReferenceEquals(_keepDetailFor, CurrentDetail))
        {
            RebuildCrumbs();
            DeleteSelectedCommand.NotifyCanExecuteChanged();
            return;
        }
        (CurrentDetail as IDisposable)?.Dispose();
        CurrentDetail = newValue?.Kind switch
        {
            ExplorerNodeKind.CookBook => new CookBookDetailViewModel(_book,
                () => _ = OpenCookDialogAsync(),
                // stats + inspect, rendered by Core so the text matches the CLI's byte for byte.
                () => _dialogs.ShowAsync<object>(
                    new ReportDialogViewModel(_book, _dialogs, _clipboard ?? new NoopClipboardService())),
                // The card's status chip and the status bar's open the SAME report, because they
                // state the same count and a reader who clicks either is asking the same question.
                () => ShowValidityCommand.Execute(null),
                // Reads the book and writes a .mnu beside it; allowed on a locked book because it
                // edits nothing.
                () => _ = _dialogs.ShowAsync<object>(new MenuExportDialogViewModel(
                    _book, _session.SourcePath, _picker, _dialogs, _status, _threads)),
                // The title is a button: names, supply, recipe weights and swatches, in one card.
                () => _ = ShowBookSettingsAsync()),
            ExplorerNodeKind.Recipe => new RecipeDetailViewModel((LoadedRecipe)newValue!.Domain!, _book, _bridge,
                id => OpenIngredientCommand.Execute(id),
                // The pane asks; the Explorer owns the graph, the gate and the file. It reads _book at
                // CALL time, not now, so a pane that outlives several saves still edits the live book.
                //
                // The id is hoisted out of the lambda ON PURPOSE. Closing over `newValue` instead would
                // store an ExplorerNode — and through its Domain, a LoadedRecipe owning every decoded
                // image in it — on the pane for the pane's whole life, pinning the PRE-reorder graph
                // across every later ApplyBook. That is the opposite of what the sentence above claims.
                RecipeIdCallback((LoadedRecipe)newValue.Domain!),
                IsEditing,
                // Same contract as the move callback above, and the id is hoisted out for the same
                // reason: closing over the node would pin the pre-edit graph for the pane's life.
                RuleEditCallback((LoadedRecipe)newValue.Domain!),
                _dialogs,
                _riseFactory is null ? null : RiseRecipeCallback(((LoadedRecipe)newValue.Domain!).Manifest.Id),
                deleteItem: DeleteSelectedCommand,
                changeCanvas: CanvasEditCallback((LoadedRecipe)newValue.Domain!)),
            ExplorerNodeKind.Ingredient => newValue!.Domain is (LoadedRecipe r, LoadedIngredient i)
                ? new IngredientDetailViewModel(i, r, _book, _bridge,
                    () => OpenEditor(i, r), () => IsEditing,
                    // The rule-count pill jumps to the owning recipe, whose Rules panel is where
                    // this layer's rules actually live.
                    () => SelectedNode = FindNode(Root, r.Manifest.Id) ?? SelectedNode,
                    _status, _picker, _dialogs,
                    // Deleting a variant is structure, so it goes through the same two seams every
                    // other structural edit here does. The pane asks; this writes.
                    variantId => DeleteVariantAsync(r, i, variantId),
                    // Rise reads the LIVE graph at call time, by id: the node's captured (r, i) is the
                    // graph as it was when the pane was built, and a save since then (a Rise save, an
                    // editor save) swaps in new objects. Closing over them would rise a stale variant.
                    _riseFactory is null ? null : RiseVariantCallback(r.Manifest.Id, i.Manifest.Id),
                    deleteItem: DeleteSelectedCommand)
                : null,
            _ => null,
        };
        if (CurrentDetail is IngredientDetailViewModel ingredientPane
            && newValue?.Domain is (LoadedRecipe owner, LoadedIngredient layer))
        {
            string recipeId = owner.Manifest.Id, ingredientId = layer.Manifest.Id;
            // By id, read from the live book at click time, as the Recipe pane's PopOutLayer is.
            ingredientPane.PopOutAction = () => PopOutIngredient(recipeId, ingredientId);
            ingredientPane.ReorderVariants = async ids =>
            {
                var outcome = await CommitBookSettingsAsync(book =>
                {
                    var live = book.Recipe(recipeId).Ingredients.First(i => i.Manifest.Id == ingredientId);
                    var variants = live.Manifest.Variants.ToDictionary(v => v.Id, StringComparer.Ordinal);
                    if (ids.Count != variants.Count || ids.Distinct(StringComparer.Ordinal).Count() != variants.Count)
                        throw new InvalidOperationException("The variants changed. Select the layer and try again.");
                    return CookBookEdits.UpsertIngredient(book, recipeId, new LoadedIngredient
                    {
                        Manifest = live.Manifest with { Variants = ids.Select(id => variants[id]).ToArray() },
                        VariantImages = live.VariantImages, Depths = live.Depths,
                    });
                });
                if (!outcome.Saved) await _dialogs.ShowErrorAsync("Could not reorder variants", string.Join(" ", outcome.Problems));
            };
        }
        if (CurrentDetail is RecipeDetailViewModel recipePane && newValue?.Domain is LoadedRecipe shown)
        {
            // By id, read from the live book at call time: the node's graph is the one the pane was
            // built from, and a save since then replaced it.
            string recipeId = shown.Manifest.Id;
            recipePane.PopOutLayer = ingredientId => PopOutIngredient(recipeId, ingredientId);
            var recipeNode = newValue;
            recipePane.EditNameAction = () => _ = EditNodeAsync(recipeNode);
            // Assigned whether or not a host is set yet: the first pane is built before the shell
            // hands the Explorer its viewer host, and PopOutSubject reads Viewer at click time.
            recipePane.PopOutRollAction = seed => PopOutSubject(() =>
                    _book.Recipes.FirstOrDefault(r => r.Manifest.Id == recipeId) is { } live
                        ? BookSubjects.ForRoll(_book, live, seed) : null);
        }
        RebuildCrumbs();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        EditSelectedCommand.NotifyCanExecuteChanged();
    }

    // ---------------------------------------------------------------- the pop-out viewer

    /// <summary>Where a viewer opens; null leaves the commands doing nothing.</summary>
    public IViewerHost? Viewer { get; set; }

    /// <summary>Opens a viewer on a tree node: a layer shows its first variant, a recipe one roll of
    /// itself. The CookBook root has nothing of its own to show. Selection does not move.</summary>
    /// <param name="node">The node; null means the selected one.</param>
    [RelayCommand]
    private void PopOutNode(ExplorerNode? node)
    {
        node ??= SelectedNode;
        switch (node?.Domain)
        {
            case (LoadedRecipe r, LoadedIngredient i):
                PopOutIngredient(r.Manifest.Id, i.Manifest.Id);
                break;
            case LoadedRecipe recipe:
                PopOutSubject(() =>
                {
                    var live = _book.Recipes.FirstOrDefault(x => x.Manifest.Id == recipe.Manifest.Id) ?? recipe;
                    return BookSubjects.ForRecipe(live, CookBookCanvas.Of(_book.Manifest, live.Manifest));
                });
                break;
        }
    }

    private void PopOutIngredient(string recipeId, string ingredientId) => PopOutSubject(() =>
    {
        var ingredient = _book.Recipes.FirstOrDefault(r => r.Manifest.Id == recipeId)
            ?.Ingredients.FirstOrDefault(i => i.Manifest.Id == ingredientId);
        return ingredient is null ? null : BookSubjects.ForIngredient(ingredient);
    });

    private void PopOutSubject(Func<ViewerSubject?> make)
    {
        if (Viewer is not { } host) return;
        try
        {
            if (make() is { } subject) host.Open(subject);
        }
        catch (InvalidOperationException ex)
        {
            _status.Warn($"Could not open a viewer: {ErrorText.For(ex)}");
        }
    }

    // The editor currently on top of this page, so a save can refresh what it is showing. Cleared
    // when it goes away: holding a disposed editor would let a later save call into it.
    private IngredientEditorViewModel? _openEditor;

    private void OpenEditor(LoadedIngredient i, LoadedRecipe r)
    {
        // Opening is allowed while locked; the editor gates its own Save.
        if (_disposed) return;
        var editor = _editorFactory(i, r, _book, () => IsEditing);
        if (CurrentDetail is IngredientDetailViewModel { Selected: { } selected }
            && editor.Variants.FirstOrDefault(v => v.Id == selected.Id) is { } variant)
            editor.SelectVariantCommand.Execute(variant);
        editor.Saved += OnEditorSaved;
        editor.Closed += () => { if (ReferenceEquals(_openEditor, editor)) _openEditor = null; };
        _openEditor = editor;
        _nav.To(editor);

        // AFTER the navigation, not before: the shell clears the status on every page change, so a
        // line said first would be wiped by the very push that shows the editor.
        // And it says which of the two editors this is. The pencil opens on a locked book too, where
        // painting works and Save does not — promising that Save "writes it back" would be the same
        // kind of untrue sentence this line was written to replace.
        _status.Say(IsEditing
            ? $"Editing “{i.Manifest.Name}” - Save writes it back into the CookBook."
            : $"“{i.Manifest.Name}” is read-only - paint freely, but unlock the CookBook to save.");
    }

    // The Rise page currently on top of this page, so the lock can be pushed into it. Cleared when the
    // page goes away, for the same reason _openEditor is.
    private RiseViewModel? _openRise;

    /// <summary>Opens the Rise page over a source. Saves from it take the one path an editor save takes
    /// (<see cref="OnEditorSaved"/>), so the tree and the Recents line refresh the same way.</summary>
    private void OpenRise(Nfty.App.Rise.RiseSource source)
    {
        if (_riseFactory is null) { source.Dispose(); return; }
        var rise = _riseFactory(source);
        rise.Saved += OnRiseSaved;
        rise.Closed += () => { if (ReferenceEquals(_openRise, rise)) _openRise = null; };
        _openRise = rise;
        // Nothing said here: the shell says the opening line after navigation.
        _nav.To(rise);
    }

    /// <summary>Rise a variant of a layer, both found in the live book by id when the button is pressed.</summary>
    private Action<string> RiseVariantCallback(string recipeId, string ingredientId) => variantId =>
    {
        var r = _book.Recipes.FirstOrDefault(x => x.Manifest.Id == recipeId);
        var i = r?.Ingredients.FirstOrDefault(x => x.Manifest.Id == ingredientId);
        if (r is null || i is null) return;
        OpenRise(new Nfty.App.Rise.VariantRiseSource(r, i, variantId, _bridge, _session, () => IsEditing));
    };

    /// <summary>Rise the roll the Recipe pane's hero shows, with the recipe read from the live book.</summary>
    private Action<int> RiseRecipeCallback(string recipeId) => seed =>
    {
        var r = _book.Recipes.FirstOrDefault(x => x.Manifest.Id == recipeId);
        if (r is null) return;
        // The session and the lock make the page writable: depth is painted on the layers' own variants and saved
        // into this book, behind the same edit lock a variant's Rise page answers to.
        OpenRise(new Nfty.App.Rise.RecipeRiseSource(_book, r, seed, _bridge, _session, () => IsEditing));
    };

    /// <summary>A Rise page persisted depth: everything an editor save does, plus the editor that may be open
    /// underneath, whose draft holds the OLD depth maps and would write them back on its next Save.</summary>
    internal void OnRiseSaved(LoadedCookBook book)
    {
        OnEditorSaved(book);
        _openEditor?.AdoptExternalSave(book);
    }

    /// <summary>The editor persisted an ingredient; the session now holds the spliced graph. Rebuild
    /// the tree from it and reselect the same ingredient so its detail/thumbnails refresh in place.</summary>
    internal void OnEditorSaved(LoadedCookBook book)
    {
        ApplyBook(book, SelectedNode?.Id);
        // A color save ADDS a layer to the recipe, and the editor is still open on top of this page
        // with a reference panel listing that recipe's layers — which would now be missing the one
        // just created. The editor rebuilds it from the graph it is handed.
        _openEditor?.RefreshFromBook(book);
    }

    /// <summary>Writes <paramref name="next"/> through the one persist, then shows the saved graph with
    /// <paramref name="selectId"/> selected. The two steps every plain structural edit ends with.</summary>
    /// <param name="next">The edited graph.</param>
    /// <param name="selectId">The node to select afterwards, or null to keep the selection.</param>
    /// <returns>The saved graph.</returns>
    private async Task<LoadedCookBook> CommitAsync(LoadedCookBook next, string? selectId)
    {
        var saved = await CookBookPersistence.PersistAsync(_session, next);
        ApplyBook(saved, selectId);
        return saved;
    }

    /// <summary>Rebuild the tree from a swapped-in book and select the node with <paramref name="selectId"/>
    /// (root, a recipe, or an ingredient), falling back to the cookbook root.</summary>
    /// <param name="book">The swapped-in graph.</param>
    /// <param name="selectId">Which node to select afterwards.</param>
    /// <param name="revalidate">
    /// Whether to re-run <c>Validator</c> over the whole book. True for every edit that can change
    /// what is legal.
    ///
    /// <para>False for a <b>reorder</b>, and provably so rather than as an optimisation guess:
    /// <c>LayerDepth.MoveTo</c> re-seats one entry in a list, so the id set, the ingredients, the
    /// variants, the weights and the rules are all identical afterwards — every rule Validator applies
    /// sees the same inputs. <c>LayerDepth</c>'s own doc says as much ("Validator gains nothing for
    /// depth, because those bijection rules already ARE the depth invariant"). It is worth skipping
    /// because it is not cheap: <c>Validator</c> reads <i>every pixel of every non-Custom variant</i>
    /// to check grayscale, measured at 51 ms on a six-layer 1000x1000 book — synchronously, on the UI
    /// thread, per keystroke.</para>
    /// </param>
    private void ApplyBook(LoadedCookBook book, string? selectId, bool revalidate = true)
    {
        if (_disposed) return;
        // Which branches were open, before the tree they belong to stops existing. Selection was
        // already carried across by id; expansion has to be, for the same reason and by the same key.
        var open = OpenBranchIds(_fullRoot);

        _book = book;
        _fullRoot = BuildTree(book);
        Reopen(_fullRoot, open);
        Root = Filter(_fullRoot, SearchQuery);
        OnPropertyChanged(nameof(SearchSummary));
        OnPropertyChanged(nameof(TreeCountText));
        OnPropertyChanged(nameof(SearchFoundNothing));
        OnPropertyChanged(nameof(SearchEmptyText));
        RefreshCounts();
        if (revalidate) RefreshValidity();   // an edit can fix or introduce a problem; a reorder cannot
        SelectedNode = FindNode(Root, selectId) ?? Root;
    }

    private static HashSet<string> OpenBranchIds(ExplorerNode? node)
    {
        var open = new HashSet<string>(StringComparer.Ordinal);
        Walk(node);
        return open;

        void Walk(ExplorerNode? n)
        {
            if (n is null) return;
            if (n.IsExpanded) open.Add(n.Id);
            foreach (var c in n.Children) Walk(c);
        }
    }

    private static void Reopen(ExplorerNode? node, HashSet<string> open)
    {
        if (node is null) return;
        node.IsExpanded = open.Contains(node.Id);
        foreach (var c in node.Children) Reopen(c, open);
    }

    /// <summary>
    /// Whether this book can be edited at all, <b>saying why not</b> when it cannot.
    ///
    /// <para>One place, because there is one rule: edits need the lock open and a <c>.cbk</c> on disk
    /// to write to. Add and reorder had grown their own copies — the read-only sentence was written out
    /// verbatim twice — while <c>CanDeleteSelected</c> expressed the identical pair as a
    /// <c>CanExecute</c> that grays the button and explains nothing. Same rule, three shapes, and a
    /// wording fix that had to be made in two of them.</para>
    /// </summary>
    /// <param name="action">How to finish the sentence: "…then <paramref name="action"/>."</param>
    /// <returns>True when the edit may proceed; false after saying why it may not.</returns>
    private bool CanEditBook(string action)
    {
        if (!IsEditing)
        {
            _status.Warn($"Editing is locked. Use the lock button to unlock, then {action}.");
            return false;
        }
        if (_session.SourcePath is null)
        {
            _status.Warn("This view is read-only because it isn't backed by a .cbk file on disk.");
            return false;
        }
        return true;
    }

    /// <summary>
    /// The reorder callback a detail pane is handed, capturing the recipe's <b>id</b> and nothing else.
    ///
    /// <para>A separate method rather than a lambda in the switch arm, because a lambda written there
    /// closes over the whole switch scope — the <c>ExplorerNode</c> and, through its
    /// <c>Domain</c>, a <c>LoadedRecipe</c> holding every decoded <c>Image&lt;Rgba32&gt;</c> in that
    /// recipe — and the pane holds the delegate for its whole life, pinning the pre-reorder graph
    /// across every later save. Taking the id as a parameter makes the capture exactly one string.</para>
    /// </summary>
    /// <param name="recipe">The recipe whose id the callback should carry.</param>
    /// <returns>A move callback bound to that id.</returns>
    private Func<string, int, Task<LoadedCookBook?>> RecipeIdCallback(LoadedRecipe recipe)
    {
        string recipeId = recipe.Manifest.Id;
        return (ingredientId, depth) => MoveLayerAsync(recipeId, ingredientId, depth);
    }

    /// <summary>The rule-edit callback for one recipe, with its id hoisted out of the closure for
    /// the same reason <see cref="RecipeIdCallback"/> hoists it: capturing the node would store a
    /// LoadedRecipe — and every decoded image under it — on the pane for the pane's whole life.</summary>
    private Func<Func<RecipeManifest, RecipeManifest>, string, Task<LoadedCookBook?>> RuleEditCallback(
        LoadedRecipe recipe)
    {
        string recipeId = recipe.Manifest.Id;
        return (edit, what) => EditRulesAsync(recipeId, edit, what);
    }

    /// <summary>The change-size callback for one recipe, id hoisted out of the closure for the same
    /// reason <see cref="RuleEditCallback"/> hoists it.</summary>
    private Func<Dimensions?, Task<LoadedCookBook?>> CanvasEditCallback(LoadedRecipe recipe)
    {
        string recipeId = recipe.Manifest.Id;
        return canvas => SetRecipeCanvasAsync(recipeId, canvas);
    }

    /// <summary>
    /// Sets one recipe's canvas and saves the book: the Recipe pane's Change size. Same seam as
    /// <see cref="EditRulesAsync"/> - the edit lock, one write at a time, the persist, a revalidated
    /// tree. Core's <see cref="CookBookEdits.SetRecipeCanvas"/> refuses a size the recipe's art does
    /// not have (nfty never resizes art) in a product sentence, shown on the error card.
    /// </summary>
    /// <param name="recipeId">Which recipe.</param>
    /// <param name="canvas">Its new canvas, or null to follow the book's default.</param>
    /// <returns>The saved graph, or null when refused or failed - the reason already reported.</returns>
    internal async Task<LoadedCookBook?> SetRecipeCanvasAsync(string recipeId, Dimensions? canvas)
    {
        if (!CanEditBook("change the recipe's size")) return null;
        using var write = BeginWrite();
        if (write is null) return null;

        object? askedFrom = CurrentDetail;
        try
        {
            var book2 = CookBookEdits.SetRecipeCanvas(_book, recipeId, canvas);
            var book3 = await CookBookPersistence.PersistAsync(_session, book2);
            string? selectId = ReferenceEquals(CurrentDetail, askedFrom) ? recipeId : SelectedNode?.Id;
            // Not kept: the pane's size chip is projected in its constructor, so the rebuild shows it.
            ApplyBook(book3, selectId, revalidate: true);
            var recipe = book3.Recipes.First(r => r.Manifest.Id == recipeId);
            var size = CookBookCanvas.Of(book3.Manifest, recipe.Manifest);
            _status.Say(canvas is null
                ? $"“{recipe.Manifest.Name}” now follows the book's canvas, {CanvasWords.Of(size)}."
                : $"“{recipe.Manifest.Name}” is now {CanvasWords.Of(size)}.");
            return book3;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not change the size", ErrorText.For(ex));
            return null;
        }
    }

    /// <summary>
    /// The detail pane a reorder's tree rebuild must leave alone — the pane that ASKED for the move
    /// and has already applied it to itself. Null except for the duration of that rebuild.
    ///
    /// <para>An identity, not a bare flag. A reorder rewrites every PNG in the book, so on real art
    /// the write takes seconds and the user can navigate away mid-flight. A flag preserved whatever
    /// happened to be on screen when the write landed, which left the CookBook card sitting under a
    /// "CAT / RECIPE" header. Holding the pane itself means the guard can ask "is this still the one
    /// that asked?" and step aside when it is not.</para>
    /// </summary>
    private object? _keepDetailFor;

    /// <inheritdoc />
    public bool HasUnsavedWork => false;
    /// <inheritdoc />
    public bool IsBusy => _session.IsWriting;
    /// <inheritdoc />
    public async Task<bool> ConfirmLeaveAsync() { await _session.WaitForWriteAsync(); return true; }

    private IDisposable? BeginWrite()
    {
        var write = _session.TryBeginWrite();
        if (write is null) _status.Warn("Still saving the last change - try again in a moment.");
        return write;
    }

    /// <summary>
    /// Applies a rule edit to one recipe and saves the book, the same shape
    /// <see cref="MoveLayerAsync"/> uses: the pane asks, the Explorer owns the graph, the gate and
    /// the file. Rules are STRUCTURE, so the edit lock governs them exactly as it governs add,
    /// delete and reorder — the pencil's exemption is for pixels, not for what a recipe permits.
    /// </summary>
    /// <param name="recipeId">Which recipe.</param>
    /// <param name="edit">The manifest edit — one of the <c>RuleEdits</c> methods.</param>
    /// <param name="what">What to say the user could not do, if the lock refuses.</param>
    /// <returns>The saved graph, or null when refused or failed — in which case the reason has
    /// already been reported.</returns>
    internal async Task<LoadedCookBook?> EditRulesAsync(
        string recipeId, Func<RecipeManifest, RecipeManifest> edit, string what)
    {
        if (!CanEditBook(what)) return null;
        using var write = BeginWrite();
        if (write is null) return null;

        // Captured BEFORE the await: whatever is on screen when the write finishes may not be this.
        object? askedFrom = CurrentDetail;
        try
        {
            var book2 = CookBookEdits.EditRecipeManifest(_book, recipeId, edit);
            var book3 = await CookBookPersistence.PersistAsync(_session, book2);

            string? selectId = ReferenceEquals(CurrentDetail, askedFrom) ? recipeId : SelectedNode?.Id;
            // NOT kept: unlike a reorder, the pane has NOT already applied this to itself — the rule
            // list is projected from the manifest in the constructor, so letting the tree rebuild
            // the pane is what shows the new rule. revalidate: true, because a rule edit is exactly
            // the kind of change Validator has something to say about.
            ApplyBook(book3, selectId, revalidate: true);
            return book3;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not save the rule", ErrorText.For(ex));
            return null;
        }
    }

    /// <summary>
    /// Reorders one of a recipe's layers, saves the book, and rebuilds the tree onto the saved graph
    /// — the Recipe detail pane's reorder, routed through the one place that owns the edit lock, the
    /// source file and the cookbook graph.
    /// </summary>
    /// <param name="recipeId">Which recipe owns the layer.</param>
    /// <param name="ingredientId">The layer to move.</param>
    /// <param name="toDepth">Its new 1-based depth; <c>LayerDepth</c> clamps it to the stack.</param>
    /// <returns>The saved graph, or null when the move was refused or failed. Refusals are the same
    /// two the Add path checks and they are <b>said</b>, not thrown: reordering while locked is a
    /// user mistake with an obvious remedy, not an error.</returns>
    internal async Task<LoadedCookBook?> MoveLayerAsync(string recipeId, string ingredientId, int toDepth)
    {
        if (!CanEditBook("reorder the layers")) return null;
        using var write = BeginWrite();
        if (write is null) return null;
        // No special case here for a recipe that stacks a layer it does not carry. There used to be
        // one, because LayerRow.Index was the row's POSITION and got fed back as a depth, so the two
        // diverged on exactly that book. Numbering the rows from LayerDepth instead made the index a
        // depth by construction — the bandaid's premise, not just the bandaid, is gone.

        // Captured BEFORE the await: whatever is on screen when the write finishes may not be this.
        object? askedFrom = CurrentDetail;
        try
        {
            var book2 = CookBookEdits.MoveLayer(_book, recipeId, ingredientId, toDepth);
            var book3 = await CookBookPersistence.PersistAsync(_session, book2);

            // Navigating away mid-write is not an error and must not be undone by the write landing:
            // re-select the recipe only if the user is still looking at the pane that asked.
            string? selectId = ReferenceEquals(CurrentDetail, askedFrom) ? recipeId : SelectedNode?.Id;
            _keepDetailFor = askedFrom;
            try { ApplyBook(book3, selectId, revalidate: false); }
            finally { _keepDetailFor = null; }
            return book3;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not reorder layers", ErrorText.For(ex));
            return null;
        }
    }

    private static ExplorerNode? FindNode(ExplorerNode root, string? id)
    {
        if (id is null) return null;
        if (root.Id == id) return root;
        foreach (var r in root.Children)
        {
            if (r.Id == id) return r;
            var hit = r.Children.FirstOrDefault(n => n.Id == id);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>Recompute the visible tree from the unfiltered one, keeping the selection only if it
    /// survived (a filtered-away selection would leave the detail pane — and the mutating commands —
    /// pointing at a node the user can no longer see).</summary>
    private void ApplyFilter()
    {
        var selectedId = SelectedNode?.Id;
        Root = Filter(_fullRoot, SearchQuery);
        OnPropertyChanged(nameof(SearchSummary));
        OnPropertyChanged(nameof(TreeCountText));
        OnPropertyChanged(nameof(SearchFoundNothing));
        OnPropertyChanged(nameof(SearchEmptyText));
        // Only re-home an EXISTING selection; typing must not select the root out of nowhere (which
        // would also flip AddLabel and populate the detail pane as a side effect of searching).
        if (selectedId is not null) SelectedNode = FindNode(Root, selectedId) ?? Root;
    }

    /// <summary>The CONTENTS pane header count (the mockup's .hcount). While filtering it reports
    /// the match count, so a query that matches nothing reads as "0 matches" rather than as an
    /// unexplained empty tree; otherwise it reports the recipe count the header stands for.</summary>
    public string TreeCountText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SearchQuery)) return SearchSummary;
            int n = Root.Children.Count;
            return n == 1 ? "1 recipe" : $"{n} recipes";
        }
    }

    /// <summary>
    /// Whether the search matched nothing — the state that needs an empty state of its own.
    /// </summary>
    /// <remarks>
    /// The header badge already read "0 matches", and it was not enough: the tree still drew the
    /// CookBook root with nothing under it, which is indistinguishable from a book that holds
    /// nothing, and the count sits in the opposite corner from where the eye goes. This is the same
    /// rule the rules panel keeps — an empty state has to say WHICH emptiness it is, because one of
    /// them is undone by a click and the other is not.
    /// </remarks>
    public bool SearchFoundNothing =>
        !string.IsNullOrWhiteSpace(SearchQuery) && Root.Children.Count == 0;

    /// <summary>The query, quoted, for the empty state to name.</summary>
    public string SearchEmptyText => $"Nothing here matches “{SearchQuery.Trim()}”.";

    /// <summary>Empties the search box, which is the one click that undoes this emptiness.</summary>
    [RelayCommand]
    private void ClearSearch() => SearchQuery = "";

    /// <summary>Match count for the current query ("" when not filtering), so a zero-result query
    /// reads as such instead of an unexplained empty tree.</summary>
    public string SearchSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SearchQuery)) return "";
            int n = Root.Children.Count + Root.Children.Sum(r => r.Children.Count);
            return n == 1 ? "1 match" : $"{n} matches";
        }
    }

    private static ExplorerNode Filter(ExplorerNode root, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return root;
        var q = query.Trim();
        var recipes = new List<ExplorerNode>();
        foreach (var r in root.Children)
        {
            bool recipeMatches = Matches(r, q);
            var kept = recipeMatches ? r.Children.ToList() : r.Children.Where(i => Matches(i, q)).ToList();
            if (recipeMatches || kept.Count > 0)
                recipes.Add(r with { Children = kept });
        }
        return root with { Children = recipes };
    }

    /// <summary>Name or id, case-insensitive; an ingredient also matches on its variants' ids/names
    /// (variants aren't tree nodes, so this only decides whether the ingredient is shown).</summary>
    private static bool Matches(ExplorerNode n, string q)
    {
        if (n.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
            || n.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (n.Domain is (LoadedRecipe, LoadedIngredient ing))
            return ing.Manifest.Variants.Any(v =>
                v.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                || v.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        return false;
    }

    /// <summary>Toggle the edit lock. Its two badges carry the state; the status line stays free for guidance.</summary>
    [RelayCommand]
    private void ToggleLock()
    {
        IsEditing = !IsEditing;
        _status.Say("");
    }

    /// <summary>What the tree's rows say about being draggable, or null when they are not.
    ///
    /// <para>A tree row carries no drag grip - one would cost every row a 26px gutter in the app's
    /// narrowest pane - so the row itself is the handle and there is nothing on screen that looks
    /// like one. This is what the row has instead, and it names the keyboard path in the same breath
    /// for the reader who will never find a gesture by waving at it.</para></summary>
    public string? ReorderTip => CanReorderTree
        ? "Drag to reorder within this level - or Alt+Up / Alt+Down"
        : null;

    /// <summary>Tooltip that states the CURRENT state and what clicking will do.</summary>
    public string LockTip => IsEditing
        ? "Editing unlocked - click to lock"
        : "Editing locked - click to unlock";
    [RelayCommand]
    private async Task Add()
    {
        // Adding is GATED, not unbuilt — say why, rather than routing through the not-wired channel
        // (which prefixes "Not wired yet:" and told users a working feature didn't exist).
        if (!CanEditBook("add")) return;
        switch (SelectedNode?.Domain)
        {
            case LoadedRecipe recipe: await AddIngredientTo(recipe); return;
            case LoadedCookBook: await AddRecipe(); return;
            // Variants belong to the ingredient editor, which owns the draft + undo history — so
            // "Add variant" opens it there rather than pretending the action doesn't exist.
            case (LoadedRecipe r, LoadedIngredient i):
                _status.Say($"Add variants to “{i.Manifest.Name}” in the editor.");
                OpenEditor(i, r);
                return;
            default:
                _status.Warn("Select a cookbook, recipe or ingredient to add to.");
                return;
        }
    }

    private async Task AddRecipe()
    {
        // The wizard's "Resulting mix" needs the siblings the new weight will be normalized against.
        var siblings = _book.Recipes
            .Select(r => (r.Manifest.Name, Weight: _book.Manifest.RecipeWeights.GetValueOrDefault(r.Manifest.Id)))
            .ToList();
        var wizard = new NewRecipeViewModel(_dialogs, siblings, _book.Manifest.Canvas);   // the DEFAULT a new recipe starts at
        var result = await _dialogs.ShowAsync<NewRecipeViewModel>(wizard);
        if (result is null) return;   // canceled
        if (string.IsNullOrWhiteSpace(result.DerivedId))
        {
            await _dialogs.ShowErrorAsync("Invalid recipe", "The recipe needs a name.");
            return;
        }
        // The wizard offers "The Kitchen" as a destination and this branch used to be missing
        // entirely, so choosing it silently added the recipe to the CookBook anyway - a user choice
        // accepted and then discarded, which is worse than not offering it.
        if (result.Destination == RecipeDestination.LooseKitchen)
        {
            await CreateLooseRecipe(result);
            return;
        }
        using var write = BeginWrite();
        if (write is null || !CanEditBook("add a recipe")) return;
        if (_book.Recipes.Any(r => r.Manifest.Id == result.DerivedId))
        {
            await _dialogs.ShowErrorAsync("Duplicate recipe", $"A recipe “{result.DerivedId}” already exists.");
            return;
        }
        try
        {
            // A fresh recipe is intentionally empty; it is not yet generatable (ValidateRecipe would
            // flag the empty layerOrder), so it is NOT validated here — the user fills it via
            // "Add ingredient" next, and the cook path validates the whole book at generation time.
            // Null at the book default: the recipe states no size and follows the book.
            var empty = LoadedRecipe.Empty(result.DerivedId, result.Name);
            var recipe = result.Canvas is { } size
                ? new LoadedRecipe { Manifest = empty.Manifest with { Canvas = size }, Ingredients = empty.Ingredients }
                : empty;

            var book2 = CookBookEdits.UpsertRecipe(_book, recipe, result.Weight);
            await CommitAsync(book2, recipe.Manifest.Id);   // select the new (empty) recipe
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not add recipe", ErrorText.For(ex));
        }
    }

    private async Task AddIngredientTo(LoadedRecipe recipe)
    {
        var wizard = new NewIngredientViewModel(_dialogs);
        var result = await _dialogs.ShowAsync<NewIngredientViewModel>(wizard);
        if (result is null) return;   // canceled

        if (string.IsNullOrWhiteSpace(result.DerivedId))   // authoritative: never persist an empty id
        {
            await _dialogs.ShowErrorAsync("Invalid ingredient", "The ingredient needs a name.");
            return;
        }

        if (result.Destination == RecipeDestination.LooseKitchen)
        {
            await CreateLooseIngredient(result);
            return;
        }

        using var write = BeginWrite();
        if (write is null || !CanEditBook("add an ingredient")) return;
        if (!_book.TryRecipe(recipe.Manifest.Id, out var liveRecipe))
        {
            _status.Warn("That recipe was removed while the dialog was open. Select another recipe and try again.");
            return;
        }
        recipe = liveRecipe;
        var newIng = result.Build(CookBookCanvas.Of(_book.Manifest, recipe.Manifest));   // owns the blank image until adopted
        var adopted = false;                                 // true once the persisted book owns its image
        try
        {
            if (recipe.Ingredients.Any(i => i.Manifest.Id == newIng.Manifest.Id))
            {
                await _dialogs.ShowErrorAsync("Duplicate ingredient",
                    $"An ingredient “{newIng.Manifest.Id}” already exists in “{recipe.Manifest.Name}”.");
                return;
            }
            var problems = Validator.ValidateIngredient(newIng);
            if (problems.Count > 0)
            {
                await _dialogs.ShowErrorAsync("Invalid ingredient", Problems.Join(problems));
                return;
            }

            var book2 = CookBookEdits.UpsertIngredient(_book, recipe.Manifest.Id, newIng);
            var book3 = await CookBookPersistence.PersistAsync(_session, book2);
            adopted = true;   // book3 now owns newIng's image — don't dispose it below
            ApplyBook(book3, newIng.Manifest.Id);

            var recipe3 = book3.Recipe(recipe.Manifest.Id);
            var ing3 = recipe3.Ingredients.First(i => i.Manifest.Id == newIng.Manifest.Id);
            OpenEditor(ing3, recipe3);   // paint the blank variant; the editor's Save persists
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not add ingredient", ErrorText.For(ex));
        }
        finally
        {
            if (!adopted) newIng.Dispose();   // canceled early / validation failed / write failed → free it
        }
    }

    /// <summary>The "Loose (Kitchen)" destination for a recipe: the shared <see cref="LooseCreation"/>
    /// writes a standalone .rcp (never touching the open cookbook), then it is opened, as Landing does.</summary>
    private async Task CreateLooseRecipe(NewRecipeViewModel result)
    {
        var path = await _loose.NewRecipeAsync(result);
        if (path is null) return;   // canceled, or refused with an error card
        if (_looseRecipeFactory is null)
        {
            _status.Say($"Saved “{result.Name}” to {path}. Open it to add ingredients.");
            return;
        }
        if (!await MayLeaveBookAsync(result.Name))
        {
            _status.Say($"Saved “{result.Name}” to {path}. Open it from Landing to add ingredients.");
            return;
        }
        LoadedRecipe recipe;
        try { recipe = RecipeArchive.Read(path); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex)); return; }
        var book = LooseWorkspace.WrapRecipe(recipe);

        // Leave the way Close does, not by swapping the session under a live page: Open() disposes
        // the book this page (and every page above Landing) still shows. Pop first - that releases
        // the images - then the session may replace the book. Captured before popping, because
        // popping disposes this view model.
        var nav = _nav; var session = _session; var factory = _looseRecipeFactory; var recents = _recents;
        for (int n = nav.Pages.Count; n > 1; n--) nav.Back();
        session.Open(book, null);   // no source .cbk -> read-only; the session owns `book`
        nav.To(factory(book));
        recents?.Add(new RecentItem(recipe.Manifest.Name,
            $"loose recipe · {recipe.Ingredients.Count} ingredients", path, true));
    }

    /// <summary>Whether this book may be closed to open the new recipe: no write to it in flight, every
    /// page holding unsaved work agrees (the same walk the window's close makes), and the author says
    /// yes - opening the recipe closes the book, which is not what a button called Add suggests.</summary>
    private async Task<bool> MayLeaveBookAsync(string recipeName)
    {
        if (_session.IsWriting) return false;
        foreach (var page in _nav.Pages.OfType<IUnsavedWork>().Where(p => p.HasUnsavedWork || p.IsBusy).ToList())
            if (!await page.ConfirmLeaveAsync()) return false;
        return await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,
            "Open the new recipe?",
            $"“{recipeName}” opens on its own page, and “{_book.Manifest.Name}” closes. "
            + "Everything saved to the book stays saved.", "Open"));
    }

    /// <summary>The "Loose (Kitchen)" destination for an ingredient: the shared <see cref="LooseCreation"/>
    /// writes a standalone .igt (never touching the open cookbook), then it opens in a loose editor.</summary>
    private async Task CreateLooseIngredient(NewIngredientViewModel result)
    {
        var path = await _loose.NewIngredientAsync(result);
        if (path is null) return;   // canceled, or refused with an error card

        // Open the new .igt in a loose editor (a fresh copy; the editor owns the wrapper book).
        LoadedIngredient? ing = null;
        try
        {
            ing = IngredientArchive.Read(path);
            var book = LooseWorkspace.WrapIngredient(ing);   // the loose editor owns + disposes this
            _nav.To(_looseEditorFactory(ing, book, path));
            ing = null;   // ownership handed to the editor
        }
        catch (Exception ex)
        {
            ing?.Dispose();   // never reached the editor - free it
            await _dialogs.ShowErrorAsync("Could not open", ErrorText.For(ex));
        }
    }

    /// <summary>
    /// Brings a loose <c>.rcp</c> or <c>.igt</c> into the open CookBook.
    /// </summary>
    /// <remarks>
    /// <para>This used to say "isn't available yet" and do nothing else — honest, and still a button
    /// that did not work. Importing is how a Kitchen's loose parts get INTO a project, so a CookBook
    /// you cannot import into makes the Kitchen a place things only leave.</para>
    ///
    /// <para>Where an ingredient lands is decided by the SELECTION, not by asking: a layer belongs
    /// to a recipe, and the one you are looking at is the one you mean. With a recipe selected it
    /// goes there; with one of its layers selected it goes beside that layer; with the book itself
    /// selected there is no answer to guess at, so it says which recipe to pick rather than choosing
    /// one. A recipe has no such ambiguity — it goes into the book.</para>
    ///
    /// <para>Both paths go through the same seams the wizards use (<see cref="CookBookEdits"/> then
    /// <see cref="CookBookPersistence"/>), so an import is validated, saved and re-selected exactly
    /// as an Add is, and the edit lock governs it because adding a layer is structure.</para>
    /// </remarks>
    [RelayCommand]
    private async Task Import()
    {
        if (!CanEditBook("import into this cookbook")) return;

        // Pictures as well as parts. Importing a drawing is the way most people start a layer -
        // they have art before they have an .igt - and before this the only route in was to create
        // an empty ingredient, open the editor, and import the file into its blank variant.
        string? path = await _picker.OpenFileAsync("Import into this CookBook",
            ".rcp", ".igt", ".png", ".jpg", ".jpeg");
        if (path is null) return;   // canceled
        using var write = BeginWrite();
        if (write is null || !CanEditBook("import")) return;

        try
        {
            bool recipe = path.EndsWith(".rcp", StringComparison.OrdinalIgnoreCase);
            bool ingredient = path.EndsWith(".igt", StringComparison.OrdinalIgnoreCase);
            if ((recipe || ingredient) && (_book.Manifest.ItemMetadata is not null
                || (recipe ? ArchivePeek.IsRichRecipe(path) : ArchivePeek.IsRichIngredient(path))))
                await ImportReviewedCopy(path, ingredient);
            else if (recipe) await ImportRecipe(path);
            else if (ingredient) await ImportIngredient(path);
            else await ImportImage(path);
        }
        catch (Exception ex) when (!path.EndsWith(".rcp", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".igt", StringComparison.OrdinalIgnoreCase)
            && ImageImport.Unreadable(Path.GetFileName(path), ex) is { } sentence)
        {
            // A picture's own failures in the product's words, never the decoder's or the OS's.
            await _dialogs.ShowErrorAsync("Can't import that picture", sentence);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not import", ErrorText.For(ex));
        }
    }

    // A metadata-aware part or destination must not take the old in-place upsert path, which can
    // replace an owner and erase its declarations. Freeze the selected recipe and the open book's
    // source identity; use the exact same review/digest/fresh-copy workflow as the metadata editor.
    private async Task ImportReviewedCopy(string path, bool ingredient)
    {
        string? target = !ingredient ? null : SelectedNode?.Domain switch
        {
            LoadedRecipe r => r.Manifest.Id,
            (LoadedRecipe r, LoadedIngredient _) => r.Manifest.Id,
            _ => null,
        };
        if (ingredient && target is null)
        {
            _status.Warn("Select the recipe to import the layer into first - a layer belongs to one recipe.");
            return;
        }
        var book = _book;
        string source = _session.SourcePath ?? throw new InvalidOperationException("Open a saved CookBook before importing a part.");
        string digest = book.SourceSha256 ?? throw new InvalidOperationException("Reopen this CookBook before reviewing a new-copy import.");
        double weight = book.Manifest.RecipeWeights.Count > 0 ? book.Manifest.RecipeWeights.Values.Average() : 100;
        bool Current() => IsEditing && ReferenceEquals(_session.Current, book) && _session.SourcePath == source;
        Task Run(string job, Func<CancellationToken, Task> work) => BusyViewModel.RunAsync(_dialogs, job,
            Path.GetFileName(source), (_, ct) => Task.Run(async () => { await work(ct); return true; }, ct), cancellable: true);
        string? saved = await PortableImportFlow.SaveReviewedCopy(_dialogs, _picker, source, path, target, weight, Current, Run, digest);
        if (saved is not null) _status.Say($"Saved reviewed new CookBook {Path.GetFileName(saved)}. The original stays open and unchanged.");
    }

    /// <summary>Adds a loose recipe to the book, at the weight its siblings average.</summary>
    /// <remarks>
    /// The average rather than a literal 100: a book whose recipes are weighted 10 and 20 would
    /// otherwise get a newcomer that outweighs both of them put together, which is a mix nobody
    /// asked for. An empty book falls back to 100, which is the number the wizard also starts from.
    /// </remarks>
    private async Task ImportRecipe(string path)
    {
        var recipe = RecipeArchive.Read(path);
        try
        {
            double weight = _book.Manifest.RecipeWeights.Count > 0
                ? _book.Manifest.RecipeWeights.Values.Average()
                : 100;

            var replaced = _book.Recipes.FirstOrDefault(r => r.Manifest.Id == recipe.Manifest.Id);
            // A loose recipe of any size joins without a picture being touched: art that is not the
            // book's default stamps the recipe's own canvas. The adopted recipe SHARES the incoming
            // one's ingredients, so only `recipe` is ever disposed.
            var (joining, adopted) = CookBookEdits.AdoptCanvas(_book, recipe);
            var next = CookBookEdits.UpsertRecipe(_book, joining, weight);
            var saved = await CookBookPersistence.PersistAsync(_session, next);
            recipe = null;   // persistence has adopted the incoming graph
            if (replaced is not null) DisposeOrphans(replaced.Ingredients.SelectMany(i => i.VariantImages.Values), saved);
            ApplyBook(saved, SelectedNode?.Id);
            string name = Path.GetFileNameWithoutExtension(path);
            _status.Say(adopted is { } size
                ? $"Imported recipe “{name}” at its own canvas, {CanvasWords.Of(size)}."
                : $"Imported recipe “{name}”.");
        }
        finally { recipe?.Dispose(); }
    }

    /// <summary>Adds a loose ingredient to whichever recipe the selection is in.</summary>
    private async Task ImportIngredient(string path)
    {
        // The recipe the selection is in: the recipe itself, or the one that owns the selected
        // layer. Neither means the book node is selected, and there is nothing to infer from that.
        LoadedRecipe? target = SelectedNode?.Domain switch
        {
            LoadedRecipe r => r,
            (LoadedRecipe r, LoadedIngredient _) => r,
            _ => null,
        };
        if (target is null)
        {
            _status.Warn("Select the recipe to import the layer into first — a layer belongs to one recipe.");
            return;
        }

        var ing = IngredientArchive.Read(path);
        try
        {
            var replaced = target.Ingredients.FirstOrDefault(i => i.Manifest.Id == ing.Manifest.Id);
            var next = CookBookEdits.UpsertIngredient(_book, target.Manifest.Id, ing);
            var saved = await CookBookPersistence.PersistAsync(_session, next);
            ing = null;   // persistence has adopted the incoming graph
            if (replaced is not null) DisposeOrphans(replaced.VariantImages.Values, saved);
            ApplyBook(saved, SelectedNode?.Id);
            _status.Say($"Imported “{Path.GetFileNameWithoutExtension(path)}” into {target.Manifest.Name}.");
        }
        finally { ing?.Dispose(); }
    }
    /// <summary>
    /// Builds a layer out of a picture, in whichever recipe the selection is in.
    /// </summary>
    /// <remarks>
    /// <para>The same destination rule <see cref="ImportIngredient"/> follows, and the same two
    /// seams - <c>CookBookEdits</c> then <c>CookBookPersistence</c> - so an imported picture is
    /// validated, saved and re-selected exactly as an Add is.</para>
    /// <para>It lands in the EDITOR afterwards, like every other way of creating a layer here does.
    /// A picture is a starting point: the author almost always wants to look at it composited
    /// against the rest of the stack, and the editor is the only place that shows that.</para>
    /// </remarks>
    /// <param name="path">The picture to import.</param>
    private async Task ImportImage(string path)
    {
        LoadedRecipe? target = SelectedNode?.Domain switch
        {
            LoadedRecipe r => r,
            (LoadedRecipe r, LoadedIngredient _) => r,
            _ => null,
        };
        if (target is null)
        {
            _status.Warn("Select the recipe to import the image into first - a layer belongs to one recipe.");
            return;
        }

        using var form = new ImportImageViewModel(_dialogs, path, CookBookCanvas.Of(_book.Manifest, target.Manifest), _bridge,
            target.Ingredients.Select(i => i.Manifest.Id).ToList());

        // Read and checked BEFORE the form is shown. A dialog that opens onto an unreadable file or
        // a wrong-sized picture, only to refuse when the button is pressed, makes the reader fill in
        // a form for nothing.
        if (form.TryLoad() is { } refusal)
        {
            await _dialogs.ShowErrorAsync("Cannot import that image", refusal);
            return;
        }

        var result = await _dialogs.ShowAsync<ImportImageViewModel>(form);
        if (result is null) return;   // canceled

        var newIng = result.Build();   // ours until the persisted book adopts its image
        var adopted = false;
        try
        {
            var problems = Validator.ValidateIngredient(newIng);
            if (problems.Count > 0)
            {
                await _dialogs.ShowErrorAsync("Invalid ingredient", Problems.Join(problems));
                return;
            }

            var book2 = CookBookEdits.UpsertIngredient(_book, target.Manifest.Id, newIng);
            var book3 = await CookBookPersistence.PersistAsync(_session, book2);
            adopted = true;
            ApplyBook(book3, newIng.Manifest.Id);
            _status.Say($"Imported \u201c{result.SourceLeaf}\u201d as {newIng.Manifest.Name}.");

            var recipe3 = book3.Recipe(target.Manifest.Id);
            var ing3 = recipe3.Ingredients.First(i => i.Manifest.Id == newIng.Manifest.Id);
            OpenEditor(ing3, recipe3);
        }
        finally
        {
            if (!adopted) newIng.Dispose();
        }
    }

    [RelayCommand] private void SelectNode(ExplorerNode node) => SelectedNode = node;

    private bool CanEditSelected() => IsEditing && _session.SourcePath is not null && SelectedNode is not null;

    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private async Task EditSelected()
    {
        if (!CanEditSelected() || SelectedNode is not { } node) return;
        await EditNodeAsync(node);
    }

    /// <summary>Opens the settings card for a node: book settings for the CookBook, the rename card for
    /// a recipe or layer. The panes' titles call it on click, locked or not, as the CookBook card's
    /// title does: reading is not an edit, and the save re-checks the lock itself.</summary>
    /// <param name="node">The node to edit.</param>
    /// <returns>A task that completes when the card closes.</returns>
    internal async Task EditNodeAsync(ExplorerNode node)
    {
        if (node.Kind == ExplorerNodeKind.CookBook) { await ShowBookSettingsAsync(); return; }
        string? recipeId = node.Domain switch
        {
            LoadedRecipe r => r.Manifest.Id,
            (LoadedRecipe r, LoadedIngredient _) => r.Manifest.Id,
            _ => null,
        };
        if (recipeId is null) return;
        await _dialogs.ShowAsync<object>(new ItemSettingsDialogViewModel(_dialogs,
            node.IsRecipe ? "Edit Recipe" : "Edit Ingredient", node.Name,
            name => CommitBookSettingsAsync(book =>
            {
                if (node.IsRecipe)
                    return CookBookEdits.EditRecipeManifest(book, recipeId, m => m with { Name = name });
                var recipe = book.Recipe(recipeId);
                var ingredient = recipe.Ingredients.First(i => i.Manifest.Id == node.Id);
                return CookBookEdits.UpsertIngredient(book, recipeId, new LoadedIngredient
                {
                    Manifest = ingredient.Manifest with { Name = name },
                    VariantImages = ingredient.VariantImages,
                    Depths = ingredient.Depths,
                });
            })));
    }
    /// <summary>Clicking a layer in the recipe detail jumps to that ingredient in the tree.</summary>
    [RelayCommand]
    private void OpenIngredient(string id)
    {
        var node = FindNode(Root, id);
        if (node is not null) SelectedNode = node;
        else _status.Warn($"“{id}” isn't in the current view (a filter may be hiding it).");
    }

    // Delete needs edit-mode ON, a source .cbk to write to, and a recipe/ingredient selected
    // (the cookbook root is never deletable — close the book instead).
    private bool CanDeleteSelected() =>
        IsEditing && _session.SourcePath is not null
        && SelectedNode?.Kind is ExplorerNodeKind.Recipe or ExplorerNodeKind.Ingredient;

    [RelayCommand(CanExecute = nameof(CanDeleteSelected))]
    private async Task DeleteSelected()
    {
        if (SelectedNode is not { } node) return;
        var ok = await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,
            "Delete?", $"Delete “{node.Name}” — this can’t be undone.", "Delete"));
        if (!ok || !CanEditBook("delete")) return;
        using var write = BeginWrite();
        if (write is null) return;
        // Ingredient ids are local to a Recipe, and ids at different domain levels may coincide.
        // Resolve the confirmed target by its kind and owning Recipe rather than a global id scan.
        var currentNode = node.Domain switch
        {
            (LoadedRecipe recipe, LoadedIngredient ingredient) => _fullRoot.Children
                .FirstOrDefault(r => r.Id == recipe.Manifest.Id)?.Children
                .FirstOrDefault(i => i.Id == ingredient.Manifest.Id),
            LoadedRecipe recipe => _fullRoot.Children.FirstOrDefault(r => r.Id == recipe.Manifest.Id),
            _ => null,
        };
        if (currentNode is null) return;
        node = currentNode;
        try
        {
            LoadedCookBook book2;
            string? parentId;
            IEnumerable<PixelImage> removed;
            if (node.Domain is (LoadedRecipe r, LoadedIngredient i))
            {
                book2 = CookBookEdits.RemoveIngredient(_book, r.Manifest.Id, i.Manifest.Id);
                parentId = r.Manifest.Id; removed = i.VariantImages.Values;
            }
            else if (node.Domain is LoadedRecipe rr)
            {
                book2 = CookBookEdits.RemoveRecipe(_book, rr.Manifest.Id);
                parentId = Root.Id; removed = rr.Ingredients.SelectMany(i => i.VariantImages.Values);
            }
            else return;   // cookbook root — not deletable (also gated by CanExecute)

            var book3 = await CookBookPersistence.PersistAsync(_session, book2);
            DisposeOrphans(removed, book3);
            ApplyBook(book3, parentId);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not delete", ErrorText.For(ex));
        }
    }

    // ---- tree reorder --------------------------------------------------------------------------

    /// <summary>
    /// Whether a node in the Contents tree can be dragged to a new place among its siblings.
    /// </summary>
    /// <remarks>
    /// <para>The lock and a source file, like every other structural edit here — and one gate the
    /// others do not need: <b>a filtered tree cannot be reordered</b>. What the reader sees while a
    /// search is running is a subset of each parent's children, so "put this one third" names a
    /// third row that is not the third layer, and the move would land somewhere the screen never
    /// showed. Rather than translate between the two orders and hope, the affordance goes quiet
    /// until the query is cleared.</para>
    /// </remarks>
    public bool CanReorderTree =>
        IsEditing && _session.SourcePath is not null && string.IsNullOrWhiteSpace(SearchQuery);

    /// <summary>The node whose <c>Children</c> contains <paramref name="node"/>, or null for the
    /// root (and for a node from a tree this Explorer is not showing).</summary>
    internal ExplorerNode? ParentOf(ExplorerNode node) => Parent(Root, node);

    private static ExplorerNode? Parent(ExplorerNode from, ExplorerNode target)
    {
        foreach (var child in from.Children)
        {
            if (ReferenceEquals(child, target)) return from;
            if (Parent(child, target) is { } found) return found;
        }
        return null;
    }

    /// <summary>Whether this node is one the tree lets the reader move at all: a Recipe or an
    /// Ingredient, never the single root, and never an only child.</summary>
    internal bool CanMove(ExplorerNode node) =>
        CanReorderTree && node is not null && !node.IsRoot
        && ParentOf(node) is { } parent && parent.Children.Count > 1;

    /// <summary>
    /// Moves a node to a SLOT among its siblings — the gap the drop line is sitting in, where 0 is
    /// above the first sibling and <c>Count</c> is below the last.
    /// </summary>
    /// <param name="node">The Recipe or Ingredient being moved.</param>
    /// <param name="slot">The gap to drop it into.</param>
    /// <returns>True when something actually moved and was saved.</returns>
    public Task<bool> MoveNodeAsync(ExplorerNode node, int slot)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (ParentOf(node) is not { } parent) return Task.FromResult(false);

        int from = IndexIn(parent, node);
        if (from < 0) return Task.FromResult(false);

        // A slot below the dragged row is one place higher once that row is lifted out of the list —
        // the same correction the Recipe pane's layer drag makes, and for the same reason.
        int to = Math.Clamp(slot > from ? slot - 1 : slot, 0, parent.Children.Count - 1);
        return to == from ? Task.FromResult(false) : MoveNodeToAsync(node, to);
    }

    /// <summary>Moves a node by whole places — what Alt+Up and Alt+Down do. Clamped, so a nudge at
    /// either end is a no-op rather than an error, and therefore not a pointless save either.</summary>
    /// <param name="node">The Recipe or Ingredient being moved.</param>
    /// <param name="places">Negative moves it up the list, positive down.</param>
    /// <returns>True when something actually moved and was saved.</returns>
    public Task<bool> MoveNodeByAsync(ExplorerNode node, int places)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (ParentOf(node) is not { } parent) return Task.FromResult(false);
        int from = IndexIn(parent, node);
        if (from < 0) return Task.FromResult(false);
        int to = Math.Clamp(from + places, 0, parent.Children.Count - 1);
        return to == from ? Task.FromResult(false) : MoveNodeToAsync(node, to);
    }

    private static int IndexIn(ExplorerNode parent, ExplorerNode node)
    {
        for (int i = 0; i < parent.Children.Count; i++)
            if (ReferenceEquals(parent.Children[i], node)) return i;
        return -1;
    }

    /// <summary>
    /// The one place a tree move is written. Two different edits wear one gesture: a Recipe move is
    /// PRESENTATION and an Ingredient move is the paint order.
    /// </summary>
    /// <remarks>
    /// The status line says which, every time, because they are not the same act and the tree cannot
    /// show the difference: moving a layer moves which RNG draw reaches it, so the same seed over the
    /// reordered book rolls different variants and the collection is a different collection — while
    /// moving a Recipe cannot change a single asset, because <c>WeightedRoller.Prepare</c> sorts its
    /// keys ordinally before it rolls anything.
    /// </remarks>
    private async Task<bool> MoveNodeToAsync(ExplorerNode node, int toIndex)
    {
        if (!CanEditBook("reorder")) return false;
        using var write = BeginWrite();
        if (write is null) return false;

        try
        {
            LoadedCookBook edited;
            string said;
            switch (node.Kind)
            {
                case ExplorerNodeKind.Recipe:
                    edited = CookBookEdits.MoveRecipe(_book, node.Id, toIndex);
                    said = $"Moved “{node.Name}” to #{toIndex + 1}. Listing only - the assets are unchanged.";
                    break;

                case ExplorerNodeKind.Ingredient when node.Domain is (LoadedRecipe recipe, _):
                    // The tree lists layers bottom-first, exactly as the Recipe pane's table does, so
                    // the row index and the 1-based depth are the same number one apart.
                    edited = CookBookEdits.MoveLayer(_book, recipe.Manifest.Id, node.Id, toIndex + 1);
                    said = $"Moved “{node.Name}” to depth {toIndex + 1} - the same seed now rolls a different collection.";
                    break;

                default:
                    return false;
            }

            await CommitAsync(edited, node.Id);
            _status.Say(said);
            return true;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not reorder", ErrorText.For(ex));
            return false;
        }
    }

    /// <summary>
    /// Removes one variant from a layer and saves the book.
    /// </summary>
    /// <remarks>
    /// <para>The Ingredient pane asks - it knows which row was selected and what it is called - and
    /// this writes, because the book, the session and the reload live here. The same split the pane's
    /// other actions already use, and the same two seams <see cref="DeleteSelected"/> uses:
    /// <c>CookBookEdits</c> then <c>CookBookPersistence</c>.</para>
    /// <para>Validated before it is persisted, like <c>AddIngredientTo</c>: the remaining variants
    /// can be left with zero total weight, which makes the layer unrollable, and nothing on the
    /// persistence path would have said so.</para>
    /// </remarks>
    /// <param name="recipe">The recipe holding the layer.</param>
    /// <param name="ingredient">The layer holding the variant.</param>
    /// <param name="variantId">The variant to remove.</param>
    private async Task DeleteVariantAsync(LoadedRecipe recipe, LoadedIngredient ingredient, string variantId)
    {
        if (!CanEditBook("delete a variant")) return;
        using var write = BeginWrite();
        if (write is null) return;
        if (!_book.TryRecipe(recipe.Manifest.Id, out var liveRecipe)
            || liveRecipe.Ingredients.FirstOrDefault(i => i.Manifest.Id == ingredient.Manifest.Id) is not { } liveIngredient)
        {
            _status.Warn("That layer was removed while the dialog was open. Select another layer and try again.");
            return;
        }
        recipe = liveRecipe;
        ingredient = liveIngredient;
        try
        {
            if (!ingredient.VariantImages.TryGetValue(variantId, out var orphan)) orphan = null;

            var book2 = CookBookEdits.RemoveVariant(_book, recipe.Manifest.Id,
                ingredient.Manifest.Id, variantId);

            var trimmed = book2.Recipe(recipe.Manifest.Id)
                .Ingredients.First(i => i.Manifest.Id == ingredient.Manifest.Id);
            var problems = Validator.ValidateIngredient(trimmed);
            if (problems.Count > 0)
            {
                await _dialogs.ShowErrorAsync("Cannot delete that variant", Problems.Join(problems));
                return;
            }

            var book3 = await CookBookPersistence.PersistAsync(_session, book2);
            if (orphan is not null) DisposeOrphans([orphan], book3);
            ApplyBook(book3, ingredient.Manifest.Id);
            _status.Say($"Deleted a variant from \u201c{ingredient.Manifest.Name}\u201d.");
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not delete", ErrorText.For(ex));
        }
    }

    /// <summary>Runs the cook dialog, and opens what it made when it says so.</summary>
    /// <remarks>
    /// The dialog returns the output FOLDER when the user presses Open Set and null on every other
    /// exit, so the ordinary Close still just closes. Reading the Set is done here rather than in
    /// the dialog because whoever loads a <see cref="LoadedSet"/> owns disposing it, and the browser
    /// is what takes that ownership - a dialog that loaded one and then failed to navigate would
    /// leak every decoded asset in the collection.
    /// </remarks>
    private async Task OpenCookDialogAsync()
    {
        if (await _dialogs.ShowAsync<object>(_cookFactory(_book)) is not string dir) return;
        if (_setBrowserFactory is null || dir.Length == 0) return;

        // Behind the busy card, like opening a Set from Landing: reading one unpacks it and parses a
        // JSON file per asset, which froze the window for as long as it took when it ran right here.
        LoadedSet set;
        var par = _threads?.Current ?? Nfty.Core.Parallelism.Default;
        try
        {
            set = await BusyViewModel.RunAsync(_dialogs, "Opening Set", "Reading the collection…",
                (busy, ct) => SetReader.ReadCurrentAsync(dir, ct), cancellable: true);
        }
        catch (OperationCanceledException) { return; }   // the user stopped it: nothing opened
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not open the set", ErrorText.For(ex));
            return;
        }
        _nav.To(_setBrowserFactory(set));
    }

    private void RebuildCrumbs()
    {
        // Each segment carries the node it names, so the trail navigates rather than just reporting.
        var parts = new List<(string Text, ExplorerNode? Target)> { (Root.Name, Root) };
        switch (SelectedNode?.Kind)
        {
            case ExplorerNodeKind.Recipe:
                parts.Add((SelectedNode.Name, SelectedNode));
                break;
            case ExplorerNodeKind.Ingredient when SelectedNode.Domain is (LoadedRecipe r, LoadedIngredient i):
                // The ingredient node knows its recipe as a domain object, not as a tree node, so the
                // middle segment resolves back to the node that owns it.
                parts.Add((r.Manifest.Name, Root.Children.FirstOrDefault(c => ReferenceEquals(c.Domain, r))));
                parts.Add((i.Manifest.Name, SelectedNode));
                break;
        }
        Crumbs = parts
            .Select((p, idx) => new Crumb(p.Text, idx == parts.Count - 1, idx > 0, p.Target))
            .ToList();
        OnPropertyChanged(nameof(Crumbs));
    }

    private bool _disposed;
    /// <summary>Frees the current detail pane and its display bitmaps.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        (CurrentDetail as IDisposable)?.Dispose();
    }

    private static void DisposeOrphans(
        IEnumerable<PixelImage> oldImages,
        LoadedCookBook adopted)
    {
        var retained = adopted.Recipes.SelectMany(r => r.Ingredients)
            .SelectMany(i => i.VariantImages.Values).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var image in oldImages)
            if (!retained.Contains(image)) image.Dispose();
    }
}
