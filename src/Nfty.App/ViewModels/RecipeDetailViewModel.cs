using System;
using System.Globalization;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Nfty.App.Converters;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Services;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.App.ViewModels;

/// <summary>
/// One row of the recipe's layer stack.
///
/// <para>A mutable observable object rather than a record, because reordering RENUMBERS every row it
/// passes and the rows themselves are the selection's identity: <see cref="RecipeDetailViewModel"/>
/// re-seats the same instances rather than projecting new ones, so the row the keyboard is moving
/// survives its own move. Building fresh rows would leave <c>SelectedLayer</c> pointing at an object
/// no longer in the table, and the second Alt+Up would have nothing to act on.</para>
/// </summary>
public partial class LayerRow : ObservableObject
{
    /// <summary>Its position in layerOrder, 1-based, as the table numbers it — the layer's depth,
    /// counting from the bottom of the stack (1 paints first, furthest back).</summary>
    [ObservableProperty] private int _index;

    /// <summary>Whether this is the row a keyboard reorder acts on; drives the row's accent wash.</summary>
    [ObservableProperty] private bool _isSelected;

    /// <summary>How often this layer is left out of an asset entirely, as a percent. Zero — the
    /// overwhelmingly common case — means it always appears.</summary>
    /// <remarks>
    /// Edited in place and committed when the field is DONE being edited rather than on every
    /// change: a save rewrites every PNG in the book, and a stepper spun from 0 to 85 would
    /// otherwise be eighty-five of them. The view commits on lost focus and on Enter, which is what
    /// "done" means for a numeric field.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AbsentText))]
    private double _absentPercent;

    /// <summary>The chance as the table prints it when the layer is not being edited.</summary>
    public string AbsentText => AbsentPercent <= 0
        ? "\u2014"
        : AbsentPercent >= 100 ? "never" : $"{AbsentPercent:0.##}%";

    /// <summary>Builds a row.</summary>
    /// <param name="index">Its 1-based depth.</param>
    /// <param name="id">The ingredient's id.</param>
    /// <param name="layer">Its display name.</param>
    /// <param name="kind">The layer kind using its enum spelling: Dynamic, Static or Custom.</param>
    /// <param name="variantCount">How many variants it offers.</param>
    /// <param name="absentPercent">How often the recipe leaves it out, 0..100.</param>
    public LayerRow(int index, string id, string layer, string kind, int variantCount,
        double absentPercent = 0)
    {
        _index = index;
        _absentPercent = absentPercent;
        Id = id;
        Layer = layer;
        Kind = kind;
        VariantCount = variantCount;
    }

    /// <summary>The ingredient's id.</summary>
    public string Id { get; }
    /// <summary>The layer's first variant as the Ingredient pane's variant table draws it (Custom art
    /// as-is, Dynamic/Static colorized), so both tables show the art beside the name. Owned by the
    /// pane; null when the layer has no variant.</summary>
    public Avalonia.Media.Imaging.Bitmap? Thumbnail { get; init; }
    /// <summary>Its display name.</summary>
    public string Layer { get; }
    /// <summary>The layer kind using its enum spelling: Dynamic, Static or Custom.</summary>
    public string Kind { get; }
    /// <summary>How many variants it offers.</summary>
    public int VariantCount { get; }

    /// <summary>Whether this layer rolls its color per asset.</summary>
    public bool IsDynamic => Kind == "Dynamic";
    /// <summary>Whether this layer applies one fixed color.</summary>
    public bool IsStatic => Kind == "Static";
    /// <summary>Whether this layer composites as-is.</summary>
    public bool IsCustom => Kind == "Custom";
}
/// <summary>One side of a rule, named the way the panel reads it.</summary>
/// <param name="Ingredient">The layer's display name.</param>
/// <param name="Variant">The variant's display name.</param>
public record RuleTargetRow(string Ingredient, string Variant);
/// <summary>Which relation the rules panel is showing.</summary>
public enum RuleFilter
{
    /// <summary>Every rule. The default, and the zero value.</summary>
    All,
    /// <summary>Only "never together".</summary>
    Exclude,
    /// <summary>Only "always together".</summary>
    Require,
}

/// <summary>One incompatibility rule as the Rules panel shows it.</summary>
/// <param name="IsExclude">True for an exclude rule, false for a require — which picks the glyph.</param>
/// <param name="When">The trigger.</param>
/// <param name="Targets">What it forbids or requires.</param>
public record RuleRow(bool IsExclude, RuleTargetRow When, IReadOnlyList<RuleTargetRow> Targets)
{
    /// <summary>The relationship as one word, printed under the mark. The mark alone was a
    /// vocabulary the reader had to learn before the panel said anything.</summary>
    public string ShortText => IsExclude ? "never" : "always";

    /// <summary>The relationship spelled out. Require is stated as a CONJUNCTION on purpose: the
    /// enum's own documentation said "one of the targets" until it was corrected, and a reader who
    /// believes that will write a rule that does the opposite of what they meant.</summary>
    public string RelationTip => IsExclude
        ? "Never together — if this variant is rolled, none of these may be."
        : "Always together — if this variant is rolled, every one of these must be too.";
}

/// <summary>Borrows the session graph, owns the hero bitmap and preserves authored rule identity.</summary>
public partial class RecipeDetailViewModel : ViewModelBase, IDisposable
{
    private readonly Action<string> _openIngredient;
    private readonly IImageBridge _bridge;

    /// <summary>Reorders one layer and returns the SAVED graph, or null when the move was refused
    /// (editing locked, no file to write to) or failed — in which case the reason has already been
    /// reported. Null for a detail pane with no owner to persist through, which is what leaves
    /// <see cref="CanReorder"/> permanently false in a fixture.</summary>
    private readonly Func<string, int, Task<LoadedCookBook?>>? _moveLayer;

