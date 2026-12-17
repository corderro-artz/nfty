using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Imaging;
using Nfty.App.Services;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.App.ViewModels;

/// <summary>The editor's drawing tools.</summary>
public enum EditorTool
{
    /// <summary>Freehand painting.</summary>
    Brush,

    /// <summary>Freehand erasing.</summary>
    Eraser,

    /// <summary>A filled rectangle.</summary>
    Rectangle,

    /// <summary>A filled ellipse.</summary>
    Circle,

    /// <summary>A filled triangle.</summary>
    Triangle,

    /// <summary>A straight line between where the drag started and where it ended.</summary>
    Line,

    /// <summary>Marks a rectangular region, then drags it somewhere else.</summary>
    Select,

    /// <summary>Flood-fills the region under the pointer.</summary>
    Fill,
}

/// <summary>A variant in the editor filmstrip. Observable so rename/reweight update the bound
/// filmstrip entry in place (no collection-item replacement / selection churn).</summary>
public partial class EditorVariant : ObservableObject
{
    /// <summary>The variant's id.</summary>
    public string Id { get; }
    [ObservableProperty] private string _name;
    [ObservableProperty] private double _weight;
    [ObservableProperty] private Bitmap _thumbnail;

    /// <summary>Drives the .vcard selected treatment. The filmstrip is an ItemsControl (not a
    /// Selector), so selection has to travel on the item itself.</summary>
    [ObservableProperty] private bool _isSelected;

    /// <summary>Creates a row in the editor's variant strip.</summary>
    /// <param name="id">The variant's id.</param>
    /// <param name="name">Its display name.</param>
    /// <param name="weight">Its roll weight.</param>
    /// <param name="thumbnail">A rendered swatch.</param>
    public EditorVariant(string id, string name, double weight, Bitmap thumbnail)
    { Id = id; _name = name; _weight = weight; _thumbnail = thumbnail; }
}

/// <summary>Ingredient Editor: the canvas/colorize/preview screen reached from an Ingredient's
/// detail pane. Wired to the real opened ingredient — the filmstrip is its actual variants with
/// rendered thumbnails and independent value-map/color histories. Borrows book graphs; owns display
/// images and the current saved ingredient on the loose path. Saves clear only the exported revision.</summary>
public partial class IngredientEditorViewModel : ViewModelBase, IDisposable, IUnsavedWork, IZoomPan, Nfty.App.Viewer.ILiveViewerSource
{
    private readonly INavigationService _nav;
    private readonly IImageBridge _bridge;
    // Not readonly: a save that adds a layer produces a new graph, and this must point at the recipe
    // in THAT graph or the reference panel keeps describing the one before it.
    private LoadedRecipe _recipe;
    private readonly ICookBookSession _session;
    private readonly IDialogService _dialogs;
    private readonly IFilePickerService _picker;
    // Set → save straight to this .igt, not into a cookbook. Not readonly: saving color art as a
    // NEW ingredient on the loose path means writing a different file, and the editor then targets it.
    private string? _looseSavePath;
    private readonly LoadedCookBook? _ownedBook;   // the synthetic wrapper book, owned only on the loose path
    // The owning book's edit lock, or null when there is no book to lock (the loose .igt path).
    // Read live rather than snapshotted at open, so the property cannot go stale — though in
    // practice it cannot change while this page is up: the lock's only control is on the Explorer,
    // which the editor covers.
    private readonly Func<bool>? _isEditing;
    private LoadedIngredient _ing;
    private IngredientDraft _draft;
    private long _draftRevision;

    private void MarkEdited() { _draftRevision++; IsDirty = true; }

    // One undo stack per variant per surface. The two are separate on purpose: undoing a color
    // stroke must not reach back into value-map edits made before the mode was switched, and they
    // hold different pixel types, so a single shared stack could not compile in the first place.
    private readonly Dictionary<string, EditHistory<GrayPixel>> _history = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EditHistory<Rgba32>> _colorHistory = new(StringComparer.Ordinal);

    // Per-variant depth maps, seeded from the loaded ingredient and owned by this VM from then on —
    // mirrors _history/_colorHistory. NextVariantId reuses the smallest free "variant-N" id, so a
    // stale entry left here after a delete would be inherited by the next variant added under that
    // id (see DeleteVariant); Save writes only the keys that still name a surviving draft variant.
    private readonly Dictionary<string, DepthMap> _depths;