    /// <summary>Applies a rule edit and saves, through whoever owns the book. Null in a fixture and
    /// on any pane with no file behind it, which is what leaves the three rule commands disabled.</summary>
    private readonly Func<Func<RecipeManifest, RecipeManifest>, string, Task<LoadedCookBook?>>? _editRules;

    /// <summary>The dialog layer the add/edit form is shown through. Null alongside
    /// <see cref="_editRules"/> for the same reason.</summary>
    private readonly IDialogService? _dialogs;

    /// <summary>Sets the recipe's canvas and saves, through whoever owns the book. Null in a
    /// fixture and on any pane with no file behind it.</summary>
    private readonly Func<Dimensions?, Task<LoadedCookBook?>>? _changeCanvas;

    /// <summary>The recipe's effective canvas, <c>32 × 48</c>: its own size, or the book's.</summary>
    public string CanvasSizeText { get; }

    /// <summary>Whether the recipe states no size of its own and follows the book's default - the
    /// chip's muted <c>default</c> suffix. Ink-toggled, so the chip is one width either way.</summary>
    public bool CanvasIsDefault { get; }

    /// <summary>The word after the size: <c>default canvas</c> when the recipe follows the book,
    /// <c>canvas</c> when it states its own. It is the row's last stat, so a longer word moves nothing.</summary>
    public string CanvasWord => CanvasIsDefault ? "default canvas" : "canvas";

    /// <summary>Whether any layer of the recipe holds a picture. nfty never resizes art, so a
    /// recipe with art keeps its size.</summary>
    public bool HasArt { get; }

    /// <summary>Why Change size is unavailable, for the disabled button's tooltip; the action
    /// itself when it is available.</summary>
    public string ChangeSizeTip => HasArt
        ? "Remove the layers first: nfty never resizes art, so a recipe holding pictures keeps its size."
        : _changeCanvas is null
            ? "This recipe is not saved anywhere, so its size cannot change here."
            : !CanReorder
                ? "Editing is locked. Unlock to make changes."
                : "Set the size every asset of this recipe is drawn at. It may differ from the book's default.";

    // The size is STRUCTURE, so it takes the edit lock like rules and layer order: a card the lock
    // would refuse on Apply must not open at all (a form greeting with a refusal teaches ignoring it).
    private bool CanChangeSize() => _changeCanvas is not null && _dialogs is not null && !HasArt && CanReorder;

    /// <summary>Opens the Change size card and saves what it returns.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeSize))]
    private async Task ChangeSize()
    {
        if (_dialogs is null || _changeCanvas is null) return;
        var card = await _dialogs.ShowAsync<RecipeCanvasDialogViewModel>(new RecipeCanvasDialogViewModel(
            _dialogs, _recipe.Manifest.Name, _recipe.Manifest.Canvas, _book.Manifest.Canvas));
        if (card is null) return;   // dismissed
        await _changeCanvas(card.Canvas);
    }

    // Not readonly: a reorder hands back a NEW graph (Core's edits are pure), and this pane re-projects
    // itself onto it rather than being rebuilt — see Rebind.
    private LoadedRecipe _recipe;
    private LoadedCookBook _book;

    [ObservableProperty] private int _rollSeed = 1;

    /// <summary>
    /// Which face the reroll button's die is showing, 1 to 6.
    /// </summary>
    /// <remarks>
    /// <para>Pure decoration, and deliberately so: the picture above it is one roll of this recipe
    /// and the die is the button that asks for another, so the face is FEEDBACK that a roll
    /// happened. It is not the seed, does not reach a manifest and changes no asset.</para>
    ///
    /// <para>It never repeats on consecutive presses. A fair d6 lands on the same face about one
    /// press in six, and a button whose only confirmation is a glyph that did not change reads as a
    /// button that did not work - so <see cref="Reroll"/> picks from the five faces it is NOT
    /// showing. That is what makes it honest about the one thing it is for.</para>
    /// </remarks>
    [ObservableProperty] private int _dieFace = 4;
    [ObservableProperty] private Bitmap _hero;

    /// <summary>Whether the layer table offers reordering — the Explorer's edit lock, pushed in.
    /// Observable rather than a <c>Func&lt;bool&gt;</c> (the pattern the ingredient detail uses for
    /// the same lock) because the lock flips while this pane is open and the grips have to ghost and
    /// un-ghost with it, without the pane being rebuilt.</summary>
    [ObservableProperty] private bool _canReorder;

    /// <summary>The row a keyboard reorder moves. Selection is deliberately separate from clicking a
    /// row, which navigates to that ingredient and takes this whole pane with it.</summary>
    [ObservableProperty] private LayerRow? _selectedLayer;

    partial void OnSelectedLayerChanged(LayerRow? oldValue, LayerRow? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    /// <summary>The recipe's display name.</summary>
    public string Name { get; }
    /// <summary>Its layer stack, in composite order. Observable and reordered in place.</summary>
    public ObservableCollection<LayerRow> Layers { get; }
    /// <summary>Its incompatibility rules, as authored — the order <c>inspect</c> prints and
    /// <c>remove rule --at</c> addresses them by. <see cref="Rules"/> is the view over this.</summary>
    private readonly IReadOnlyList<RuleRow> _allRules;

    /// <summary>
    /// The rules the panel shows: filtered, then sorted.
    /// </summary>
    /// <remarks>
    /// The default is AS AUTHORED, and that matters beyond taste: the CLI addresses a rule by its
    /// 1-based position in the manifest, so a panel that opened in some other order would be quietly
    /// disagreeing with <c>nfty inspect</c> about which rule is number 3. Sorting is a view the
    /// reader asks for; reopening the pane restores its authored order.
    ///
    /// <para>Rule order is otherwise meaningless — <c>RulesEngine.IsLegal</c> evaluates every rule
    /// and short-circuits on the first violation, so no reordering can change a roll. That is what
    /// makes sorting safe here and NOT safe on the layer table above, whose order is the paint order
    /// and drives which RNG draw reaches which layer.</para>
    /// </remarks>
    public IReadOnlyList<RuleRow> Rules => RuleSort.Order(
        _allRules.Where(Matches).ToList(),
        static (r, col) => col switch
        {
            "Trigger" => r.When.Ingredient + "\u0000" + r.When.Variant,
            "Target" => r.Targets.Count == 0
                ? string.Empty
                : r.Targets[0].Ingredient + "\u0000" + r.Targets[0].Variant,
            "Relation" => r.ShortText,
            _ => null,
        });

    /// <summary>The rules rail's sort. "Authored" is not a column any header offers — it is the
    /// natural order, which <see cref="TableSort.Order"/> falls back to for an unknown key, so the
    /// panel opens agreeing with the CLI.</summary>
    public TableSort RuleSort { get; }

    /// <summary>Which relation the panel is showing.</summary>
    [ObservableProperty] private RuleFilter _ruleFilter = RuleFilter.All;

    partial void OnRuleFilterChanged(RuleFilter value)
    {
        OnPropertyChanged(nameof(Rules));
        OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(EmptyRuleText));
        OnPropertyChanged(nameof(FilterEmptied));
        OnPropertyChanged(nameof(FilterHidesSome));
        OnPropertyChanged(nameof(HiddenRuleText));
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterExclude));
        OnPropertyChanged(nameof(IsFilterRequire));
    }

    private bool Matches(RuleRow r) => RuleFilter switch
    {
        RuleFilter.Exclude => r.IsExclude,
        RuleFilter.Require => !r.IsExclude,
        _ => true,
    };

    /// <summary>Whether the filter is hiding anything — the panel says so rather than letting a
    /// filtered view be mistaken for a recipe that has fewer rules than it does.</summary>
    public bool FilterHidesSome => Rules.Count < _allRules.Count;

    /// <summary>What the filter is hiding, in words.</summary>
    public string HiddenRuleText => $"{_allRules.Count - Rules.Count} hidden by the filter";

    /// <summary>Picks which relation to show.</summary>
    /// <param name="filter">"all", "exclude" or "require".</param>
    [RelayCommand]
    private void FilterRules(string filter) => RuleFilter = filter switch
    {
        "exclude" => RuleFilter.Exclude,
        "require" => RuleFilter.Require,
        _ => RuleFilter.All,
    };

    /// <summary>Whether the "all" chip is the active one.</summary>
    public bool IsFilterAll => RuleFilter == RuleFilter.All;
    /// <summary>Whether the "never" chip is the active one.</summary>
    public bool IsFilterExclude => RuleFilter == RuleFilter.Exclude;
    /// <summary>Whether the "always" chip is the active one.</summary>
    public bool IsFilterRequire => RuleFilter == RuleFilter.Require;

    /// <summary>The hero's factor arithmetic (mockup .rfactors): one kind-tinted chip per layer,
    /// illustrating variant counts, rather than the DNA total (which also accounts for colors, rules
    /// and zero-weight choices).</summary>
    public IReadOnlyList<FactorChip> Factors { get; private set; }

    /// <summary>The unique DNA this recipe admits - legal variant combinations times each dynamic
    /// layer's quantized colors - worded by <see cref="SpaceText"/>, or an em dash when the recipe
    /// cannot be counted.</summary>
    public string TotalText { get; }

    private static string RecipeDna(LoadedCookBook book, string recipeId)
    {
        try
        {
            var space = UniqueSpace.Count(book)[recipeId];
            return space.IsCountable ? SpaceText.Describe(space.Total, space.Certainty, compact: true) : "—";
        }
        catch { return "—"; }   // informational: a mid-edit book must still open
    }
    /// <summary>The three hero counts, split into the FIGURE and the WORD for it.</summary>
    /// <remarks>
    /// They used to be three finished sentences in one muted mono style — "5 layers  13 variants
    /// 1 rule" — which is a row a reader has to actually read rather than scan. The numbers are
    /// what the eye is after, so they get the ink and the words stay muted, which is exactly what
    /// the "unique DNA" line one row above already does. The whole-sentence properties
    /// stay: the tests and the status bar read them, and a sentence is the right form there.
    /// </remarks>
    public string LayerCount { get; } = "";

    /// <inheritdoc cref="LayerCount"/>
    public string LayerCountWord { get; } = "";

    /// <inheritdoc cref="LayerCount"/>
    public string VariantCount { get; } = "";

    /// <inheritdoc cref="LayerCount"/>
    public string VariantCountWord { get; } = "";

    /// <inheritdoc cref="LayerCount"/>
    public string RuleCount { get; } = "";

    /// <inheritdoc cref="LayerCount"/>
    public string RuleCountWord { get; } = "";

    /// <summary>"N layers", pluralised.</summary>
    public string LayerCountText { get; }
    /// <summary>"N variants", pluralised.</summary>
    public string VariantCountText { get; }
    /// <summary>"N rules", pluralised.</summary>
    public string RuleCountText { get; }

    /// <summary>Just the number, for the panel header's badge. Separate from
    /// <see cref="RuleCountText"/>, which is the hero's "2 rules" sentence — a badge that read
    /// "2 rules" beside a heading that already reads RULES says the word twice.</summary>
    public string RulesBadgeText { get; }

    /// <summary>Whether the panel shows its table or its empty state. Reads the FILTERED view, so
    /// a filter that matches nothing shows an empty state rather than column heads over no rows —
    /// and the empty state says which of the two emptinesses it is.</summary>
    public bool HasRules => Rules.Count > 0;

    /// <summary>Whether the RECIPE has any rules — as opposed to <see cref="HasRules"/>, which is
    /// about the filtered view. The count badge and the filter chips both hang off this one: a
    /// filter narrows the view and never the count, and a badge that vanished when a filter matched
    /// nothing said the recipe had no rules when it has two. Chips over a recipe with no rules at
    /// all are three controls for a choice that cannot change anything.</summary>
    public bool RecipeHasRules => _allRules.Count > 0;

    /// <summary>The recipe has rules but the filter matched none of them. Distinct from
    /// <c>!HasRules</c>, which is ALSO true when the recipe is empty — binding the filtered empty
    /// state to that drew the sentence twice, once in each row.</summary>
    public bool FilterEmptied => RecipeHasRules && !HasRules;

    /// <summary>The Explorer's existing confirmed delete action for this whole recipe.</summary>
    public IAsyncRelayCommand? DeleteItemCommand { get; }
    /// <summary>Whether this pane has a persistence owner to delete through.</summary>
    public bool HasDeleteAction => DeleteItemCommand is not null;

    /// <summary>The empty state's sentence: a recipe with no rules and a filter that matched none
    /// are different situations, and one of them is undone by a click.</summary>
    public string EmptyRuleText => _allRules.Count == 0
        ? "No incompatibility rules"
        : "No rules of that kind";

    /// <summary>Builds the Recipe detail pane.</summary>
    /// <param name="recipe">The recipe to describe.</param>
    /// <param name="book">Its owning book, for the canvas and a sample roll.</param>
    /// <param name="bridge">Converts an ImageSharp frame to an Avalonia bitmap.</param>
    /// <param name="openIngredient">Selects a layer in the tree when a rule row is clicked.</param>
    /// <param name="moveLayer">Moves a layer to a depth and saves, returning the saved graph — null
    /// (the default) for a pane with nothing to persist through, which disables reordering outright.</param>
    /// <param name="canReorder">Whether editing is unlocked right now.</param>
    /// <param name="editRules">Applies a rule edit and saves, returning the saved graph — null (the
    /// default) for a pane with nothing to persist through, which disables rule authoring outright,
    /// exactly as a null <paramref name="moveLayer"/> disables reordering.</param>
    /// <param name="dialogs">The dialog layer the add/edit form is shown through. Null alongside
    /// <paramref name="editRules"/>: a form that cannot save is not worth opening.</param>
    /// <param name="rise">Opens the Rise page on the roll the hero shows (given its seed). Null where
    /// Rise is not offered, which disables the button rather than hiding it.</param>
    /// <param name="deleteItem">The Explorer's lock-gated, confirmed delete action for the whole recipe.</param>
    /// <param name="changeCanvas">Sets the recipe's canvas (null = follow the book) and saves,
    /// returning the saved graph. Null where there is nothing to persist through, which disables
    /// Change size rather than hiding it.</param>
    public RecipeDetailViewModel(LoadedRecipe recipe, LoadedCookBook book, IImageBridge bridge,
        Action<string> openIngredient,
        Func<string, int, Task<LoadedCookBook?>>? moveLayer = null, bool canReorder = false,
        Func<Func<RecipeManifest, RecipeManifest>, string, Task<LoadedCookBook?>>? editRules = null,
        IDialogService? dialogs = null,
        Action<int>? rise = null, IAsyncRelayCommand? deleteItem = null,
        Func<Dimensions?, Task<LoadedCookBook?>>? changeCanvas = null)
    {
        DeleteItemCommand = deleteItem;
        _changeCanvas = changeCanvas;
        var canvas = CookBookCanvas.Of(book.Manifest, recipe.Manifest);
        CanvasSizeText = CanvasWords.Of(canvas);
        CanvasIsDefault = recipe.Manifest.Canvas is null;
        HasArt = recipe.Ingredients.Any(i => i.VariantImages.Count > 0);
        _rise = rise;
        _recipe = recipe; _book = book; _bridge = bridge; _openIngredient = openIngredient;
        _moveLayer = moveLayer;
        _canReorder = canReorder;
        _editRules = editRules;
        _dialogs = dialogs;
        Name = recipe.Manifest.Name;

        // Numbered from LayerDepth, NOT from the filtered position. The two agree on every legal book
        // and diverge on one that names a layer it does not carry — and there the position is a lie: it
        // was fed straight back into LayerDepth.MoveTo as a depth, so a move landed somewhere the user
        // had not pointed at. Taking the real depth makes LayerRow.Index a depth by construction, which
        // is what lets every path below just use it.
        var ingById = recipe.Ingredients.ToDictionary(i => i.Manifest.Id, StringComparer.Ordinal);
        Layers = new ObservableCollection<LayerRow>(
            LayerDepth.Ordered(recipe.Manifest)
                .Where(l => ingById.ContainsKey(l.IngredientId))
                .Select(l => new LayerRow(l.Depth, l.IngredientId, ingById[l.IngredientId].Manifest.Name,
                    ingById[l.IngredientId].Manifest.Kind.ToString(),
                    ingById[l.IngredientId].Manifest.Variants.Count,
                    recipe.Manifest.AbsentPercentOf(l.IngredientId))
                {
                    Thumbnail = ingById[l.IngredientId].Manifest.Variants.Count == 0 ? null
                        : Nfty.App.Imaging.VariantImagery.Render(bridge, ingById[l.IngredientId],
                            ingById[l.IngredientId].Manifest.Variants[0].Id),
                }));

        _allRules = recipe.Manifest.Rules.Select(r => MapRule(r, recipe)).ToList();
        RuleSort = new TableSort("Authored", () => OnPropertyChanged(nameof(Rules)));

        var ordered = Ordered();
        Factors = BuildFactors(ordered, _recipe.Manifest);
        // The recipe's UNIQUE DNA, from the counter the CookBook card's rows read, so the two
        // screens cannot disagree. Was the chips' product under the label "art combinations": a
        // second name for a second figure (variants only, no color) beside every other screen's
        // "Unique DNA". The chips stay as the variant factors; the colors are the rest.
        TotalText = RecipeDna(book, recipe.Manifest.Id);
        LayerCount = Layers.Count.ToString();
        LayerCountWord = Layers.Count == 1 ? "layer" : "layers";
        LayerCountText = Layers.Count == 1 ? "1 layer" : $"{Layers.Count} layers";
        int variants = ordered.Sum(i => i.Manifest.Variants.Count);
        VariantCount = variants.ToString();
        VariantCountWord = variants == 1 ? "variant" : "variants";
        VariantCountText = variants == 1 ? "1 variant" : $"{variants} variants";
        RuleCount = _allRules.Count.ToString();
        RuleCountWord = _allRules.Count == 1 ? "rule" : "rules";
        RuleCountText = _allRules.Count == 1 ? "1 rule" : $"{_allRules.Count} rules";
        RulesBadgeText = _allRules.Count.ToString(CultureInfo.InvariantCulture);

        _hero = BuildHero();
    }

    /// <summary>This recipe's ingredients in paint order, skipping any the layer order names but the
    /// recipe does not carry (a broken book must still open — see Validator's report-never-throw rule).</summary>
    private List<LoadedIngredient> Ordered()
    {
        var ingById = _recipe.Ingredients.ToDictionary(i => i.Manifest.Id, StringComparer.Ordinal);
        return _recipe.Manifest.LayerOrder.Where(ingById.ContainsKey).Select(id => ingById[id]).ToList();
    }

    /// <summary>
    /// The hero's factor arithmetic: one chip per layer, multiplied together.
    /// </summary>
    /// <remarks>
    /// AN OPTIONAL LAYER COUNTS ONE HIGHER, because "not there" is a distinct outcome the roll can
    /// land on — a two-variant layer that may be left out offers three. A layer that never appears
    /// counts ONE, not its variants: it has exactly one outcome. Get either wrong and the chips
    /// multiply out to a number that disagrees with the Unique DNA tile beside them, which is the
    /// class of defect this panel has been bitten by before.
    /// </remarks>
    private static IReadOnlyList<FactorChip> BuildFactors(
        IReadOnlyList<LoadedIngredient> ordered, RecipeManifest manifest) => ordered
        .Select((ing, idx) =>
        {
            double absent = manifest.AbsentPercentOf(ing.Manifest.Id);
            int count = absent >= 100
                ? 1
                : ing.Manifest.Variants.Count + (absent > 0 ? 1 : 0);
            return new FactorChip(ing.Manifest.Name, count, ing.Manifest.Kind, ShowTimes: idx > 0,
                Variants: ing.Manifest.Variants.Count, Optional: absent > 0);
        })
        .ToList();

    // ---- reorder --------------------------------------------------------------------------------

    /// <summary>Moves the selected row by <paramref name="rows"/> positions <b>in the table</b>: -1 is
    /// one row up, +1 one row down. Table direction, not stack direction — the table lists depth
    /// ascending down the page, so moving a row UP moves it towards #1, which paints FIRST and sits
    /// furthest back. That inversion is why the table carries a permanent hint saying so.</summary>
    /// <param name="rows">How many rows to move, signed.</param>
    /// <returns>True when the stack actually changed and was saved.</returns>
    public Task<bool> MoveSelectedRowsAsync(int rows) =>
        SelectedLayer is { } row ? MoveToDepthAsync(row, row.Index + rows) : Task.FromResult(false);

    /// <summary>
    /// Drops a dragged row into a <b>slot</b> — a gap between the visible rows, 0 above the first and
    /// <c>Layers.Count</c> below the last — and moves it to whatever depth that lands on.
    ///
    /// <para>The translation lives here rather than in the view because it needs the rows and their
    /// depths, and those are only the same number on a book that carries every layer it stacks. The
    /// row that currently occupies the destination is what names the depth: land where it is, and the
    /// list re-seats around it exactly as <c>LayerDepth.MoveTo</c> defines.</para>
    /// </summary>
    /// <param name="row">The dragged layer.</param>
    /// <param name="slot">The gap it was dropped into.</param>
    /// <returns>True when the stack actually changed and was saved.</returns>
    public Task<bool> MoveToSlotAsync(LayerRow row, int slot)
    {
        ArgumentNullException.ThrowIfNull(row);
        int from = Layers.IndexOf(row);
        if (from < 0 || Layers.Count == 0) return Task.FromResult(false);

        // A slot below the dragged row is one place higher once that row is lifted out of the list.
        int to = Math.Clamp(slot > from ? slot - 1 : slot, 0, Layers.Count - 1);
        return to == from ? Task.FromResult(false) : MoveToDepthAsync(row, Layers[to].Index);
    }

    /// <summary>Moves one layer to a 1-based depth and saves the book.</summary>
    /// <param name="row">The layer to move.</param>
    /// <param name="depth">Where to put it. Clamped to the stack, mirroring <c>LayerDepth.MoveTo</c>,
    /// so nudging the top or bottom layer off the end is a no-op rather than an error — and, because
    /// the clamp is applied before anything is written, not a pointless save either.</param>
    /// <returns>True when the stack actually changed and was saved.</returns>
    public async Task<bool> MoveToDepthAsync(LayerRow row, int depth)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_moveLayer is null || !CanReorder) return false;
        // Clamped against the STACK, not the visible rows: on a book that stacks a layer it does not
        // carry there are fewer rows than depths, and clamping to the row count would refuse the
        // bottom of the stack outright.
        int target = Math.Clamp(depth, 1, LayerDepth.Count(_recipe.Manifest));
        if (target == row.Index) return false;

        var book = await _moveLayer(row.Id, target);
        if (book is null) return false;   // refused or failed; the owner has already said why
        await RebindAsync(book);
        return true;
    }

    /// <summary>
    /// Whether this recipe has any layer that may be left out — and therefore whether the table
    /// shows its chance column at all.
    /// </summary>
    /// <remarks>
    /// <b>DERIVED, never stored.</b> A stored flag beside the chances could disagree with them —
    /// off with a chase item still set, or on with nothing — and then something has to decide which
    /// one generation believes. There is nothing to disagree about here because there is only one
    /// of them: the toggle IS the data. Turning it off clears every chance, which is why the
    /// command below asks first.
    /// </remarks>
    public bool OptionalLayers => _recipe.Manifest.HasOptionalLayers;

    /// <summary>Whether the optional-layer chances can be edited: the same gate reordering and rule
    /// authoring use, because a chance is structure — what a recipe can produce — not pixels.</summary>
    public bool CanEditChances => _editRules is not null && _dialogs is not null && CanReorder;

    /// <summary>
    /// Turns optional layers on or off for this recipe.
    /// </summary>
    /// <remarks>
    /// Turning it ON writes nothing: every layer still always appears, and the column simply
    /// appears with every row reading a dash, ready to be given a number. That asymmetry is the one
    /// cost of deriving the toggle rather than storing it, and it is the right way round — the
    /// destructive direction is the one that asks.
    /// </remarks>
    /// <remarks>
    /// NOT gated by the edit lock, unlike the fields it reveals — and that is the same distinction
    /// the pencil already draws. Turning the column ON writes nothing; it shows numbers the recipe
    /// already has, and a locked book is a book you can still LOOK at. Only turning it off is
    /// destructive, and that goes through the seam, which is gated and says so.
    ///
    /// <para>The contrast sweep is what surfaced this. Gated, the toggle rendered disabled at 0.38
    /// and measured 1.41 against a floor of 2.0 — unreadable. The fix is not a brighter disabled
    /// state but noticing that a control which only reveals information had no business being
    /// disabled for someone who is allowed to read.</para>
    /// </remarks>
    [RelayCommand]
    private async Task ToggleOptionalLayers()
    {
        if (_dialogs is null || _editRules is null) return;

        if (!OptionalLayers)
        {
            // Nothing to write. The column is shown by ShowChanceColumn, which the pane holds for
            // as long as it is open — see its own note on why that is a pane state and not a field.
            _chanceColumnRequested = true;
            OnPropertyChanged(nameof(ShowChanceColumn));
            return;
        }

        var ok = await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,
            "Turn off optional layers?",
            "Every layer of this recipe will always appear again, and the chances you have set are "
            + "discarded.", "Turn off"));
        if (!ok) return;

        _chanceColumnRequested = false;
        await _editRules(AbsentChance.ClearAll, "change optional layers");
    }

    /// <summary>
    /// The pane has been asked to show the chance column even though no chance is set yet.
    /// </summary>
    /// <remarks>
    /// This is PANE state, not manifest state, and deliberately so. Deriving the toggle from the
    /// data means "on with nothing set" has no representation on disk — which is correct, because
    /// it describes nothing about the recipe — but a user who has just clicked the toggle needs the
    /// column to appear before they can type the first number into it. So the pane remembers the
    /// ask for as long as it is open, and the data remembers everything that matters.
    /// </remarks>
    private bool _chanceColumnRequested;

    /// <summary>Whether the table draws its chance column.</summary>
    public bool ShowChanceColumn => OptionalLayers || _chanceColumnRequested;

    /// <summary>
    /// Commits one layer's chance and saves.
    /// </summary>
    /// <param name="row">The row being edited.</param>
    /// <returns>True when the recipe changed and was saved.</returns>
    /// <remarks>
    /// Called when the field is DONE being edited — lost focus, or Enter — rather than on every
    /// value change. A save rewrites every PNG in the book, so a stepper spun from 0 to 85 would
    /// otherwise be eighty-five of them.
    /// </remarks>
    public async Task<bool> CommitAbsentAsync(LayerRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_editRules is null || !CanEditChances) return false;

        double percent = Math.Clamp(row.AbsentPercent, 0, 100);
        if (percent == _recipe.Manifest.AbsentPercentOf(row.Id)) return false;   // nothing to write

        var book = await _editRules(m => AbsentChance.Set(m, row.Id, percent), "change a layer's chance");
        return book is not null;
    }

    /// <summary>
    /// Whether rules can be authored here. The same gate as reordering, and for the same reason:
    /// rules are STRUCTURE — what a recipe permits — not pixels. The pencil's deliberate exemption
    /// from the edit lock is about looking at a layer, which this is not.
    /// </summary>
    public bool CanEditRules => _editRules is not null && _dialogs is not null && CanReorder;

    partial void OnCanReorderChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditRules));
        OnPropertyChanged(nameof(CanEditChances));
        OnPropertyChanged(nameof(ShowChanceColumn));
        ToggleOptionalLayersCommand.NotifyCanExecuteChanged();
        AddRuleCommand.NotifyCanExecuteChanged();
        EditRuleCommand.NotifyCanExecuteChanged();
        DeleteRuleCommand.NotifyCanExecuteChanged();
        ChangeSizeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ChangeSizeTip));
    }

    /// <summary>Finds the row in authored order; filtering and sorting only affect display.</summary>
    private int IndexOfRule(RuleRow row)
    {
        for (int i = 0; i < _allRules.Count; i++)
            if (ReferenceEquals(_allRules[i], row)) return i;
        return -1;
    }

    private static int IndexOfAuthoredRule(RecipeManifest manifest, IncompatibilityRule rule)
    {
        for (int i = 0; i < manifest.Rules.Count; i++)
            if (ReferenceEquals(manifest.Rules[i], rule)) return i;
        throw new InvalidOperationException("That rule changed while the dialog was open. Reopen it and try again.");
    }

    [RelayCommand(CanExecute = nameof(CanEditRules))]
    private Task AddRule() => ShowRuleDialogAsync(-1);

    [RelayCommand(CanExecute = nameof(CanEditRules))]
    private Task EditRule(RuleRow row) => IndexOfRule(row) is var index && index >= 0
        ? ShowRuleDialogAsync(index) : Task.CompletedTask;

    /// <summary>
    /// Shows the add/edit form and applies what comes back.
    ///
    /// <para>The manifest is re-read from <c>_recipe</c> INSIDE the edit rather than captured: the
    /// dialog is open for as long as the user takes, and a rule index that was right when the form
    /// opened is not necessarily right when it closes.</para>
    /// </summary>
    private async Task ShowRuleDialogAsync(int index)
    {
        if (_dialogs is null || _editRules is null) return;
        if (index < 0 && Rules.Count == 0 && _recipe.Ingredients.Count == 0) return;

        var original = index >= 0 ? _recipe.Manifest.Rules[index] : null;
        var rule = await _dialogs.ShowAsync<IncompatibilityRule>(
            new RuleDialogViewModel(_dialogs, _recipe.Manifest, _recipe.Ingredients, index));
        if (rule is null) return;   // dismissed

        await _editRules(
            m => original is not null
                ? RuleEdits.ReplaceAt(m, IndexOfAuthoredRule(m, original), rule)
                : RuleEdits.Add(m, rule),
            index >= 0 ? "edit a rule" : "add a rule");
    }

    [RelayCommand(CanExecute = nameof(CanEditRules))]
    private async Task DeleteRule(RuleRow row)
    {
        if (_dialogs is null || _editRules is null) return;
        int index = IndexOfRule(row);
        if (index < 0) return;

        var original = _recipe.Manifest.Rules[index];

        // Confirmed, because a rule is not recoverable from anything on screen once it is gone —
        // and the prompt quotes the rule so the reader can see they picked the one they meant.
        var ok = await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs, "Delete this rule?",
            $"{row.When.Ingredient} {row.When.Variant} {row.ShortText} with "
            + string.Join(" + ", row.Targets.Select(t => $"{t.Ingredient} {t.Variant}")) + ".",
            "Delete"));
        if (!ok) return;

        await _editRules(m => RuleEdits.RemoveAt(m, IndexOfAuthoredRule(m, original)), "delete a rule");
    }

    /// <summary>Re-projects this pane onto the saved graph after a reorder: the same rows, re-seated,
    /// so the row the selection points at is still the row in the table.
    ///
    /// <para>The rows and chips are re-seated synchronously — the drag and the keyboard both hold a
    /// selection and a grip focus that must land with the move, not a frame later. Only the hero,
    /// which is a whole generated asset, is awaited.</para></summary>
    private async Task RebindAsync(LoadedCookBook book)
    {
        // A reorder rewrites every PNG in the book, so the save can land seconds later — by which time
        // the user may have navigated away and the Explorer disposed this pane. Re-projecting a dead
        // pane disposed Hero a second time and built a fresh canvas-sized Bitmap nothing would ever
        // free. The reply to a request this pane made is simply no longer wanted.
        if (_disposed) return;

        _book = book;
        _recipe = book.Recipes.FirstOrDefault(r => r.Manifest.Id == _recipe.Manifest.Id) ?? _recipe;

        // Resolved once: Ordered() rebuilds a dictionary over the recipe's ingredients and re-walks
        // layerOrder on every call, and the rows and the factor chips must be projections of the SAME
        // ordered list — which is exactly the invariant the move-don't-rebuild loop below depends on.
        var ordered = Ordered();
        var order = ordered.Select(i => i.Manifest.Id).ToList();
        // Move, never rebuild. A reorder can neither drop nor duplicate an id (LayerDepth re-seats one
        // entry in a list), so every id below is already in Layers and this terminates.
        for (int target = 0; target < order.Count; target++)
        {
            int from = IndexOfRow(order[target]);
            if (from > target) Layers.Move(from, target);
        }
        // The same projection the constructor used, for the same reason: a row's number is its DEPTH,
        // which is only the row's position on a book that carries every layer it stacks.
        foreach (var row in Layers) row.Index = LayerDepth.DepthOf(_recipe.Manifest, row.Id);

        Factors = BuildFactors(ordered, _recipe.Manifest);
        OnPropertyChanged(nameof(Factors));

        // The hero genuinely changed: reordering moves which RNG draw reaches which layer, so the same
        // seed over a reordered book paints a different asset, not merely a restacked one.
        await SwapHeroAsync();
    }

    private int IndexOfRow(string id)
    {
        for (int i = 0; i < Layers.Count; i++)
            if (string.Equals(Layers[i].Id, id, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>The one asset the hero shows: this recipe, at the current reroll seed.</summary>
    private GenerateOptions HeroOptions() => new(Count: 1, Seed: RollSeed.ToString(),
        RecipeId: _recipe.Manifest.Id, EnforceUniqueDna: false);

    /// <summary>
    /// Shown when the book isn't generatable yet — a freshly-added recipe with no layers (whose detail
    /// is selected the moment it is added), or any other recipe being empty, since Generator validates
    /// the whole book. A blank canvas-sized frame rather than a crashed detail view.
    /// </summary>
    private Bitmap BlankHero()
    {
        var c = CookBookCanvas.Of(_book.Manifest, _recipe.Manifest);
        using var blank = new Image<Rgba32>(c.Width, c.Height);
        return _bridge.ToBitmap(blank);
    }

    /// <summary>The first hero, built synchronously because a constructor cannot await and the pane
    /// must have something to bind before it is shown. Every LATER hero goes through
    /// <see cref="SwapHeroAsync"/>, which does not block the UI thread.</summary>
    private Bitmap BuildHero()
    {
        try
        {
            using var asset = Generator.GenerateStreaming(_book, HeroOptions()).First();
            return _bridge.ToBitmap(asset.Image);
        }
        catch (Exception) { return BlankHero(); }
    }

    /// <summary>
    /// Replaces the hero with a freshly rolled one, generated <b>off the UI thread</b>.
    ///
    /// <para>Rolling and compositing a whole asset costs about 25 ms at 512x512 and 75 ms at
    /// 1000x1000, and it used to run synchronously — on every reorder keystroke and every Reroll
    /// click. <c>Generator.GenerateAsync</c> exists for precisely this ("it exists to keep a UI thread
    /// free"), and the await resumes on the UI thread, so the bitmap is still built there.</para>
    ///
    /// <para>The old hero stays on screen for the whole roll, so the pane never blinks to a
    /// placeholder and back. If the pane is disposed while the roll is in flight, the new image is
    /// dropped rather than assigned to a dead view.</para>
    /// </summary>
    private async Task SwapHeroAsync()
    {
        Bitmap next;
        try
        {
            using var set = await Generator.GenerateAsync(_book, HeroOptions());
            next = _disposed ? BlankHero() : _bridge.ToBitmap(set.Assets[0].Image);
        }
        catch (Exception) { next = BlankHero(); }

        if (_disposed) { next.Dispose(); return; }
        var old = Hero;
        Hero = next;
        old.Dispose();
    }

    private static RuleRow MapRule(IncompatibilityRule rule, LoadedRecipe recipe) => new(
        rule.Type == RuleType.Exclude,
        Target(rule.When.IngredientId, rule.When.VariantId, recipe),
        rule.Targets.Select(t => Target(t.IngredientId, t.VariantId, recipe)).ToList());

    /// <summary>Resolves a rule's stored IDs to the names the mockup's rule chips show. Rules
    /// reference ids because that is what survives a rename in the archive; a chip that prints the
    /// id is only correct for books whose ids happen to equal their names, which is true of the
    /// hand-authored test fixtures and not of real art. Falls back to the id when the reference
    /// dangles, since a rule pointing at a deleted layer should still be visible rather than blank —
    /// that is exactly the state the user needs to see in order to fix it.</summary>
    private static RuleTargetRow Target(string ingredientId, string variantId, LoadedRecipe recipe)
    {
        var ing = recipe.Ingredients.FirstOrDefault(i => i.Manifest.Id == ingredientId);
        var variant = ing?.Manifest.Variants.FirstOrDefault(v => v.Id == variantId);
        // The ingredient caption is uppercased here: the mockup's .rcl carries text-transform,
        // and Avalonia has none. The variant keeps its own casing - .rcv does not transform.
        return new RuleTargetRow(
            (ing?.Manifest.Name ?? ingredientId).ToUpperInvariant(),
            variant?.Name ?? variantId);
    }

    [RelayCommand]
    private async Task Reroll()
    {
        RollSeed++;

        // One of the five faces it is NOT showing, uniformly: draw 1..5, then step over the current
        // face. Random.Shared rather than the engine's SplitMix64 - a decoration must never touch
        // the RNG stream that decides assets, and nothing here needs to be reproducible.
        // The face count is the converter's, which is the thing that owns the six glyphs.
        int pick = Random.Shared.Next(1, DieFaceConverter.Faces);
        DieFace = pick >= DieFace ? pick + 1 : pick;

        await SwapHeroAsync();
    }

    [RelayCommand] private void OpenIngredient(string id) => _openIngredient(id);

    /// <summary>Opens a viewer on a layer, by ingredient id; set by the Explorer that owns the book.
    /// Null leaves <see cref="PopOutLayerAtCommand"/> doing nothing.</summary>
    public Action<string>? PopOutLayer { get; set; }

    /// <summary>Opens a viewer on a layer without opening the layer's page. This is what Ctrl+click
    /// and middle-click on a layer row, and the row's context menu, ask for.</summary>
    /// <param name="id">The ingredient id.</param>
    [RelayCommand] private void PopOutLayerAt(string? id) { if (id is not null) PopOutLayer?.Invoke(id); }

    /// <summary>Opens the roll the hero shows in a viewer window (given its seed). Set by the Explorer;
    /// null leaves <see cref="PopOutRollCommand"/> disabled.</summary>
    public Action<int>? PopOutRollAction
    {
        get => _popOutRoll;
        set { _popOutRoll = value; PopOutRollCommand.NotifyCanExecuteChanged(); }
    }
    private Action<int>? _popOutRoll;

    private bool CanPopOutRoll() => _popOutRoll is not null && !_disposed;

    /// <summary>The hero's third button: the same roll, in its own viewer window.</summary>
    [RelayCommand(CanExecute = nameof(CanPopOutRoll))]
    private void PopOutRoll() { if (CanPopOutRoll()) _popOutRoll!(RollSeed); }

    private readonly Action<int>? _rise;

    /// <summary>Whether the Rise button can act: the Explorer offered a way to open the page.</summary>
    public bool CanRise => _rise is not null && !_disposed;

    /// <summary>Opens the Rise page on the roll the hero is showing (the same seed, so the picture
    /// that rises is the picture on screen). Read from <see cref="RollSeed"/> at the moment of the
    /// press, so a reroll is followed.</summary>
    [RelayCommand(CanExecute = nameof(CanRise))]
    private void Rise()
    {
        if (!CanRise) return;
        _rise!(RollSeed);
    }

    /// <summary>Opens the rename card for this item. Set by the Explorer; null leaves
    /// <see cref="EditNameCommand"/> doing nothing.</summary>
    public Action? EditNameAction { get; set; }

    /// <summary>The title's click: rename this item, as the CookBook card's title edits the book.</summary>
    [RelayCommand]
    private void EditName() => EditNameAction?.Invoke();

    /// <summary>Frees the sample-roll bitmap. Idempotent, and it latches: a reorder's save can land
    /// after the Explorer has navigated away and disposed this pane, and the reply must not
    /// resurrect it.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hero.Dispose();
        foreach (var row in Layers) row.Thumbnail?.Dispose();
    }

    /// <summary>Set once this pane has been navigated away from and freed. Checked by
    /// <see cref="RebindAsync"/> before it re-projects, and by <see cref="SwapHeroAsync"/> on BOTH
    /// sides of its await — a hero roll started while the pane was alive can finish after it is
    /// gone.</summary>
    private bool _disposed;
}