    [ObservableProperty] private EditorTool _activeTool = EditorTool.Brush;
    [ObservableProperty] private int _brushValue = 128;
    // Set from the canvas in the constructor: a fixed 8 covers an entire 8x8 variant in one stamp,
    // so the brush arrived unusable on a small canvas and every author's first act was to shrink it.
    [ObservableProperty] private int _brushSize = 8;
    [ObservableProperty] private LayerKind _mode;
    [ObservableProperty] private double _hueMin, _hueMax = 360, _satMin = 40, _satMax = 100;
    [ObservableProperty] private int _hueQuantize = 12, _satQuantize = 4;
    [ObservableProperty] private string _fixedColor = "hex:d6249f";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RiseCommand))]
    [NotifyPropertyChangedFor(nameof(CanRise))]
    private EditorVariant? _selectedVariant;
    [ObservableProperty] private Bitmap _canvas = default!;
    [ObservableProperty] private Bitmap _preview = default!;
    private int _previewSalt;

    // Inline rename/reweight of the selected variant. Mirror the selection; write valid changes
    // through to the draft + filmstrip. _syncingSelection suppresses write-back while we push a new
    // selection's values into these fields.
    private bool _syncingSelection;
    [ObservableProperty] private string _selectedName = "";
    [ObservableProperty] private double _selectedWeight = 1;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(RiseCommand))]
    [NotifyPropertyChangedFor(nameof(CanRise))]
    [NotifyPropertyChangedFor(nameof(RiseTip))]
    [NotifyPropertyChangedFor(nameof(SaveNoteText))]
    private bool _isDirty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(RiseCommand))]
    [NotifyPropertyChangedFor(nameof(CanRise))]
    private bool _isSaving;

    // Builds the Rise page; null on an editor built without one (the Rise button then stays dim).
    private readonly Func<Nfty.App.Rise.RiseSource, RiseViewModel>? _rise;

    /// <summary>Raised after a successful Save with the newly-spliced graph, so a listener
    /// (Explorer) can rebuild its tree in place instead of reloading the whole archive.</summary>
    public event Action<LoadedCookBook>? Saved;

    /// <summary>Raised when this editor is disposed, so a listener holding it can let go. Without it
    /// the Explorer would keep a disposed editor and call into it on the next save.</summary>
    public event Action? Closed;

    /// <summary>
    /// Re-points this editor at a freshly-spliced graph and rebuilds what it derives from it.
    /// </summary>
    /// <remarks>
    /// The reference panel lists the recipe's OTHER layers, read once when the editor opened. A
    /// color save adds a layer to that recipe, so without this the panel goes on describing a
    /// recipe that no longer exists — missing the layer the author just made. The draft, the undo
    /// stacks and the canvas are untouched: only the surroundings changed.
    /// </remarks>
    /// <param name="book">The graph the save produced.</param>
    internal void RefreshFromBook(LoadedCookBook book)
    {
        if (book.Recipes.FirstOrDefault(r => r.Manifest.Id == _recipe.Manifest.Id) is not { } fresh) return;
        _recipe = fresh;
        InvalidateStack();
        BuildReferences();
        RebuildSurfaces();
    }

    /// <summary>Save is offered for any edited ingredient with a known source file.
    ///
    /// <para>There is no longer a per-variant image gate. It existed because a session-added Custom
    /// variant genuinely had no pixels anywhere; now every variant of a Custom draft carries a
    /// <see cref="ColorMap"/> from the moment it is added, so the worst case is saving a blank
    /// layer — exactly what adding an unpainted variant to a Dynamic layer has always done.</para></summary>
    public bool CanSave => IsDirty && !IsSaving && !IsReadOnly
        && (_looseSavePath is not null || _session.SourcePath is not null);

    /// <summary>
    /// Whether the owning CookBook's edit lock is closed, so nothing here can be written back.
    /// </summary>
    /// <remarks>
    /// <para>THE PENCIL IS NOT GATED BY THE LOCK AND SAVE MUST BE. Opening the editor on a
    /// read-only book is deliberate — it is also how you LOOK at a layer, which is why
    /// <c>EditIngredientCommand</c> carries no <c>CanExecute</c> — but looking is not writing, and
    /// Save here does not write a pixel: it rewrites the layer's manifest, can change its KIND and
    /// its whole colorization, and persists the entire book. The Explorer refuses add, delete and
    /// reorder for exactly that reason while saying "read-only" in the titlebar and the status bar;
    /// this path did all three of those things anyway, with nothing anywhere disagreeing.</para>
    ///
    /// <para>Painting stays live. A read-only editor is a scratch surface — undo, the filmstrip, the
    /// colorize rail and both previews all work — and the one thing that cannot happen is the thing
    /// the lock exists to prevent. <see cref="SaveNoteText"/> says so from the moment the page
    /// opens rather than at the press, because a disabled button with no reason given is the defect
    /// this app has already fixed twice elsewhere.</para>
    /// </remarks>
    public bool IsReadOnly => _isEditing is not null && !_isEditing();

    /// <summary>Whether what this editor is going to write composites as-is rather than being
    /// colorized.
    ///
    /// <para>Read from the <em>draft</em>, not from the loaded manifest. The two agree on open and
    /// diverge exactly once — when a color save converts the draft — and from that moment the draft
    /// is the truth: asking the manifest would re-prompt for the conversion on every subsequent save
    /// and offer grayscale painting on a layer whose value-map no longer reaches an archive.</para></summary>
    private bool IsCustom => _draft.Kind == LayerKind.Custom;

    /// <summary>
    /// What Save is about to do, when that is not simply "write this layer back".
    /// </summary>
    /// <remarks>
    /// Color art can only be stored as a Custom layer, so painting a value-map layer in color
    /// changes which ingredient Save writes — said here rather than only in the dialog that follows.
    /// <para><b>And it says so from BOTH sides.</b> Switching back to grays leaves the color strokes
    /// intact and off the canvas, so the screen goes quiet about them at the exact moment they stop
    /// being what Save writes; the warning on the way out is a one-off, and this is the line that
    /// stays.</para>
    /// </remarks>
    public string? SaveNoteText => IsReadOnly
            ? "This CookBook is read-only. Paint freely — nothing here can be saved until the lock is opened in the Explorer."
        : IsCustom ? RiseNote
        : IsColorMode
            ? "Color art saves as a Custom ingredient — Save will ask whether to add a new layer or convert this one."
            : HasColorArt
                ? "This layer has color strokes. Save writes the value-map, which does not carry them — switch to Color to save them as a Custom ingredient."
        : RiseNote;

    // The dim Rise button's reason, on the visible line too: a tooltip alone never reaches keyboard or touch.
    private string? RiseNote => _rise is not null && IsDirty ? RiseTip : null;

    /// <summary>The edit lock flipped. <see cref="IsReadOnly"/> reads the lock's owner on demand and
    /// nothing else pushes it, so the owner (the Explorer) calls this when it flips: Save and its note
    /// then follow at once instead of at the next edit.</summary>
    internal void NotifyLockChanged()
    {
        NotifySaveAvailability();
        OnPropertyChanged(nameof(IsReadOnly));
    }

    /// <summary>Re-evaluate Save's availability and its note after anything that changes either.</summary>
    private void NotifySaveAvailability()
    {
        SaveCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SaveNoteText));
    }

    /// <summary>Left-hand filmstrip: the ingredient's real variants, rendered the way the cook
    /// path would (colorized for dynamic/static, raw for custom).</summary>
    public ObservableCollection<EditorVariant> Variants { get; } = new();

    /// <summary>Dynamic layers roll a color per asset from a hue/sat range.</summary>
    public bool ShowColorRange => ShowColorizeMode && Mode == LayerKind.Dynamic;

    /// <summary>Static layers apply one fixed color deterministically.</summary>
    public bool ShowFixedColor => ShowColorizeMode && Mode == LayerKind.Static;

    /// <summary>
    /// Whether the rail shows the colorization controls at all.
    /// </summary>
    /// <remarks>
    /// Hidden in two cases, for the same reason: the controls would describe something that is not
    /// going to happen. A <b>Custom</b> layer composites as-is and rolls nothing. And while
    /// <b>color mode</b> is on, the rail's hue and saturation tracks are the paint color's own two
    /// axes — leaving the range controls up beside them put two hue sliders on one rail meaning
    /// different things, which is worse than a control that is briefly out of sight. Switching back
    /// to gray brings them straight back; nothing about the colorization has changed meanwhile.
    /// </remarks>
    public bool ShowColorizeMode => !IsCustom && !IsColorMode;

    /// <summary>Backs the "Static" toggle's lit state.</summary>
    /// <remarks>
    /// GET-ONLY, both of these. They used to carry a setter that assigned <see cref="Mode"/>
    /// directly, which was a second way into the kind change that skipped the confirmation
    /// <see cref="SetModeStaticCommand"/> asks for — and nothing bound it, so it was an unused
    /// bypass of the one guard on a destructive edit.
    /// </remarks>
    public bool IsModeStatic => Mode == LayerKind.Static;

    /// <summary>Backs the "Dynamic" toggle's lit state.</summary>
    public bool IsModeDynamic => Mode == LayerKind.Dynamic;

    /// <summary>Per-tool flags for the toolstrip's active state. The old vertical text-button column
    /// showed no selection at all, so the user could not tell which tool was armed.</summary>
    public bool IsToolBrush => ActiveTool == EditorTool.Brush;
    /// <summary>Whether the eraser is selected.</summary>
    public bool IsToolEraser => ActiveTool == EditorTool.Eraser;
    /// <summary>Whether the rectangle tool is selected.</summary>
    public bool IsToolRectangle => ActiveTool == EditorTool.Rectangle;
    /// <summary>Whether the ellipse tool is selected.</summary>
    public bool IsToolCircle => ActiveTool == EditorTool.Circle;
    /// <summary>Whether the triangle tool is selected.</summary>
    public bool IsToolTriangle => ActiveTool == EditorTool.Triangle;
    /// <summary>Whether the line tool is selected.</summary>
    public bool IsToolLine => ActiveTool == EditorTool.Line;
    /// <summary>Whether the selection tool is active.</summary>
    public bool IsToolSelect => ActiveTool == EditorTool.Select;
    /// <summary>Whether the flood fill is selected.</summary>
    public bool IsToolFill => ActiveTool == EditorTool.Fill;

    partial void OnActiveToolChanged(EditorTool value)
    {
        OnPropertyChanged(nameof(IsToolBrush));
        OnPropertyChanged(nameof(IsToolEraser));
        OnPropertyChanged(nameof(IsToolRectangle));
        OnPropertyChanged(nameof(IsToolCircle));
        OnPropertyChanged(nameof(IsToolTriangle));
        OnPropertyChanged(nameof(IsToolLine));
        OnPropertyChanged(nameof(IsToolSelect));
        OnPropertyChanged(nameof(IsToolFill));

        // A marquee belongs to the tool that made it. Leaving it on screen under the brush would be
        // a control that looks live and does nothing — the thing this whole pass is removing.
        if (value != EditorTool.Select) Selection = null;
    }

    /// <summary>
    /// The marked region, in canvas pixels, or null when nothing is marked.
    /// </summary>
    /// <remarks>
    /// Two gestures, one tool, told apart by where the drag STARTS — which is how every editor does
    /// it and therefore what a user tries first. A drag that begins outside the marquee marks a new
    /// region; a drag that begins inside it moves what is marked. No modifier to learn, and no second
    /// button for "now move it".
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    // Delete acts on the marquee, so its button follows the marquee. Without this the predicate is
    // correct and never re-read, which is a permanently disabled control every ViewModel test passes.
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectionCommand))]
    private PixelRect? _selection;

    /// <summary>Whether a region is currently marked.</summary>
    public bool HasSelection => Selection is not null;

    /// <summary>Drops the marquee. Bound to Escape, which is what a user presses.</summary>
    [RelayCommand] private void ClearSelection() => Selection = null;

    /// <summary>Marks the whole canvas.</summary>
    /// <remarks>
    /// It switches to the Select tool as well, because a marquee only exists while that tool is
    /// active — changing the tool drops it otherwise. Selecting all and leaving the
    /// brush armed would mark a region and clear it in the same breath.
    /// </remarks>
    [RelayCommand]
    private void SelectAll()
    {
        ActiveTool = EditorTool.Select;
        Selection = new PixelRect(0, 0, _draft.Canvas.Width, _draft.Canvas.Height);
    }

    /// <summary>Clears the marked region to transparency.</summary>
    /// <remarks>
    /// A rectangle filled with the BLANK pixel, which is what <see cref="MoveSelection{TPixel}"/>
    /// already clears its source with — so this adds no fourth idea of what "empty" means and no new
    /// Core command. Under the opacity lock the blank pixel's zero alpha is admitted unchanged.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DeleteSelection()
    {
        if (ActiveDraft is not { } target || Selection is not { } sel) return;

        bool changed = IsColorMode
            ? _colorHistory[target.Id].Do(
                new DrawShape<Rgba32>(ShapeKind.Rectangle, sel, default, OpacityMode), target.EnsureColor())
            : _history[target.Id].Do(
                new DrawShape<GrayPixel>(ShapeKind.Rectangle, sel, default, OpacityMode), target.Map);

        if (changed) AfterEdit(target);
    }

    private static bool Contains(PixelRect r, (int x, int y) p) =>
        p.x >= r.X && p.x < r.X + r.Width && p.y >= r.Y && p.y < r.Y + r.Height;

    /// <summary>Whether a canvas pixel lies inside the standing marquee.</summary>
    /// <remarks>
    /// The view needs this at PRESS time. Mark and move are the same gesture until you know where it
    /// started, and <see cref="BeginSelectGesture"/> only runs on release — so without this the
    /// overlay drew a new mark box during a move, telling the user the opposite of what was about to
    /// happen. Found by dragging the real app, not by a test.
    /// </remarks>
    /// <param name="x">Canvas x.</param>
    /// <param name="y">Canvas y.</param>
    internal bool SelectionContains(int x, int y) => Selection is { } s && Contains(s, (x, y));

    /// <summary>The segmented Dynamic/Static control is two Buttons, not two RadioButtons, so it
    /// needs commands rather than two-way IsChecked bindings.</summary>
    [RelayCommand] private void SetModeDynamic() => Mode = LayerKind.Dynamic;

    /// <summary>
    /// Switches the layer to Static, after saying what that throws away.
    /// </summary>
    /// <remarks>
    /// <para>The only kind change in this editor that LOSES something. A static layer carries
    /// exactly one fixed color — <c>Validator</c> refuses any other shape — so every rolled
    /// hue/saturation range the layer was authored with is dropped when it is saved. The other
    /// direction loses a single color spec, which the rail is still showing and the author can
    /// retype; a range is a decision they cannot reconstruct from the screen afterwards.</para>
    /// <para>Asked at the TOGGLE rather than at Save, because the rail rearranges itself the moment
    /// the kind changes: the range controls the warning is about are gone from the screen by the
    /// time Save is pressed.</para>
    /// </remarks>
    [RelayCommand]
    private async Task SetModeStatic()
    {
        if (Mode == LayerKind.Static) return;
        if (!await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,
                "Make this layer static?",
                "A static layer carries exactly one fixed color. Saving replaces this layer's "
                + "hue and saturation range with that color, and the range is not kept.",
                "Make static")))
            return;
        Mode = LayerKind.Static;
    }

    /// <summary>Pushes the rail's current state into the draft. Called on save rather than on every
    /// slider tick, so a drag across the hue track rebuilds one record at the end instead of one per
    /// pixel of travel.</summary>
    private void CommitColorization()
    {
        if (IsCustom) return;              // a Custom layer carries none, and Save clears it explicitly
        _draft.Kind = Mode;
        _draft.Colorization = BuildColorization();
    }

    /// <summary>Opens an ingredient for editing.</summary>
    /// <param name="ing">The layer being edited.</param>
    /// <param name="recipe">Its owning recipe.</param>
    /// <param name="book">The owning book; with <paramref name="recipe"/> it fixes the canvas every
    /// variant must match (<see cref="CookBookCanvas.Of(CookBookManifest, RecipeManifest)"/>).</param>
    /// <param name="bridge">Converts an ImageSharp frame to an Avalonia bitmap.</param>
    /// <param name="nav">The page stack, for Back.</param>
    /// <param name="session">Holds the open book, so a save can swap the edited graph in.</param>
    /// <param name="dialogs">The dialog layer.</param>
    /// <param name="picker">Chooses files to import.</param>
    /// <param name="looseSavePath">Where a loose ingredient saves back to; null inside a CookBook.</param>
    /// <param name="kitchen">The open workspace, whose loose <c>.igt</c> files the reference panel can
    /// borrow. Null is normal — nothing requires a Kitchen, and the panel simply shows no scratch
    /// section.</param>
    /// <param name="palette">The app-wide saved swatches. Null falls back to a palette held entirely
    /// in memory, so a caller that never wires one — every test — cannot reach the user's real store
    /// by omission; the composition root passes the registered service.</param>
    /// <param name="isEditing">Whether the owning CookBook's edit lock is open. Null means there is
    /// no lock to consult — a loose <c>.igt</c> belongs to no book — and the editor saves freely.</param>
    /// <param name="viewState">The view preferences to open in and write back to. Null falls back to
    /// a store held in memory, for the same reason <paramref name="palette"/> does.</param>
    /// <param name="rise">Builds the Rise page over a source. Null leaves the editor without a Rise button.</param>
    public IngredientEditorViewModel(LoadedIngredient ing, LoadedRecipe recipe, LoadedCookBook book,
        IImageBridge bridge, INavigationService nav, ICookBookSession session,
        IDialogService dialogs, IFilePickerService picker, string? looseSavePath = null,
        IKitchenSession? kitchen = null, IPaletteService? palette = null,
        Func<bool>? isEditing = null, IEditorViewState? viewState = null,
        Func<Nfty.App.Rise.RiseSource, RiseViewModel>? rise = null)
    {
        _rise = rise;
        _ing = ing; _bridge = bridge; _nav = nav;
        _recipe = recipe; _session = session; _dialogs = dialogs; _picker = picker;
        _looseSavePath = looseSavePath;
        _kitchen = kitchen;
        _isEditing = isEditing;
        _palette = palette ?? new PaletteService(StateStore.InMemory());
        _bookSwatches = Palette.FromSpecs(book.Manifest.Palette);
        // A loose (standalone .igt) editor owns its synthetic wrapper book — dispose it with the editor.
        if (looseSavePath is not null) _ownedBook = book;

        // A Custom ingredient's pixels ARE its color raster; a value-map layer gets one only if the
        // author switches into color mode. The grayscale map is built either way, so the two save
        // paths (leave the original alone / convert it) both have something to write.
        var canvas = CookBookCanvas.Of(book.Manifest, recipe.Manifest);   // the RECIPE's size
        _draft = BuildDraft(ing, canvas);
        _depths = new Dictionary<string, DepthMap>(StringComparer.Ordinal);
        LoadDraftState(ing);

        // The rail must show THIS layer's color configuration, not the field defaults. Without this
        // the editor opened a 170-200 degree layer showing 0-360, rendered its preview from the wrong
        // range, and — since the rail now writes back — would have saved the wrong range too.
        // The model first: loading the rail re-renders, and a render before it reads the default.
        _colorModel = ing.Manifest.Colorization?.Model ?? ColorModel.Hsv;
        LoadColorization(ing.Manifest.Colorization);

        // Before the first RebuildSurfaces() below: the reference rows and the pinned depth are what
        // the canvas composites against, and building them after would repaint twice on open.
        BuildReferences();

        // The palette follows the layer's kind on open: Custom is authored in color, everything else
        // in the grays a value-map is made of. Set before the filmstrip below, whose thumbnails are
        // rendered through the mode.
        // A stamp about a thirty-second of the canvas: fine enough to draw with on a large canvas,
        // and a single pixel on a tiny one rather than the whole image.
        BrushSize = Math.Clamp(Math.Min(canvas.Width, canvas.Height) / 32, 1, 8);

        _paintMode = ing.Manifest.Kind == LayerKind.Custom ? PaletteMode.Color : PaletteMode.Grayscale;
        RebuildRamp();
        RefreshSaved();

        foreach (var v in ing.Manifest.Variants)
            Variants.Add(new EditorVariant(v.Id, v.Name, v.Weight, VariantImagery.Render(bridge, ing, v.Id)));
        // Set BEFORE Mode below: OnSelectedVariantChanged's RebuildSurfaces() needs Variants
        // populated, and it runs (and safely no-ops on the still-null Canvas/Preview) before
        // Mode's own hook does its rebuild.
        SelectedVariant = Variants.Count > 0 ? Variants[0] : null;

        // The editor only toggles between Dynamic and Static; a Custom layer (composited as-is,
        // never colorized) defaults to Dynamic so the toggle has a sensible starting point.
        // Assigning Mode (as opposed to a field initializer) fires OnModeChanged, which rebuilds
        // the surfaces with the final color state.
        //
        // Inside the loading guard: OnModeChanged marks the editor dirty now, and an editor that
        // opens dirty offers to save a layer nobody has changed.
        _loadingLayer = true;
        try { Mode = ing.Manifest.Kind == LayerKind.Custom ? LayerKind.Dynamic : ing.Manifest.Kind; }
        finally { _loadingLayer = false; }
        // Fallback: if Mode's incoming value equalled its field default, OnModeChanged never
        // fired and Canvas/Preview are still unset from the ctor's perspective — build them now.
        if (Canvas is null) RebuildSurfaces();

        // LAST, and after _draft exists: the grid step clamps against the canvas, so applying a
        // remembered one before the draft is built would clamp against nothing. Defaults to a store
        // held in memory, so a test or a fixture constructed without one can never reach the real
        // file — the rule every other service here already follows.
        ApplyViewState(viewState ?? new EditorViewStateService(StateStore.InMemory()));
    }

    private static IngredientDraft BuildDraft(LoadedIngredient ing, Dimensions canvas) =>
        new(ing.Manifest.Id, ing.Manifest.Name, ing.Manifest.Kind, ing.Manifest.Colorization, canvas,
            ing.Manifest.Variants.Select(v => new VariantDraft(v.Id, v.Name, v.Weight,
                ValueMap.FromImage(ing.VariantImages[v.Id]),
                ing.Manifest.Kind == LayerKind.Custom ? ColorMap.FromImage(ing.VariantImages[v.Id]) : null)));

    // The depth maps and undo stacks that belong with a freshly built draft: the stored depth, and one
    // empty history per variant and surface.
    private void LoadDraftState(LoadedIngredient ing)
    {
        _depths.Clear();
        foreach (var kv in ing.Depths) _depths[kv.Key] = kv.Value;
        _history.Clear();
        _colorHistory.Clear();
        foreach (var v in _draft.Variants)
        {
            _history[v.Id] = new EditHistory<GrayPixel>();
            _colorHistory[v.Id] = new EditHistory<Rgba32>();
        }
    }

    /// <summary>Reloads everything the editor holds of the layer's PIXELS and depth from an ingredient that
    /// was just written to disk by another page (Rise). Draft, depth, undo stacks, thumbnails and surfaces
    /// all follow, and nothing is left dirty: a later Save writes what the file holds, not what this editor
    /// opened with.</summary>
    /// <remarks>Rise opens only on a clean editor, so there is no work here to lose. If the editor is dirty
    /// anyway the reload is refused and Save says so, since writing its draft would overwrite the other
    /// page's pixels with the old ones.</remarks>
    private void LoadDraft(LoadedIngredient saved)
    {
        var replaced = _ing;
        _ing = saved;
        // A loose layer has no book that owns its pictures: the ones a Rise reload replaces (the
        // pre-snap images) belong to nothing once _ing moves on. In a book the session owns them.
        if (_looseSavePath is not null && !ReferenceEquals(replaced, saved))
            foreach (var (id, img) in replaced.VariantImages)
                if (!saved.VariantImages.TryGetValue(id, out var kept) || !ReferenceEquals(kept, img))
                    img.Dispose();
        if (IsDirty)
        {
            _staleReason = "Rise changed this layer on disk while the editor had unsaved edits. Saving would write the old pixels back; reopen the layer.";
            return;
        }
        _draft = BuildDraft(saved, _draft.Canvas);
        LoadDraftState(saved);
        foreach (var ev in Variants)
        {
            if (!saved.VariantImages.ContainsKey(ev.Id)) continue;
            var old = ev.Thumbnail;
            ev.Thumbnail = VariantImagery.Render(_bridge, saved, ev.Id);
            old?.Dispose();
        }
        RebuildSurfaces();
        UndoCommand?.NotifyCanExecuteChanged();
        RedoCommand?.NotifyCanExecuteChanged();
        IsDirty = false;
    }

    private string? _staleReason;

    private VariantDraft? ActiveDraft =>
        SelectedVariant is null ? null : _draft.Variants.FirstOrDefault(d => d.Id == SelectedVariant.Id);
    private ValueMap? ActiveMap => ActiveDraft?.Map;
    /// <summary>The active variant's color raster, or null if it has never been widened. A plain
    /// READ: widening is the paint-mode change's job and nowhere else's, so a render can
    /// never quietly allocate a raster and mask a variant the mode change missed.</summary>
    private ColorMap? ActiveColor => ActiveDraft?.Color;
    internal byte ValueAt(int x, int y) => ActiveMap!.GetValue(x, y);            // test hook
    // Erase writes ALPHA and leaves the value alone, so a test about erasing has to ask this one -
    // asking ValueAt would read 255 off a pixel nothing can see and call the eraser broken.
    internal byte AlphaAt(int x, int y) => ActiveMap!.GetAlpha(x, y);            // test hook
    internal Rgba32 ColorAt(int x, int y) => ActiveDraft!.EnsureColor().Get(x, y);   // test hook

    /// <summary>The active variant's pixels as an image, taken from whichever surface the current
    /// paint mode is editing. Always a fresh image the caller owns, so both branches are freed the
    /// same way — the value-map's round-trip and the color map's are equally allocations.</summary>
    private Image<Rgba32> RenderSubject() =>
        IsColorMode && ActiveColor is { } color ? color.ToImage() : ActiveMap!.ToImage();

    // Canvas shows the surface being painted; Preview shows what the cook would make of it. In
    // color mode both are the same image: a Custom layer composites as-is and is never recolored,
    // so there is no "colorized companion" to show.
    private Bitmap RenderCanvas()
    {
        EnsureStackCaches();

        // Zero references on is the default, and it must render EXACTLY what the editor drew before
        // this panel existed — not a one-layer composite that happens to look the same.
        if (_belowStack is null && _aboveStack is null)
        {
            using var plain = RenderSubject();
            return _bridge.ToBitmap(plain);
        }

        // With references on: two DrawImage calls around the surface being painted, however many
        // layers are switched on — that is what the two caches buy, and it is what makes this
        // affordable inside RebuildSurfaces (every stroke, every slider tick).
        using var subject = RenderSubject();
        var stack = new List<Image<Rgba32>>(3);
        if (_belowStack is not null) stack.Add(_belowStack);
        stack.Add(subject);
        if (_aboveStack is not null) stack.Add(_aboveStack);

        using var composed = Compositor.Composite(_draft.Canvas, stack);
        return _bridge.ToBitmap(composed);
    }

    private Bitmap RenderPreview()
    {
        using var img = RenderSubject();
        // Color art, or a layer with no colorization at all, is shown exactly as it is stored.
        return IsColorMode || _ing.Manifest.Colorization is null
            ? _bridge.ToBitmap(img)
            : VariantImagery.RenderWith(_bridge, img, Mode == LayerKind.Dynamic,
                HueMin, HueMax, SatMin, SatMax, FixedColor, ColorModel, _previewSalt);
    }

    private void RebuildSurfaces()
    {
        if (SelectedVariant is null) return;   // nothing to render (zero-variant ingredient)
        var oldCanvas = Canvas; var oldPreview = Preview;
        Canvas = RenderCanvas();
        Preview = RenderPreview();
        oldCanvas?.Dispose(); oldPreview?.Dispose();
        ViewerChanged?.Invoke();
    }

    // ---------------------------------------------------------------- the pop-out viewer

    private Image<Rgba32>? _viewerArt;

    /// <summary>Where a viewer opens; null on an editor built without one, which leaves Pop out dim.</summary>
    public IViewerHost? Viewer { get; set; }

    /// <inheritdoc />
    public string ViewerTitle => SelectedVariant is { } v ? $"{_ing.Manifest.Name} / {v.Name}" : _ing.Manifest.Name;

    /// <inheritdoc />
    public IReadOnlyList<Nfty.App.Viewer.ViewerFact> ViewerFacts => new Nfty.App.Viewer.ViewerFact[]
    {
        new("LAYER", _ing.Manifest.Name),
        new("KIND", Mode.ToString().ToUpperInvariant()),
        new("VARIANT", SelectedVariant?.Name ?? "none"),
        new("VARIANTS", Variants.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
    };

    /// <summary>The layer as generation would render it - what the corner tile shows - as an image.
    /// Rendered when asked (the viewer asks once a frame, never on a stroke) and freed when the next
    /// ask replaces it; the viewer copies it at once.</summary>
    public Image<Rgba32> ViewerArt
    {
        get
        {
            using var subject = RenderSubject();
            var next = IsColorMode || _ing.Manifest.Colorization is null
                ? subject.Clone()
                : VariantImagery.ColorizeWith(subject, Mode == LayerKind.Dynamic,
                    HueMin, HueMax, SatMin, SatMax, FixedColor, ColorModel, _previewSalt);
            _viewerArt?.Dispose();
            return _viewerArt = next;
        }
    }

    /// <inheritdoc />
    public Nfty.App.Viewer.ViewerModel? ViewerModel => null;

    /// <inheritdoc />
    public bool AllowExport => true;

    /// <inheritdoc />
    public event Action? ViewerChanged;

    /// <inheritdoc />
    public event Action? Detached;

    /// <summary>Whether Pop out can do anything.</summary>
    public bool CanPopOut => Viewer is not null && SelectedVariant is not null;

    /// <summary>Opens a viewer that follows this layer.</summary>
    [RelayCommand]
    private void PopOut()
    {
        if (!CanPopOut) return;     // RelayCommand.Execute does not consult CanExecute
        Viewer!.Open(new Nfty.App.Viewer.LiveSubject(this));
    }

    partial void OnModeChanged(LayerKind value)
    {
        OnPropertyChanged(nameof(ShowColorRange));
        OnPropertyChanged(nameof(ShowFixedColor));
        OnPropertyChanged(nameof(IsModeStatic));
        OnPropertyChanged(nameof(IsModeDynamic));
        RebuildSurfaces();

        // THE KIND IS PART OF THE LAYER, so changing it is an edit. It was the one control on the
        // colorize rail that did not say so - every slider, the fixed color and both quantize
        // steppers route through ColorsChanged - and Save is gated on IsDirty, so a session whose
        // only change was Dynamic-to-Static or back left the button dim and the change unsavable.
        // ColorsChanged rather than a bare IsDirty: the count of admissible colors is a different
        // number for the two kinds, and the rail prints it.
        ColorsChanged();
    }

    partial void OnSelectedVariantChanged(EditorVariant? oldValue, EditorVariant? newValue)
    {
        // The filmstrip is an ItemsControl, so the selected treatment rides on the item.
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
        Selection = null;   // a marquee is about one variant's pixels, not the filmstrip's
        RebuildSurfaces();
        UndoCommand?.NotifyCanExecuteChanged();
        RedoCommand?.NotifyCanExecuteChanged();
        DuplicateVariantCommand?.NotifyCanExecuteChanged();
        ImportImageCommand?.NotifyCanExecuteChanged();
        SyncSelectedFields();
    }

    partial void OnSelectedNameChanged(string value)
    {
        if (_syncingSelection) return;
        if (ActiveDraft is not { } d) return;
        if (string.IsNullOrWhiteSpace(value)) { SyncSelectedFields(); return; }   // reject → restore
        d.Name = value;
        SelectedVariant!.Name = value;      // observable → filmstrip updates in place
        MarkEdited();
    }

    partial void OnSelectedWeightChanged(double value)
    {
        if (_syncingSelection) return;
        if (ActiveDraft is not { } d) return;
        if (value <= 0) { SyncSelectedFields(); return; }                         // reject → restore
        d.Weight = value;
        SelectedVariant!.Weight = value;    // observable → filmstrip updates in place
        MarkEdited();
    }

    private void SyncSelectedFields()
    {
        _syncingSelection = true;
        try
        {
            SelectedName = SelectedVariant?.Name ?? "";
            SelectedWeight = SelectedVariant?.Weight ?? 1;
        }
        finally { _syncingSelection = false; }   // never latch the guard on if an assignment throws
    }

    // Every one of these is now part of what Save WRITES, not just of what the preview shows, so each
    // marks the draft dirty. _loadingLayer suppresses that while the ctor fills the rail from
    // the layer's own configuration — opening a layer must not make it look edited.
    // The colors readout counts BUCKETS over the live ranges, so a range endpoint moves it exactly
    // as a quantize step does. Only the steppers used to raise it, which was correct for a figure
    // that only read the steppers and is not for one that reads the whole block.
    // THE RANGE ENDPOINTS ARE WHOLE NUMBERS HERE. The four .nin boxes are bound straight to these
    // doubles, so a slider that reported 137.42786885245902 put that in the box: the field changed
    // width as you dragged, and a spinner press turned a bare "0" into "0.5". Snapping is what makes
    // the box one shape. It is an AUTHORING narrowing and nothing more — ColorRange still carries
    // doubles, the CLI can still write a fractional endpoint, and no generation arithmetic changes;
    // this editor simply does not author one. The re-entrant assignment settles in one hop because
    // Math.Round is idempotent and the generated setter drops an equal value.
    private static bool NotWhole(double v) => v != Math.Round(v);

    // AND THE RANGE RUNS ASCENDING. Validator refuses a range whose min is above its max - the
    // roller samples Min + r*(Max-Min), so an inverted one walks backwards off the axis - and
    // nothing here stopped an author typing one into the boxes or dragging one handle past the
    // other. Clamping at the property rather than in the control covers both, and settles in one
    // hop for the same reason the rounding above does.
    partial void OnHueMinChanged(double value)
    {
        if (RangeAxis.Off(value, RangeAxis.Hue)) { HueMin = RangeAxis.Clamp(value, RangeAxis.Hue); return; }
        if (NotWhole(value)) { HueMin = Math.Round(value); return; }
        if (value > HueMax) { HueMin = HueMax; return; }
        RebuildSurfaces(); OnPropertyChanged(nameof(HueRangeText)); ColorsChanged();
    }

    partial void OnHueMaxChanged(double value)
    {
        if (RangeAxis.Off(value, RangeAxis.Hue)) { HueMax = RangeAxis.Clamp(value, RangeAxis.Hue); return; }
        if (NotWhole(value)) { HueMax = Math.Round(value); return; }
        if (value < HueMin) { HueMax = HueMin; return; }
        RebuildSurfaces(); OnPropertyChanged(nameof(HueRangeText)); ColorsChanged();
    }

    partial void OnSatMinChanged(double value)
    {
        if (RangeAxis.Off(value, RangeAxis.Sat)) { SatMin = RangeAxis.Clamp(value, RangeAxis.Sat); return; }
        if (NotWhole(value)) { SatMin = Math.Round(value); return; }
        if (value > SatMax) { SatMin = SatMax; return; }
        RebuildSurfaces(); OnPropertyChanged(nameof(SatRangeText)); ColorsChanged();
    }

    partial void OnSatMaxChanged(double value)
    {
        if (RangeAxis.Off(value, RangeAxis.Sat)) { SatMax = RangeAxis.Clamp(value, RangeAxis.Sat); return; }
        if (NotWhole(value)) { SatMax = Math.Round(value); return; }
        if (value < SatMin) { SatMax = SatMin; return; }
        RebuildSurfaces(); OnPropertyChanged(nameof(SatRangeText)); ColorsChanged();
    }
    partial void OnFixedColorChanged(string value) { RebuildSurfaces(); ColorsChanged(); }
    partial void OnHueQuantizeChanged(int value) { ColorsChanged(); }
    partial void OnSatQuantizeChanged(int value) { ColorsChanged(); }

    private void ColorsChanged()
    {
        OnPropertyChanged(nameof(ApproxColorsText));
        ColorizeEdited();
    }

    /// <summary>
    /// True while the rail is being POPULATED from the stored layer rather than edited by a person.
    /// </summary>
    /// <remarks>
    /// It guards <see cref="ColorizeEdited"/>, so opening an ingredient cannot leave the editor
    /// dirty before the author has touched anything. It covers the constructor's <see cref="Mode"/>
    /// assignment as well as <see cref="LoadColorization"/> — the mode change became an edit, and
    /// without the guard every Dynamic layer (and every Custom one, which opens the toggle on
    /// Dynamic) would open with Save already lit.
    /// </remarks>
    private bool _loadingLayer;

    private void ColorizeEdited()
    {
        if (_loadingLayer || IsCustom) return;
        MarkEdited();
    }
    // The value ramp is V in color mode and the whole color in grayscale mode, so a change to it
    // moves the armed color either way.
    partial void OnBrushValueChanged(int value) => NotifyBrushChanged();

    /// <summary>
    /// Fills the colorize rail from a layer's stored configuration. Reads the first entry that
    /// carries each kind of value, matching how the detail pane and the colorways band read it.
    /// </summary>
    /// <param name="c">The layer's colorization, or null for a Custom layer (the rail is hidden).</param>
    private void LoadColorization(Colorization? c)
    {
        if (c is null) return;
        _loadingLayer = true;
        try { LoadInto(c); } finally { _loadingLayer = false; }
    }

    private void LoadInto(Colorization c)
    {
        HueQuantize = c.HueQuantize;
        SatQuantize = c.SatQuantize;
        if (c.Entries.FirstOrDefault(e => e.Range is not null)?.Range is { } range)
        {
            HueMin = range.HueMin; HueMax = range.HueMax;
            SatMin = range.SatMin; SatMax = range.SatMax;
        }
        if (c.Entries.FirstOrDefault(e => e.Fixed is not null)?.Fixed is { } fixedSpec)
            FixedColor = fixedSpec;
    }

    /// <summary>
    /// The color model the layer's hue and saturation are read in. The HSV / HSL tray on the rail
    /// sets it; save and preview both carry it. A Custom layer turned Dynamic or Static has no model
    /// yet and starts at HSV.
    /// </summary>
    /// <remarks>
    /// Changing it loses nothing: the range is the same numbers read in another model, so there is
    /// no confirmation. It is an edit, so it routes through <see cref="ColorsChanged"/> and Save
    /// lights, and it re-renders every picture the rail colors.
    /// </remarks>
    [ObservableProperty] private ColorModel _colorModel;

    /// <summary>Backs the HSV segment's lit state.</summary>
    public bool IsModelHsv => CanChooseModel && ColorModel == ColorModel.Hsv;

    /// <summary>Backs the HSL segment's lit state.</summary>
    public bool IsModelHsl => CanChooseModel && ColorModel == ColorModel.Hsl;

    /// <summary>Whether the HSV / HSL tray accepts a choice: a Custom layer is never colorized.</summary>
    public bool CanChooseModel => !IsCustom;

    [RelayCommand] private void SetModelHsv() { if (CanChooseModel) ColorModel = ColorModel.Hsv; }

    [RelayCommand] private void SetModelHsl() { if (CanChooseModel) ColorModel = ColorModel.Hsl; }

    partial void OnColorModelChanged(ColorModel value)
    {
        OnPropertyChanged(nameof(IsModelHsv));
        OnPropertyChanged(nameof(IsModelHsl));
        if (Canvas is null) return;   // still constructing
        RebuildSurfaces();
        RefreshThumbnails();
        ColorsChanged();
    }

    /// <summary>
    /// The colorization the rail currently describes, as a layer would store it.
    /// </summary>
    /// <remarks>
    /// The rail edits ONE entry, because that is all it can show: a hue/saturation range for Dynamic,
    /// a fixed color for Static. Any further entries a hand-authored layer carries are passed
    /// through untouched rather than flattened away — the editor may only change what it can see.
    /// </remarks>
    private Colorization BuildColorization()
    {
        // A STATIC LAYER IS EXACTLY ONE FIXED ENTRY. Validator says so, and the rail shows exactly
        // that one color, so there is nothing here to pass through: splicing the fixed entry into
        // whatever a Dynamic layer was carrying produced a two-entry static layer - an invalid
        // cookbook, written without complaint, because nothing on the save path validated. That is
        // the other half of why switching to Static asks first.
        if (Mode != LayerKind.Dynamic)
            return new Colorization(ColorModel, HueQuantize, SatQuantize,
                new[] { new ColorEntry(1, null, FixedColor) });

        var edited = new ColorEntry(1, new ColorRange(HueMin, HueMax, SatMin, SatMax), null);

        // Passing the other entries through is only right while the KIND is unchanged - it exists so
        // a hand-authored layer with several weighted ranges keeps the ones this rail cannot show.
        // Coming from Static there is one entry and it is the fixed color the author just replaced;
        // keeping it made the layer roll fifty-fifty between the new range and the old color, which
        // is not what "make this dynamic" asks for.
        if (_ing.Manifest.Kind != LayerKind.Dynamic)
            return new Colorization(ColorModel, HueQuantize, SatQuantize, new[] { edited });

        var previous = _ing.Manifest.Colorization?.Entries ?? Array.Empty<ColorEntry>();
        int shown = IndexOf(previous, e => e.Range is not null);
        var entries = previous.ToList();
        if (shown >= 0) entries[shown] = edited with { Weight = previous[shown].Weight };
        else entries.Insert(0, edited);

        return new Colorization(ColorModel, HueQuantize, SatQuantize, entries);
    }

    private static int IndexOf(IReadOnlyList<ColorEntry> entries, Func<ColorEntry, bool> match)
    {
        for (int i = 0; i < entries.Count; i++) if (match(entries[i])) return i;
        return -1;
    }

    /// <summary>Live readouts beside each range control (mockup .cv), so the sliders' current span is
    /// legible without reading the handles' positions off the track.</summary>
    public string HueRangeText => $"{HueMin:0}–{HueMax:0}°";
    /// <summary>The saturation range as the panel prints it.</summary>
    public string SatRangeText => $"{SatMin:0}–{SatMax:0}%";

    /// <summary>
    /// How many distinct colors this layer's colorization actually admits.
    /// </summary>
    /// <remarks>
    /// Counted by <see cref="UniqueSpace.CountColors"/> — the same counter the DNA space is built
    /// from, so the editor's figure and the CookBook's cannot disagree. It used to be
    /// <c>HueQuantize * SatQuantize</c>, the product of the two STEP sizes, which is not a count:
    /// it ignored the ranges entirely, read 600 where the layer admitted 36, and rose when a
    /// coarser step made the palette smaller.
    /// </remarks>
    public string ApproxColorsText
    {
        get
        {
            var (count, exact) = UniqueSpace.CountColors(BuildColorization());
            return exact ? $"≈ {count} colors" : "≈ many colors";
        }
    }

    [RelayCommand] private void SelectTool(EditorTool tool) => ActiveTool = tool;

    /// <summary>The largest brush this canvas can use: a stamp wider than the art paints the same
    /// pixels as one exactly that wide, and the field used to accept any number at all.</summary>
    public int BrushSizeMax => Math.Max(1, Math.Min(_draft.Canvas.Width, _draft.Canvas.Height));

    // The bracket keys and the field are the same setting, so the ceiling is enforced on the
    // PROPERTY rather than on either of them - a Maximum on the NumericUpDown would leave the keys
    // free to walk past it. Idempotent, so the generated setter drops the equal value and it settles
    // in one hop rather than recursing.
    partial void OnBrushSizeChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, BrushSizeMax);
        if (clamped != value) BrushSize = clamped;
    }

    /// <summary>One pixel bigger — the <c>]</c> key.</summary>
    [RelayCommand] private void GrowBrush() => BrushSize++;

    /// <summary>One pixel smaller — the <c>[</c> key.</summary>
    [RelayCommand] private void ShrinkBrush() => BrushSize--;

    private bool CanImport() => SelectedVariant is not null && !IsSaving;

    /// <summary>The sentence the variant import says about the picture's color profile, or null when
    /// there is none to say (no profile, or sRGB). The editor converts without asking - it replaces one
    /// variant, where the Import image form, which creates a layer, offers the box.</summary>
    internal static string? ProfileNotice(PictureProfile profile, string leaf) => profile.Kind switch
    {
        PictureProfileKind.Convertible =>
            $"\u201c{leaf}\u201d uses {profile.Name}; nfty converted it to sRGB so it looks the same everywhere.",
        PictureProfileKind.Unsupported => profile.Note,
        _ => null,
    };

    /// <summary>Replaces the selected variant's raster from a PNG on disk, into whichever surface the
    /// paint mode is editing. Color mode keeps every channel; grayscale mode reduces the image to its
    /// lightness, because a <see cref="ValueMap"/> stores nothing else. Either way the matching undo
    /// history is cleared — its snapshots describe pixels that no longer exist.</summary>
    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportImage()
    {
        if (ActiveDraft is not { } target) return;
        string? path;
        try { path = await _picker.OpenFileAsync("Import variant image", ".png"); }
        catch (Exception ex) { await _dialogs.ShowErrorAsync("Could not import", ErrorText.For(ex)); return; }
        if (path is null) return;   // canceled

        // Core's one picture-import rule: a non-sRGB color profile is converted to sRGB FIRST (before
        // any lightness is taken), and a file that cannot be read is a product sentence.
        Image<Rgba32> img;
        PictureProfile profile;
        try { img = ImageImport.Load(path, convertToSrgb: true, out profile); }
        catch (PictureUnreadableException ex) { await _dialogs.ShowErrorAsync("Can't import that picture", ErrorText.For(ex)); return; }
        string? profileNote = ProfileNotice(profile, Path.GetFileName(path));
        try
        {
            var canvas = _draft.Canvas;
            if (img.Width != canvas.Width || img.Height != canvas.Height)
            {
                await _dialogs.ShowErrorAsync("Wrong size",
                    $"This image is {img.Width}×{img.Height}; the canvas is {canvas.Width}×{canvas.Height}.");
                return;
            }

            if (IsColorMode)
            {
                // Color mode keeps every channel: this is the one import path that does not reduce
                // the image, and the whole reason a Custom layer exists.
                target.Color = ColorMap.FromImage(img);
                _colorHistory[target.Id] = new EditHistory<Rgba32>();   // old snapshots describe pixels that are gone
                UndoCommand.NotifyCanExecuteChanged();
                RedoCommand.NotifyCanExecuteChanged();
                MarkEdited();
                RebuildSurfaces();
                RefreshThumbnail(target.Id);
                NotifySaveAvailability();
                if (profileNote is not null) await _dialogs.ShowErrorAsync("Color profile", profileNote);
                return;   // img itself is disposed by the finally below
            }

            // Dynamic/static: the picture becomes the variant's value-map, which stores lightness
            // only, so a color source has to be collapsed to one channel. ImageImport owns that
            // rule, because importing a picture as a whole new LAYER does the same thing and two
            // copies is how the same file comes to import differently depending on which button was
            // pressed.
            bool hadColor = ImageImport.HasColor(img);
            var src = ImageImport.ToValueMap(img);
            for (int y = 0; y < canvas.Height; y++)
                for (int x = 0; x < canvas.Width; x++)
                    target.Map.Set(x, y, src.GetValue(x, y), src.GetAlpha(x, y));
            _history[target.Id] = new EditHistory<GrayPixel>();   // old snapshots describe pixels that are gone

            // A color raster this variant never had a stroke on is a WIDENING of the value-map that
            // was just replaced — keeping it would show the pre-import drawing the moment color mode
            // is entered. Drop it so it widens again from what is actually there now. A raster the
            // author has painted on is their work and survives: importing a value-map is not a reason
            // to discard color art.
            if (!_colorHistory[target.Id].CanUndo) target.Color = null;

            UndoCommand.NotifyCanExecuteChanged();

            if (hadColor)
            {
                await _dialogs.ShowErrorAsync("Color flattened",
                    (profileNote is null ? "" : profileNote + " ")
                    + "This layer is a value-map: it stores lightness only, and its color is chosen at "
                    + "generation time. The imported image was converted to its lightness, so its own "
                    + "colors are gone. Import into a custom layer instead to keep the image exactly "
                    + "as-is.");
            }
            else if (profileNote is not null) await _dialogs.ShowErrorAsync("Color profile", profileNote);
            RedoCommand.NotifyCanExecuteChanged();
            MarkEdited();
            RebuildSurfaces();
            RefreshThumbnail(target.Id);
            NotifySaveAvailability();
        }
        finally { img.Dispose(); }
    }

    private async Task ShowErrorAsync(string title, string message) =>
        await _dialogs.ShowErrorAsync(title, message);

    /// <summary>Re-render one filmstrip entry's thumbnail after its pixels changed.</summary>
    private void RefreshThumbnail(string variantId)
    {
        var entry = Variants.FirstOrDefault(v => v.Id == variantId);
        if (entry is null) return;
        if (_draft.Variants.FirstOrDefault(v => v.Id == variantId) is not { } vd) return;
        var old = entry.Thumbnail;
        entry.Thumbnail = RenderThumbFor(vd);
        old.Dispose();
    }

    /// <summary>The command a tool builds, for whichever surface is being painted. Written once,
    /// generic over the pixel: the tools differ in geometry, not in what kind of raster they land on,
    /// and two copies of this table is exactly how a tool comes to behave differently in one mode.</summary>
    /// <typeparam name="TPixel">The pixel the target surface stores.</typeparam>
    private IEditCommand<TPixel>? BuildCommand<TPixel>(TPixel ink, IReadOnlyList<(int x, int y)> points)
        where TPixel : struct
    {
        var op = OpacityMode;
        if (_pendingMove is { } move)
        {
            _pendingMove = null;
            return new MoveSelection<TPixel>(move.Source, move.Dx, move.Dy, op);
        }
        return GestureTool switch
        {
            EditorTool.Brush => new BrushStroke<TPixel>(new Brush<TPixel>(BrushSize, ink), points, op),
            EditorTool.Eraser => new EraseStroke<TPixel>(BrushSize, points, op),
            EditorTool.Fill => new FloodFill<TPixel>(points[0].x, points[0].y, ink, op),
            EditorTool.Rectangle => new DrawShape<TPixel>(ShapeKind.Rectangle, BoundsOf(points), ink, op),
            EditorTool.Circle => new DrawShape<TPixel>(ShapeKind.Ellipse, BoundsOf(points), ink, op),
            EditorTool.Triangle => new DrawShape<TPixel>(ShapeKind.Triangle, BoundsOf(points), ink, op),

            // A line is a stroke with only its two ends. RegionEditCommand joins consecutive path
            // points with Bresenham, so handing it the first and last coordinate IS a straight line —
            // at the brush's own size, which is what a user expects a line tool to honour.
            EditorTool.Line => new BrushStroke<TPixel>(new Brush<TPixel>(BrushSize, ink),
                new[] { points[0], points[^1] }, op),

            // Select paints nothing; ApplyToolStroke handles it before reaching here.
            _ => null,
        };
    }

    /// <summary>
    /// Whether a tool's gesture can be shown as the pixels it would commit. Everything that paints
    /// can; the two that cannot are the two that are not a drag over pixels — Select marks a region
    /// (the overlay's marquee is its live feedback) and Fill acts on the press point alone, so a
    /// flood re-run on every pointer move would walk the whole canvas to draw the same thing.
    /// </summary>
    // Set for the length of ONE gesture by the two public entry points, both of which assign it
    // unconditionally so a previous gesture's override can never leak into the next. A field rather
    // than a parameter because BuildCommand is generic over the pixel and is reached from two
    // branches - the same reason _pendingMove is one.
    private EditorTool? _gestureTool;

    /// <summary>The tool the gesture in hand is actually using.</summary>
    private EditorTool GestureTool => _gestureTool ?? ActiveTool;

    private static bool CanPreview(EditorTool tool) => tool is EditorTool.Brush or EditorTool.Eraser
        or EditorTool.Line or EditorTool.Rectangle or EditorTool.Circle or EditorTool.Triangle;

    /// <summary>
    /// The move a Select gesture is currently describing, or null when it is marking rather than
    /// moving.
    /// </summary>
    /// <remarks>
    /// <para>Select is on neither side of <see cref="CanPreview"/>, because it is two gestures. A
    /// MARK changes no pixel and the marquee is its whole feedback. A MOVE is an ordinary pixel edit
    /// - the region is cleared and stamped somewhere else - and it was the one gesture in the editor
    /// still drawn blind: the dashed box followed the pointer and the art underneath did not move
    /// until the button came up.</para>
    /// <para>It answers the same question <see cref="BeginSelectGesture"/> does on release, and
    /// deliberately does NOT move <see cref="Selection"/> while it answers it - the overlay offsets
    /// the marquee itself during a drag, and committing the new position on every pointer move would
    /// make the release a move from wherever the last one landed.</para>
    /// </remarks>
    /// <param name="points">The gesture's pixel path so far.</param>
    private (PixelRect Source, int Dx, int Dy)? MoveUnderway(IReadOnlyList<(int x, int y)> points)
    {
        if (GestureTool != EditorTool.Select || Selection is not { } sel) return null;
        var start = points[0];
        if (!Contains(sel, start)) return null;
        var end = points[^1];
        int dx = end.x - start.x, dy = end.y - start.y;
        return dx == 0 && dy == 0 ? null : (sel, dx, dy);
    }

    // Set while the canvas on screen shows an uncommitted gesture. The SURFACE is always clean - the
    // preview is applied, rendered and undone inside one call - so this exists only to say that the
    // bitmap the user is looking at is ahead of the pixels, and has to be repainted if the gesture
    // ends without committing anything.
    private bool _previewShown;

    /// <summary>
    /// Shows the gesture in progress as the pixels it would actually commit, without committing
    /// anything: the edit is applied to the surface, the canvas is rendered from it, and the edit is
    /// undone again — so nothing reaches history, the dirty flag or the filmstrip.
    /// </summary>
    /// <remarks>
    /// It replaces a 1px accent outline the overlay used to draw, which was a stand-in for pixels
    /// nobody could see and disagreed with the result in every way that matters: the shape tools
    /// fill, so a hollow band described the wrong figure; a line commits at the brush's size in the
    /// brush's ink, so a hairline in the accent color described the wrong weight and the wrong
    /// color; and the brush and eraser had no band at all, so a stroke was drawn blind from press to
    /// release. Apply/Undo is exact by construction — the same command the release will build — and
    /// region-scoped, so it costs the pixels the edit touches plus one canvas render.
    /// </remarks>
    /// <param name="points">The gesture's pixel path so far.</param>
    /// <param name="tool">The tool this one gesture is using, when that is not the armed one — the
    /// right button erases whatever is selected in the toolstrip.</param>
    public void PreviewToolStroke(IReadOnlyList<(int x, int y)> points, EditorTool? tool = null)
    {
        _gestureTool = tool;
        // Cleared on the way in, never left set on the way out: BuildCommand consumes it, but the
        // early returns below do not reach BuildCommand, and a move left standing here would turn
        // the NEXT gesture - a brush stroke, anything - into a MoveSelection.
        _pendingMove = null;
        if (ActiveDraft is not { } target || points.Count == 0) return;

        var move = MoveUnderway(points);
        if (move is null && !CanPreview(tool ?? ActiveTool)) return;
        _pendingMove = move;

        if (IsColorMode)
        {
            if (BuildCommand(ColorInk, points) is not { } cmd) return;
            var surface = target.EnsureColor();
            cmd.Apply(surface);
            try { ShowGesture(); } finally { cmd.Undo(surface); }
        }
        else
        {
            if (BuildCommand(GrayInk, points) is not { } cmd) return;
            cmd.Apply(target.Map);
            try { ShowGesture(); } finally { cmd.Undo(target.Map); }
        }
        _previewShown = true;
    }

    /// <summary>Abandons a gesture that will never commit — capture was taken away, so no release is
    /// coming — and repaints the canvas from the pixels that are actually there.</summary>
    public void CancelToolPreview()
    {
        if (!_previewShown) return;
        _previewShown = false;
        _pendingMove = null;
        RebuildSurfaces();       // a gesture that ends leaves both surfaces exact
    }

    /// <summary>
    /// Repaints what a gesture in progress looks like: the canvas every time, the corner tile at up
    /// to <see cref="TileBudgetMs"/>.
    /// </summary>
    /// <remarks>
    /// <para>The tile used to be left alone entirely, on the argument that the colorized companion
    /// is not what a hand is watching. It is what the other eye is watching: it shows what a cook
    /// would make of the layer, and a tile a whole gesture behind the canvas beside it is a second,
    /// disagreeing account of the same pixels. Reported against the marquee, where a whole region
    /// visibly sat still in the tile while it moved on the canvas.</para>
    /// <para>The budget is there because it is not free. Measured, per pointer move: at 32px the
    /// canvas alone is 0.05 ms and the pair 0.10; at 512px, 5.9 and 14.4; at 1000px, 20.3 and 52.6.
    /// The canvas is the thing under the hand and is never skipped; the tile is a companion, and one
    /// that lands within a frame or two is indistinguishable from one that never misses. Every
    /// gesture ENDS through <see cref="RebuildSurfaces"/> - committed, canceled, or a no-op - so the
    /// tile is exact the moment the button comes up, whatever the budget skipped.</para>
    /// </remarks>
    private void ShowGesture()
    {
        if (SelectedVariant is null) return;
        var old = Canvas;
        Canvas = RenderCanvas();
        old?.Dispose();

        if (_tileClock.ElapsedMilliseconds < TileBudgetMs) return;
        _tileClock.Restart();
        var oldTile = Preview;
        Preview = RenderPreview();
        oldTile?.Dispose();
    }

    /// <summary>
    /// How many CANVAS PIXELS one square of the backdrop grid covers.
    /// </summary>
    /// <remarks>
    /// <para>One, by default, which makes the backdrop a true pixel grid: a square is a pixel, and
    /// a stroke lands on whole squares. It used to be a fixed 18px checker tiled from the PANE's
    /// own corner, so its squares had no relationship to the art's pixels at all — a pixel covered
    /// part of one square and part of the next, differently at every canvas size, which reads as
    /// the drawing being out of register with its own background.</para>
    /// <para>Bigger values are for bigger canvases, where one square per pixel is finer than the
    /// screen can draw: at a 512px canvas in a 320px tile a pixel is under two thirds of a device
    /// pixel, and a checker that fine is not a pattern, it is a flat average. The step is the user's
    /// to pick because only they know what they are counting in - a 16px sprite laid out on an 8px
    /// grid is two squares across.</para>
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridSizeText))]
    private int _gridSize = 1;

    /// <summary>Whether the backdrop draws the pixel grid rather than a flat ground.</summary>
    /// <remarks>
    /// Off is the theme's own page ground — the same color the app is built on — which is what to
    /// use when the grid competes with the art rather than helping it: pixel art of small sprites on
    /// a transparent field reads better against a lattice, and a full-bleed illustration reads
    /// better against nothing.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GridToggleTip))]
    private bool _showPixelGrid = true;

    /// <summary>The largest grid step this canvas admits: a square wider than the art is one square.
    /// The same rule <see cref="BrushSizeMax"/> keeps, for the same reason — a ceiling belongs to the
    /// property, so the field and anything else that writes it cannot disagree about the limit.</summary>
    public int GridSizeMax => Math.Max(1, Math.Min(_draft.Canvas.Width, _draft.Canvas.Height));

    /// <summary>The grid step as the chip prints it.</summary>
    public string GridSizeText => GridSize == 1 ? "1 px" : $"{GridSize} px";

    /// <summary>What the toggle says it will do next.</summary>
    public string GridToggleTip => ShowPixelGrid
        ? "Pixel grid — one square per pixel at this step. Switch to a flat background."
        : "Flat background. Switch to the pixel grid.";

    partial void OnGridSizeChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, GridSizeMax);
        if (clamped != value) { GridSize = clamped; return; }
        BackdropChanged?.Invoke();
        SaveViewState();
    }

    partial void OnShowPixelGridChanged(bool value)
    {
        BackdropChanged?.Invoke();
        SaveViewState();
    }

    /// <summary>
    /// Raised when the canvas backdrop has to be rebuilt.
    /// </summary>
    /// <remarks>
    /// The backdrop is a BRUSH whose square size and phase come from the art's laid-out geometry —
    /// which only the view knows — so the view owns building it and this says when. An event rather
    /// than the view watching two properties by name, because the two are always read together and a
    /// name missed from that list is a setting that silently stops applying.
    ///
    /// <para>It says "the canvas has been re-laid-out", which is more than the grid: zoom and pan
    /// move the art under the same lattice, so they raise this too and the view answers it by
    /// re-applying the transform, rebuilding the lattice and redrawing the marquee. One event for
    /// three consequences that are never wanted apart.</para>
    /// </remarks>
    public event Action? BackdropChanged;

    /// <summary>Switches between the pixel grid and a flat ground.</summary>
    [RelayCommand] private void ToggleGrid() => ShowPixelGrid = !ShowPixelGrid;

    /// <summary>Roughly 30 frames a second for the corner tile during a drag.</summary>
    private const int TileBudgetMs = 33;

    /// <summary>Time since the corner tile was last repainted mid-gesture. Starts long ago, so the
    /// first move of any gesture always repaints it.</summary>
    private readonly System.Diagnostics.Stopwatch _tileClock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Commit one completed gesture as a Core edit command against the active variant, on
    /// whichever surface the paint mode is editing.</summary>
    /// <param name="points">The gesture's pixel path.</param>
    /// <param name="tool">The tool this one gesture used, when that is not the armed one.</param>
    public void ApplyToolStroke(IReadOnlyList<(int x, int y)> points, EditorTool? tool = null)
    {
        _gestureTool = tool;
        // Every exit below has to put the surfaces back if a preview is standing on them, including
        // the ones that commit nothing - a gesture that ends in a no-op would otherwise leave the
        // ghost of itself on screen until the next repaint.
        bool preview = _previewShown;
        _previewShown = false;
        // BELT AND BRACES, and no test can make it fail: the preview arms a pending move and
        // BuildCommand consumes it in the same call, so nothing reaches here armed. It stays because
        // the release resolves mark-versus-move for itself in BeginSelectGesture, and "a commit
        // never inherits a preview's move" should be true of this method rather than true because of
        // how another one happens to be written.
        _pendingMove = null;

        if (ActiveDraft is not { } target || points.Count == 0)
        {
            if (preview) RebuildSurfaces();
            return;
        }

        if (GestureTool == EditorTool.Select && !BeginSelectGesture(points))
        {
            if (preview) RebuildSurfaces();
            return;
        }

        bool changed;
        if (IsColorMode)
        {
            var cmd = BuildCommand(ColorInk, points);
            changed = cmd is not null && _colorHistory[target.Id].Do(cmd, target.EnsureColor());
        }
        else
        {
            var cmd = BuildCommand(GrayInk, points);
            changed = cmd is not null && _history[target.Id].Do(cmd, target.Map);
        }
        // A no-op edit changed nothing — don't dirty history, rebuild, or mark the ingredient dirty.
        if (!changed)
        {
            if (preview) RebuildSurfaces();
            return;
        }

        AfterEdit(target);
    }

    /// <summary>Everything a successful edit implies, wherever it came from.</summary>
    /// <param name="target">The variant that was edited.</param>
    private void AfterEdit(VariantDraft target)
    {
        MarkEdited();
        // The note reads the COLOR history, which a stroke in either mode can be the first entry in.
        OnPropertyChanged(nameof(SaveNoteText));
        RebuildSurfaces();
        RefreshThumbnail(target.Id);
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Resolves a Select gesture. Returns true when it turned into a MOVE that the caller should now
    /// apply as an edit, and false when it only re-marked the region (or cleared it), which changes
    /// no pixel and so is not an undo step.
    /// </summary>
    /// <param name="points">The gesture's pixel path.</param>
    private bool BeginSelectGesture(IReadOnlyList<(int x, int y)> points)
    {
        var start = points[0];
        var end = points[^1];

        if (Selection is { } sel && Contains(sel, start))
        {
            int dx = end.x - start.x, dy = end.y - start.y;
            // A click inside the marquee moves nothing. Building the move anyway would be correct —
            // the clear and the re-stamp land on the same pixels and cancel — but it walks the whole
            // region to prove it, so take the early out.
            if (dx == 0 && dy == 0) return false;
            _pendingMove = (sel, dx, dy);
            Selection = new PixelRect(sel.X + dx, sel.Y + dy, sel.Width, sel.Height);
            return true;
        }

        // A drag outside the marquee marks a new region; a plain click drops it, which is what
        // clicking away from a selection does everywhere else.
        Selection = start == end ? null : BoundsOf(points);
        return false;
    }

    // Set by BeginSelectGesture and consumed by the very next BuildCommand call in the same
    // ApplyToolStroke. A field rather than a parameter because BuildCommand is generic over the pixel
    // and is called from two branches; threading it through both would say the same thing twice.
    private (PixelRect Source, int Dx, int Dy)? _pendingMove;

    private static PixelRect BoundsOf(IReadOnlyList<(int x, int y)> pts)
    {
        var (ax, ay) = pts[0]; var (bx, by) = pts[^1];
        int x = System.Math.Min(ax, bx), y = System.Math.Min(ay, by);
        int w = System.Math.Abs(bx - ax) + 1, h = System.Math.Abs(by - ay) + 1;
        return new PixelRect(x, y, w, h);
    }

    // Undo follows the mode, not the last stroke: each surface keeps its own stack, so switching to
    // color and undoing walks back color strokes and leaves the value-map exactly as it was.
    private bool CanUndo() => ActiveDraft is { } d
        && (IsColorMode ? _colorHistory[d.Id].CanUndo : _history[d.Id].CanUndo);
    private bool CanRedo() => ActiveDraft is { } d
        && (IsColorMode ? _colorHistory[d.Id].CanRedo : _history[d.Id].CanRedo);

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (!CanUndo()) return;
        var d = ActiveDraft!;
        if (IsColorMode) _colorHistory[d.Id].Undo(d.EnsureColor());
        else _history[d.Id].Undo(d.Map);
        AfterHistoryMove(d);
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (!CanRedo()) return;
        var d = ActiveDraft!;
        if (IsColorMode) _colorHistory[d.Id].Redo(d.EnsureColor());
        else _history[d.Id].Redo(d.Map);
        AfterHistoryMove(d);
    }

    private void AfterHistoryMove(VariantDraft d)
    {
        MarkEdited();
        NotifySaveAvailability();
        RebuildSurfaces();
        RefreshThumbnail(d.Id);
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void SelectVariant(EditorVariant v) => SelectedVariant = v;

    // Smallest unused "variant-N" over the draft's current ids (deterministic, no RNG).
    private string NextVariantId()
    {
        for (int n = 1; ; n++) { var id = $"variant-{n}"; if (_draft.Variants.All(v => v.Id != id)) return id; }
    }

    /// <summary>Thumbnail for a variant that may not have a filmstrip entry yet (add/duplicate).
    /// Rendered through the same rule as the preview, so a strip entry and the canvas never disagree
    /// about what a variant looks like.</summary>
    private Bitmap RenderThumbFor(VariantDraft vd)
    {
        using var img = IsColorMode && vd.Color is { } color ? color.ToImage() : vd.Map.ToImage();
        return IsColorMode || _ing.Manifest.Colorization is null
            ? _bridge.ToBitmap(img)
            : VariantImagery.RenderWith(_bridge, img, Mode == LayerKind.Dynamic,
                HueMin, HueMax, SatMin, SatMax, FixedColor, ColorModel, _previewSalt);
    }

    /// <summary>Re-renders every filmstrip thumbnail — used when the mode changes, which changes what
    /// all of them show at once rather than only the one being painted.</summary>
    private void RefreshThumbnails()
    {
        foreach (var v in Variants) RefreshThumbnail(v.Id);
    }

    private bool CanMutateSelected() => SelectedVariant is not null;
    private bool CanDeleteVariant() => Variants.Count > 1;

    [RelayCommand]
    private void AddVariant()
    {
        var vd = _draft.AddVariant(NextVariantId(), $"Variant {_draft.Variants.Count + 1}", 1);
        // In color mode the new variant has to be paintable immediately, not on the next mode change.
        if (IsColorMode) vd.EnsureColor();
        _history[vd.Id] = new EditHistory<GrayPixel>();
        _colorHistory[vd.Id] = new EditHistory<Rgba32>();
        var ev = new EditorVariant(vd.Id, vd.Name, vd.Weight, RenderThumbFor(vd));
        Variants.Add(ev);
        SelectedVariant = ev;
        MarkEdited();
        DeleteVariantCommand.NotifyCanExecuteChanged();
        NotifySaveAvailability();
    }

    [RelayCommand(CanExecute = nameof(CanMutateSelected))]
    private void DuplicateVariant()
    {
        var src = ActiveDraft!;
        // DuplicateVariant clones BOTH rasters when both exist, so a color copy is real art rather
        // than the gray ghost a value-map-only copy would produce.
        var vd = _draft.DuplicateVariant(src.Id, NextVariantId(), $"{src.Name} copy");
        _history[vd.Id] = new EditHistory<GrayPixel>();
        _colorHistory[vd.Id] = new EditHistory<Rgba32>();
        // The relief is part of the art: a duplicated lid keeps its bump the same way it keeps its
        // pixels. DepthMap is immutable, so sharing the reference is safe.
        if (_depths.TryGetValue(src.Id, out var depth)) _depths[vd.Id] = depth;
        var ev = new EditorVariant(vd.Id, vd.Name, vd.Weight, RenderThumbFor(vd));
        Variants.Add(ev);
        SelectedVariant = ev;
        MarkEdited();
        DeleteVariantCommand.NotifyCanExecuteChanged();
        NotifySaveAvailability();
    }

    [RelayCommand(CanExecute = nameof(CanDeleteVariant))]
    private async Task DeleteVariant()
    {
        if (SelectedVariant is not { } target) return;
        var ok = await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,
            "Delete variant?", $"Remove “{target.Name}” from this ingredient.", "Delete"));
        if (!ok) return;
        var idx = Variants.IndexOf(target);
        _draft.RemoveVariant(target.Id);
        // NextVariantId reuses the smallest free id, so a stale stack would be inherited by the next
        // added variant — drop all three (history, color history, depth) with the variant.
        _history.Remove(target.Id);
        _colorHistory.Remove(target.Id);
        _depths.Remove(target.Id);
        Variants.Remove(target);
        target.Thumbnail.Dispose();
        SelectedVariant = Variants.Count == 0 ? null : Variants[Math.Max(0, idx - 1)];
        MarkEdited();
        DeleteVariantCommand.NotifyCanExecuteChanged();
        NotifySaveAvailability();
    }

    /// <summary>
    /// Turns the draft into the Custom ingredient color art has to be saved as, asking first what
    /// becomes of the original. Returns false when the author backed out, in which case nothing has
    /// been changed and nothing will be written.
    /// </summary>
    private async Task<bool> ConvertToCustomAsync()
    {
        var choice = await _dialogs.ShowAsync<ColorSaveChoice>(
            new ColorSaveDialogViewModel(_dialogs, _draft.Name));
        if (choice != ColorSaveChoice.NewIngredient && choice != ColorSaveChoice.Overwrite) return false;

        if (choice == ColorSaveChoice.NewIngredient)
        {
            // A loose .igt IS one file. "Beside the original" therefore means a second file, and the
            // author picks where — asked before anything is renamed, so canceling here leaves the
            // draft exactly as it was rather than half-converted.
            if (_looseSavePath is not null)
            {
                var chosen = await _picker.SaveFileAsync($"Save “{_draft.Name}” as a color ingredient", ".igt");
                if (chosen is null) return false;
                _looseSavePath = chosen;
            }
            // Both must be unique among siblings: the id keys the layer, and the NAME becomes the
            // trait_type every generated item carries, where two layers sharing one merge in the
            // rarity table and ship percentages over 100.
            _draft.Id = Unique($"{_draft.Id}-color", SiblingIds());
            _draft.Name = Unique($"{_draft.Name} (color)", SiblingNames());
        }

        _draft.Kind = LayerKind.Custom;
        _draft.Colorization = null;   // Validator.CheckKind refuses a Custom layer that carries one

        // The draft's kind drives the whole screen: the colorize rail's controls, whether grayscale
        // is still on offer, and whether Save asks this again. It changes here and nowhere else, so
        // this is the one place that has to announce it.
        OnPropertyChanged(nameof(ShowColorRange));
        OnPropertyChanged(nameof(ShowFixedColor));
        OnPropertyChanged(nameof(ShowColorizeMode));
        OnPropertyChanged(nameof(CanPaintGrayscale));
        OnPropertyChanged(nameof(SaveNoteText));
        return true;
    }

    /// <summary>The ingredient ids already taken in this recipe, read live so a layer added since the
    /// editor opened still counts.</summary>
    private HashSet<string> SiblingIds() => LiveRecipe.Ingredients
        .Select(i => i.Manifest.Id).ToHashSet(StringComparer.Ordinal);

    /// <summary>The ingredient names already taken in this recipe.</summary>
    private HashSet<string> SiblingNames() => LiveRecipe.Ingredients
        .Select(i => i.Manifest.Name).ToHashSet(StringComparer.Ordinal);

    private LoadedRecipe LiveRecipe =>
        _session.Current is { } current && current.TryRecipe(_recipe.Manifest.Id, out var live) ? live : _recipe;

    /// <summary>The first of <c>basis</c>, <c>basis 2</c>, <c>basis 3</c>… not already taken.</summary>
    private static string Unique(string basis, ICollection<string> taken)
    {
        if (!taken.Contains(basis)) return basis;
        for (int n = 2; ; n++) { var candidate = $"{basis} {n}"; if (!taken.Contains(candidate)) return candidate; }
    }

    /// <summary>The save in flight, if any: what a second Save joins and what leaving waits for.</summary>
    private Task? _saveRun;

    /// <summary>Saves the layer. A save already running is joined, not duplicated: the generated
    /// command's ExecuteAsync does not consult CanExecute, so two presses (or a close card's
    /// "Save and leave" during a save) would otherwise write the same archive twice at once.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task Save()
    {
        if (_saveRun is { IsCompleted: false } running) return running;
        return _saveRun = SaveCore();
    }

    private async Task SaveCore()
    {
        // Guarded by CanSave; belt-and-suspenders against a bypassed CanExecute (need a save target).
        if (_looseSavePath is null && _session.SourcePath is null) return;

        // THE LOCK IS CHECKED HERE TOO, AND NOT ONLY IN CanSave. A generated RelayCommand's
        // ExecuteAsync does not consult its own CanExecute, so the disabled button was the entire
        // enforcement — and a disabled button is a label. Probed: without this line
        // Executing_save_on_a_locked_book_writes_nothing fails with the archive's bytes changed.
        if (IsReadOnly) return;

        // A Rise save changed this layer's pixels while edits were unsaved here: refuse, say why.
        if (_staleReason is { } stale)
        {
            await _dialogs.ShowErrorAsync("Cannot save this layer", stale);
            return;
        }

        using var write = _looseSavePath is null ? _session.TryBeginWrite() : null;
        if (_looseSavePath is null && write is null)
        {
            await _dialogs.ShowErrorAsync("Cannot save this layer", "Still saving the last change - try again in a moment.");
            return;
        }

        // Ask BEFORE anything is written: the answer decides whether this becomes a new ingredient
        // beside the original or replaces it, and the replacement is not recoverable.
        if (IsColorMode && !IsCustom && !await ConvertToCustomAsync()) return;

        IsSaving = true;
        try
        {
            // The colorize rail is part of the layer, not a preview toy: what it shows is what gets
            // written. (A color save has already converted the draft to Custom, where this no-ops.)
            CommitColorization();

            // The exporter picks each variant's raster from the draft's KIND — color for Custom,
            // value-map for everything else — so there is nothing to rebuild here.
            var (manifest, images) = IngredientDraftExporter.Export(_draft);
            long revision = _draftRevision;

            // Only the surviving draft variants' depth maps: a deleted variant's key was already
            // dropped from _depths (DeleteVariant), but filtering here too means a stale key left by
            // any other path can never reach the file.
            var variantIds = _draft.Variants.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            var depths = _depths
                .Where(kv => variantIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

            // NOTHING ELSE ON THIS PATH VALIDATES. CookBookPersistence writes what it is handed, and
            // the Explorer's own Add checks the ingredient it builds before persisting it - the
            // editor, which can change a layer's KIND and its whole colorization, did not. A layer
            // Validator refuses is a book that fails to validate from then on, reported nowhere near
            // the edit that caused it.
            var problems = Validator.ValidateIngredient(
                new LoadedIngredient { Manifest = manifest, VariantImages = images, Depths = depths });
            if (problems.Count > 0)
            {
                foreach (var i in images.Values) i.Dispose();   // ours until a save path adopts them
                await _dialogs.ShowErrorAsync("Cannot save this layer", Problems.Join(problems));
                return;
            }

            if (_looseSavePath is string loosePath)
                await SaveLooseAsync(loosePath, manifest, images, depths);
            else
                await SaveIntoBookAsync(manifest, images, depths);
            if (revision == _draftRevision) IsDirty = false;
        }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Could not save", ErrorText.For(ex));
        }
        finally { IsSaving = false; }
    }

    /// <summary>Loose (.igt) save: writes the ingredient straight back to its own archive. Loose has no
    /// cookbook, session or Explorer to refresh.</summary>
    /// <param name="loosePath">The .igt the editor was opened on.</param>
    /// <param name="manifest">The manifest to write.</param>
    /// <param name="images">The exported rasters; adopted by the loose editor after writing, freed on failure.</param>
    /// <param name="depths">The surviving variants' depth maps.</param>
    private async Task SaveLooseAsync(string loosePath, IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> images, Dictionary<string, DepthMap> depths)
    {
        var saved = new LoadedIngredient { Manifest = manifest, VariantImages = images, Depths = depths };
        bool adopted = false;
        try
        {
            await AtomicFile.ReplaceAsync(loosePath,
                tmp => IngredientArchive.WriteAsync(tmp, manifest, images, depths));
            var replaced = _ing;
            _ing = saved;
            adopted = true;
            replaced.Dispose();
        }
        finally { if (!adopted) saved.Dispose(); }
    }

    /// <summary>Splices the exported ingredient over the live book's and persists (temp write, atomic
    /// move, rehash, Replace).</summary>
    /// <param name="manifest">The manifest to write.</param>
    /// <param name="images">The rasters; ours until the persisted book adopts them.</param>
    /// <param name="depths">The surviving variants' depth maps.</param>
    private async Task SaveIntoBookAsync(IngredientManifest manifest,
        IReadOnlyDictionary<string, Image<Rgba32>> images, Dictionary<string, DepthMap> depths)
    {
        // THE LOCK IS CHECKED HERE AS WELL AS FIRST IN SaveCore: this is the method that rewrites the
        // archive, so it must refuse on its own account, not trust that its caller already did.
        if (IsReadOnly)
        {
            foreach (var i in images.Values) i.Dispose();
            throw new InvalidOperationException("Editing is locked. Unlock the book to save changes.");
        }

        // Upsert borrows; persistence transfers ownership only after the session adopts the graph.
        var newIng = new LoadedIngredient { Manifest = manifest, VariantImages = images, Depths = depths };
        bool adopted = false;
        try
        {
            var current = _session.Current!;
            var replaced = current.Recipe(_recipe.Manifest.Id).Ingredients
                .FirstOrDefault(i => string.Equals(i.Manifest.Id, manifest.Id, StringComparison.Ordinal));
            var book2 = CookBookEdits.UpsertIngredient(current, _recipe.Manifest.Id, newIng);
            var book3 = await CookBookPersistence.PersistAsync(_session, book2);
            _ing = newIng;
            adopted = true;
            if (replaced is not null)
            {
                var retained = book3.Recipes.SelectMany(r => r.Ingredients)
                    .SelectMany(i => i.VariantImages.Values).ToHashSet(ReferenceEqualityComparer.Instance);
                foreach (var image in replaced.VariantImages.Values)
                    if (!retained.Contains(image)) image.Dispose();
            }
            Saved?.Invoke(book3);
        }
        finally { if (!adopted) newIng.Dispose(); }
    }

    /// <summary>Whether Rise may open: it reads the SAVED picture, so the editor must have no unsaved
    /// edits (otherwise the depth painted there would belong to a picture the file does not hold).</summary>
    public bool CanRise => _rise is not null && !IsDirty && !IsSaving && SelectedVariant is not null;

    /// <summary>Tooltip for the Rise button: why it is dim, or what it does.</summary>
    public string RiseTip => IsDirty
        ? "Save the layer first — Rise reads the saved picture."
        : "Rise this variant into a model.";

    /// <summary>Opens the Rise page on the selected variant. Depth saved there flows back into this editor.</summary>
    [RelayCommand(CanExecute = nameof(CanRise))]
    private void Rise()
    {
        // A disabled button is a label: the generated command does not consult CanExecute.
        if (!CanRise || SelectedVariant is not { } variant) return;
        var source = new Nfty.App.Rise.VariantRiseSource(_recipe, _ing, variant.Id, _bridge, _session, _isEditing, _looseSavePath);
        source.LooseSaved += OnLooseRiseSaved;
        var page = _rise!(source);
        page.Saved += OnRiseSaved;
        _nav.To(page);
    }

    // A Rise save into the book: take the saved ingredient's depth so this editor's next Save does not
    // write the old maps back over it, rebuild the surroundings, and tell the Explorer as for any save.
    private void OnRiseSaved(LoadedCookBook book)
    {
        AdoptExternalSave(book);
        RefreshFromBook(book);
        Saved?.Invoke(book);
    }

    /// <summary>Reloads this editor's draft from the ingredient a save made elsewhere (a Rise page) put into
    /// <paramref name="book"/>. The ingredient is found by id; a book without it changes nothing.</summary>
    /// <param name="book">The graph the other page's save produced.</param>
    internal void AdoptExternalSave(LoadedCookBook book)
    {
        var fresh = book.Recipes.FirstOrDefault(r => r.Manifest.Id == _recipe.Manifest.Id)?
            .Ingredients.FirstOrDefault(i => i.Manifest.Id == _ing.Manifest.Id);
        if (fresh is null || SameStored(fresh, _ing)) return;   // another ingredient's save: not ours to reload
        AdoptSavedDepth(fresh);
    }

    // What a Rise save can change on an ingredient: the depth of a variant, or (voxel-ready) its pixels.
    private static bool SameStored(LoadedIngredient a, LoadedIngredient b) =>
        a.Depths.Count == b.Depths.Count
        && a.Depths.All(kv => b.Depths.TryGetValue(kv.Key, out var o) && o.ToBytes().AsSpan().SequenceEqual(kv.Value.ToBytes()))
        && a.VariantImages.Count == b.VariantImages.Count
        && a.VariantImages.All(kv => b.VariantImages.TryGetValue(kv.Key, out var o) && (ReferenceEquals(kv.Value, o) || PixelCompare.Same(kv.Value, o)));


    /// <summary>The stored depth map of a variant as this editor holds it, or null (test hook).</summary>
    internal DepthMap? DepthOf(string variantId) => _depths.GetValueOrDefault(variantId);

    private void OnLooseRiseSaved(LoadedIngredient saved) => AdoptSavedDepth(saved);

    private void AdoptSavedDepth(LoadedIngredient saved) => LoadDraft(saved);

    [RelayCommand]
    private async Task Back()
    {
        if (await ConfirmLeaveAsync()) _nav.Back();
    }

    /// <inheritdoc />
    public bool HasUnsavedWork => IsDirty;

    /// <inheritdoc />
    public bool IsBusy => IsSaving;

    /// <inheritdoc />
    public async Task<bool> ConfirmLeaveAsync()
    {
        // A save that is running decides what is unsaved: asking now would offer to discard what is
        // being written, and Discard would let the window close mid-write.
        if (_saveRun is { IsCompleted: false } saving)
        {
            try { await saving; }
            catch (Exception) { /* Save reports its own failure; the page then asks as usual */ }
        }
        if (!IsDirty) return true;
        var choice = await _dialogs.ShowAsync<LeaveChoice>(new LeaveDialogViewModel(_dialogs,
            "Leave the editor?",
            $"{_ing.Manifest.Name} has unsaved changes. Leaving discards them.",
            canSave: CanSave));
        switch (choice)
        {
            case LeaveChoice.Discard:
                return true;
            case LeaveChoice.SaveAndLeave:
                await Save();
                return !IsDirty;
            default:
                return false;      // Stay, and a card dismissed without an answer
        }
    }

    [RelayCommand] private void RerollPreview() { _previewSalt++; RebuildSurfaces(); }

    // Preview presentation state (no effect on the draft or the rendered bitmaps). Both buttons are
    // toggles: the mockup gives them no separate "restore" affordance, so each undoes itself.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewHeight))]
    [NotifyPropertyChangedFor(nameof(EnlargePreviewTip))]
    private bool _previewEnlarged;

    partial void OnPreviewEnlargedChanged(bool value) => SaveViewState();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPaintCanvas))]
    [NotifyPropertyChangedFor(nameof(PreviewBlipLabel))]
    [NotifyPropertyChangedFor(nameof(PreviewBlipTip))]
    [NotifyPropertyChangedFor(nameof(FillPanePreviewTip))]
    private bool _previewFillsPane;

    /// <summary>Side of the corner preview tile: normal inset, or enlarged in place. Three sizes
    /// exist in all and they are monotonic — this tile, this tile enlarged, and the whole pane —
    /// so enlarged stops short of the 320px canvas rather than covering it, which is what the next
    /// button along already does.</summary>
    public double PreviewHeight => PreviewEnlarged ? 208 : 120;

    /// <summary>The canvas pane shows the paint canvas unless the preview has taken it over.</summary>
    public bool ShowPaintCanvas => !PreviewFillsPane;

    /// <summary>The corner tile names whichever half of the pair it is showing. It shows the one
    /// the big canvas is not, so the two together are always the source and the result.</summary>
    public string PreviewBlipLabel => PreviewFillsPane ? "SOURCE" : "PREVIEW";

    /// <summary>Tooltip for the corner tile, matching <see cref="PreviewBlipLabel"/>.</summary>
    public string PreviewBlipTip => PreviewFillsPane
        ? "The grayscale value map you are painting"
        : "The colorized result, as generation would render it";

    /// <summary>Both sizing buttons are toggles and say so, because a button that only enlarges
    /// leaves the reader looking for the one that undoes it.</summary>
    public string EnlargePreviewTip => PreviewEnlarged ? "Shrink preview" : "Enlarge preview";

    /// <summary>Tooltip for the fill-pane toggle. See <see cref="EnlargePreviewTip"/>.</summary>
    public string FillPanePreviewTip => PreviewFillsPane
        ? "Return the pane to the paint canvas"
        : "Fill pane with preview";

    [RelayCommand] private void EnlargePreview() => PreviewEnlarged = !PreviewEnlarged;
    [RelayCommand] private void FillPanePreview() => PreviewFillsPane = !PreviewFillsPane;

    /// <summary>Frees every editor bitmap.</summary>
    public void Dispose()
    {
        Closed?.Invoke();   // let the Explorer drop its reference BEFORE we tear anything down
        Detached?.Invoke(); // a following viewer takes its last copy while the images are alive
        Detached = null;
        ViewerChanged = null;
        _viewerArt?.Dispose();
        Saved = null;   // release any subscriber (e.g. the Explorer) when the editor is navigated away
        Closed = null;
        foreach (var v in Variants) v.Thumbnail.Dispose();
        DisposeReferences();   // the two cached stacks + every Kitchen graph opened this session
        Canvas?.Dispose(); Preview?.Dispose();
        if (_ownedBook is not null) _ing.Dispose(); // the current saved snapshot may differ from the wrapper
        _ownedBook?.Dispose();
    }
}
