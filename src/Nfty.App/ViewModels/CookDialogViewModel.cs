using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Services;
using Nfty.Core;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Stats;
using Nfty.Model;

namespace Nfty.App.ViewModels;

/// <summary>Runs the real generate+write pipeline for a borrowed <see cref="LoadedCookBook"/>.
/// The book is owned by the caller — never disposed here; only the <see cref="GeneratedSet"/>
/// this run produces is disposed once written.</summary>
public partial class CookDialogViewModel : ViewModelBase, IUnsavedWork, ICancellableDialog
{
    /// <inheritdoc />
    public bool HasUnsavedWork => false;
    /// <inheritdoc />
    public bool IsBusy => IsRunning || _cts is not null;
    /// <inheritdoc />
    public Task<bool> ConfirmLeaveAsync() => Task.FromResult(!IsBusy);

    private readonly LoadedCookBook _book;
    private string? _sourcePath;
    private readonly IFilePickerService _picker;
    private readonly IFolderRevealer _revealer;
    private readonly IDialogService _dialogs;
    private CancellationTokenSource? _cts;

    /// <inheritdoc />
    public async Task CancelAndWaitAsync()
    {
        var run = CookCommand.ExecutionTask;
        _cts?.Cancel();
        if (run is not null) await run;
    }

    private string? _outDir;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CookCommand))] [NotifyPropertyChangedFor(nameof(ResultingTotalText))] private int _count = 50;
    [ObservableProperty] private string _seed = NewSeed();

    /// <summary>The face the seed's die shows: only the confirmation a reroll gives, never part of the seed.</summary>
    [ObservableProperty] private int _seedDieFace = 4;

    private static string NewSeed() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>Replaces the seed with a fresh random one. Typing one stays the other way in.</summary>
    [RelayCommand]
    private void RerollSeed()
    {
        Seed = NewSeed();
        // A face it is NOT showing, as the recipe card's die does: a repeat face reads as a button that
        // did nothing. Random.Shared, never the engine's RNG - a decoration.
        int pick = Random.Shared.Next(1, Converters.DieFaceConverter.Faces);
        SeedDieFace = pick >= SeedDieFace ? pick + 1 : pick;
    }
    [ObservableProperty] private bool _pack;

    /// <summary>Choose a parent folder and cook into its CookBook-named child instead of directly
    /// into the selected folder. Off by default; an existing readable Set child is extended.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NamedFolderHint))] private bool _nameFolderAfterCookBook;

    /// <summary>The portable, lowercase, hyphenated child folder name derived from this CookBook.</summary>
    public string OutputFolderName => CookOutputDirectory.Slug(_book.Manifest.Name);

    /// <summary>Explains parent selection and extension without adding a changing layout row.</summary>
    public string NamedFolderHint => $"Create a new '{(NameFolderAfterCookBook ? OutputFolderName : "items")}' child in the chosen parent. Select a working Set to extend into a separate copy.";

    /// <summary>Accept every roll instead of requiring each asset to have distinct DNA.</summary>
    /// <remarks>
    /// The engine has always supported this and the CLI has always exposed it as <c>--unlimited</c>;
    /// this dialog built <c>new GenerateOptions(Count, Seed)</c> and took the default, so a person
    /// using only the app could not mint a collection larger than its unique space. They met
    /// "allows exactly 33 unique DNA, but 500 were requested" and had no way past it except asking
    /// for fewer.
    ///
    /// <para>That is a real way to mint: identity is the token id, as ERC-721 defines it, and the
    /// weights still decide how common each variant is — a rare variant is rare, and a layer with a
    /// low appearance chance is rarer still. Duplicates are the point, not a defect.</para>
    /// </remarks>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UniqueHint))] private bool _unlimited;

    /// <summary>What the switch means, in the words a person minting would use.</summary>
    public string UniqueHint => Unlimited
        ? "Repeated DNA allowed; rules and retries still apply."
        : "Unique DNA only; stops if the retry budget runs out.";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CookCommand))] [NotifyCanExecuteChangedFor(nameof(CancelCommand))] [NotifyCanExecuteChangedFor(nameof(CloseCommand))] [NotifyPropertyChangedFor(nameof(ShowForm))] [NotifyPropertyChangedFor(nameof(FootHint))] private bool _isRunning;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _phaseText = "";
    // BOTH commands, not just Reveal. A CanExecute predicate is only re-read when something tells the
    // command to re-read it, and a button's IsEnabled follows CanExecuteChanged and nothing else - so
    // Open Set was laid out, styled, correct in its predicate and PERMANENTLY DISABLED in the running
    // app, while a test calling OpenSetCommand.CanExecute(null) evaluated the predicate directly and
    // passed. Driving is what found it; see CookDialogGestureTests, which asks the BUTTON.
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RevealCommand))] [NotifyCanExecuteChangedFor(nameof(OpenSetCommand))] [NotifyPropertyChangedFor(nameof(ShowForm))] [NotifyPropertyChangedFor(nameof(FootHint))] [NotifyPropertyChangedFor(nameof(ProvenanceShown))] private bool _isDone;

    /// <summary>What the run produced, as a sentence — the counts alone.</summary>
    /// <remarks>
    /// Split from <see cref="OutputPath"/> deliberately. The two used to be one string
    /// ("20 assets → C:\long\path"), which wrapped mid-path across three lines of prose and
    /// could not be clicked: a path is a THING the user wants to go to, not a clause in a sentence
    /// about it. Separated, the sentence can wrap and the path gets a control of its own.
    /// </remarks>
    [ObservableProperty] private string _resultText = "";

    /// <summary>The folder the Set was written to, shown as its own control and openable.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OutputLeaf))] [NotifyPropertyChangedFor(nameof(OutputParent))] private string _outputPath = "";

    /// <summary>The folder's own name — the part a reader is actually looking for.</summary>
    /// <remarks>
    /// A path is read from the END: which folder, then where it sits. Trimming a long path with a
    /// trailing ellipsis keeps the useless half (the drive and the user's home) and eats the half
    /// that identifies it. So the leaf is stated in full and the parent is what gets trimmed.
    /// </remarks>
    public string OutputLeaf => string.IsNullOrEmpty(OutputPath)
        ? ""
        : Path.GetFileName(OutputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
          is { Length: > 0 } leaf ? leaf : OutputPath;

    /// <summary>Where that folder sits. Trimmed when it is long; the tooltip carries all of it.</summary>
    public string OutputParent => string.IsNullOrEmpty(OutputPath)
        ? ""
        : Path.GetDirectoryName(OutputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? "";

    /// <summary>True once the chosen folder turns out to already hold a Set, so this cook is adding
    /// to it rather than starting one. Set during the run, because it depends on the folder the user
    /// picks - which is also why the dialog cannot say so up front.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ResultingTotalText))] [NotifyPropertyChangedFor(nameof(RecipeChoiceEnabled))] private bool _isExtending;

    /// <summary>How many assets the folder's Set already held when this cook found it. Zero until a
    /// folder has been read.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ResultingTotalText))] private int _existingCount;

    /// <summary>What the Set will hold once an extend finishes: <c>→ 62 total</c>, invariant and
    /// thousands-separated. Empty on a fresh cook - the view reserves the room and draws no ink, so
    /// finding out the folder holds a Set moves nothing. Count keeps meaning "how many more".</summary>
    public string ResultingTotalText => IsExtending
        ? $"→ {((long)ExistingCount + Math.Max(0, Count)).ToString("N0", CultureInfo.InvariantCulture)} total"
        : "";

    /// <summary>The recipes this cook may be limited to: any (by weight), then each recipe in the
    /// book's own order. A shelved recipe (weight 0) is listed and labeled, since <c>--recipe</c>
    /// cooks it too.</summary>
    public IReadOnlyList<RecipeChoice> RecipeChoices { get; }

    /// <summary>The chosen recipe; the first entry (any recipe, by weight) unless the person picks.</summary>
    [ObservableProperty] private RecipeChoice _selectedRecipe;

    /// <summary>Said in the running line when a recipe was chosen and the folder turned out to hold a
    /// Set: the choice is picked before the folder, so this is where the person learns it was not used.</summary>
    internal const string RecipeSetAsideText = "Extending — the Set's own recipe mix is used; your recipe choice was set aside.";

    /// <summary>Whether the recipe choice can be changed. Off while extending: restricting would
    /// silently change a Set's mix part-way through the collection.</summary>
    public bool RecipeChoiceEnabled => !IsExtending;

    /// <summary>The reason the recipe choice is off, drawn beside it while extending.</summary>
    public const string RecipeLockedReason = "An extend continues the Set's own mix.";

    /// <summary>Also write a 3D model of every asset into <c>models/</c>.</summary>
    /// <remarks>Disabled for a 2D-only book, but a disabled box is a label: <see cref="Cook"/>
    /// checks <see cref="BookIsTwoDOnly"/> again before it builds a modeler.</remarks>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowModelOptionsSection))] [NotifyPropertyChangedFor(nameof(ShowModelOptionsToggle))] [NotifyPropertyChangedFor(nameof(ModelsNoteShown))] private bool _includeModels;

    /// <summary>Whether the three model choices are showing. Starts closed: the defaults are what
    /// nearly everyone wants, and the choices are session-only (not persisted).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowModelOptionsSection))] [NotifyPropertyChangedFor(nameof(ModelsNoteShown))] private bool _showModelOptions;

    /// <summary>Opens or closes the model choices.</summary>
    [RelayCommand] private void ToggleModelOptions() => ShowModelOptions = !ShowModelOptions;

    /// <summary>The file format for the models.</summary>
    [ObservableProperty] private ModelFormat _modelFormat = ModelFormat.Glb;

    /// <summary>Which point of each model sits at its origin.</summary>
    [ObservableProperty] private Pivot _modelPivot = Pivot.BottomCenter;

    /// <summary>World units per voxel.</summary>
    [ObservableProperty] private double _voxelSize = 1;

    /// <summary>The smallest voxel size: <see cref="Nfty.Core.Publish.ModelVoxelSize.Min"/>, as the spinner takes it.</summary>
    public decimal VoxelSizeMin => (decimal)Nfty.Core.Publish.ModelVoxelSize.Min;

    /// <summary>The largest voxel size: <see cref="Nfty.Core.Publish.ModelVoxelSize.Max"/>, as the spinner takes it.</summary>
    public decimal VoxelSizeMax => (decimal)Nfty.Core.Publish.ModelVoxelSize.Max;

    /// <summary>Every format, with the words the picker shows.</summary>
    public IReadOnlyList<ModelFormatChoice> FormatChoices { get; } =
    [
        new ModelFormatChoice(ModelFormat.Glb, "GLB"),
        new ModelFormatChoice(ModelFormat.GltfWithBin, "glTF + bin"),
        new ModelFormatChoice(ModelFormat.GltfEmbedded, "glTF embedded"),
    ];

    /// <summary>Every pivot, with the words the picker shows.</summary>
    public IReadOnlyList<ModelPivotChoice> PivotChoices { get; } =
    [
        new ModelPivotChoice(Pivot.BottomCenter, "Bottom center"),
        new ModelPivotChoice(Pivot.Center, "Center"),
        new ModelPivotChoice(Pivot.MinCorner, "Min corner"),
    ];

    /// <summary>True when some variant has a partly transparent pixel, so no model can be made.
    /// False until the scan lands (<see cref="ScanLanded"/>): the scan reads every pixel of every
    /// variant, which is not work for the thread that is building the card. Computed once: the book
    /// is borrowed and not edited while this card is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowModelOptionsSection))]
    [NotifyPropertyChangedFor(nameof(ShowModelOptionsToggle))]
    [NotifyPropertyChangedFor(nameof(ModelsNoteShown))]
    private bool _bookIsTwoDOnly;

    /// <summary>Why the box is off, or what it does. Reserved before the scan lands and not inked
    /// (<see cref="ModelsNoteShown"/>), so the row never moves when the answer arrives.</summary>
    [ObservableProperty] private string _modelsNote = "Writes a model of every asset into models/.";

    /// <summary>True once the partial-alpha scan has answered. Cook stays disabled until then,
    /// because whether a model can be made depends on it.</summary>
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(CookCommand))] [NotifyPropertyChangedFor(nameof(ModelsNoteShown))] private bool _scanLanded;

    /// <summary>Whether the models note is inked: after the scan, while model fields do not occupy
    /// its reserved detail region. The checkbox tooltip retains the note while fields are open.</summary>
    public bool ModelsNoteShown => ScanLanded && !ShowModelOptionsSection;

    /// <summary>The scan, from construction to its answer being applied. Never faults: a scan that
    /// throws lands as "no partial alpha" and the modeler refuses a bad book itself, with a message.</summary>
    internal Task ScanTask { get; }

    /// <summary>Set when a run extends a Set cooked from a different book than this one, in the
    /// words <see cref="SetProvenance.Warning"/> gives the CLI. A warning, never a refusal.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ProvenanceShown))] [NotifyPropertyChangedFor(nameof(ProvenanceHeadline))] private string _provenanceWarning = "";

    /// <summary>The first line of the warning, verbatim: what the card has room for. The whole text,
    /// hashes and advice, is the tooltip and the CLI's stderr; a card that printed all nine lines grew
    /// past the form it shares a cell with.</summary>
    public string ProvenanceHeadline => ProvenanceWarning.Split((char)10)[0].TrimEnd();

    /// <summary>Whether the provenance line is inked: only in the done state, and only when there
    /// is something to say. The line is reserved either way.</summary>
    public bool ProvenanceShown => IsDone && ProvenanceWarning.Length > 0;

    /// <summary>Whether the model fields occupy the fixed model-detail region.</summary>
    public bool ShowModelOptionsSection => IncludeModels && ShowModelOptions && !BookIsTwoDOnly;

    /// <summary>Whether the disclosure toggle is on show.</summary>
    public bool ShowModelOptionsToggle => IncludeModels && !BookIsTwoDOnly;

    /// <summary>Creates the cook dialog.</summary>
    /// <param name="book">The book to generate from.</param>
    /// <param name="picker">Chooses the output folder.</param>
    /// <param name="revealer">Opens the output folder when the run finishes.</param>
    /// <param name="dialogs">The dialog layer to close through.</param>
    /// <param name="threads">The thread count to run with, read at the start of each operation;
    /// null runs at the default.</param>
    /// <param name="scan">Counts the book's partial-alpha variants; null scans with <see cref="VoxelReport"/>.
    /// A seam so a test can prove the constructor does not run it.</param>
    /// <param name="sourcePath">The saved current CookBook shown by the Explorer. An unsaved book must be saved before it can issue pinned items.</param>
    public CookDialogViewModel(LoadedCookBook book, IFilePickerService picker, IFolderRevealer revealer, IDialogService dialogs,
        IParallelismSetting? threads = null, Func<LoadedCookBook, Parallelism, int>? scan = null, string? sourcePath = null)
    {
        _book = book; _picker = picker; _revealer = revealer; _dialogs = dialogs; _threads = threads;
        _scan = scan; _sourcePath = sourcePath;
        RecipeChoices = BuildRecipeChoices(book);
        _selectedRecipe = RecipeChoices[0];
        ScanTask = ScanAsync();
    }

    private readonly IParallelismSetting? _threads;
    private readonly Func<LoadedCookBook, Parallelism, int>? _scan;

    private Parallelism Threads => _threads?.Current ?? Parallelism.Default;

    /// <summary>
    /// Counts the partial-alpha variants OFF the calling thread and applies the answer back on it.
    /// The cache answers first when the Explorer has already looked at these very images, and then
    /// nothing is scanned at all.
    /// </summary>
    private async Task ScanAsync()
    {
        int partial = 0;
        try
        {
            var par = Threads;
            var book = _book;
            var scan = _scan;
            // Not awaited with ConfigureAwait(false): the answer is applied on the context that
            // built the card, which is the one the bindings read on.
            partial = await Task.Run(() =>
                scan is not null ? scan(book, par)
                : PartialAlphaCache.TryCountPartialVariants(book, out var known) ? known
                : VoxelReport.Scan(book, par).Count(v => !v.IsClean));
        }
        catch (Exception)
        {
            // Lands as clean; SetModeler refuses a book with partial alpha by name when Cook builds one.
            partial = 0;
        }
        BookIsTwoDOnly = partial > 0;
        ModelsNote = BookIsTwoDOnly
            ? $"This book is 2D only — {partial} {(partial == 1 ? "variant has" : "variants have")} partly transparent pixels. "
              + "Open a layer in Rise and use Make voxel-ready."
            : "Writes a model of every asset into models/.";
        ScanLanded = true;
    }

    private static List<RecipeChoice> BuildRecipeChoices(LoadedCookBook book)
    {
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        if (book.Manifest.RecipeOrder is { } order)
            for (int i = 0; i < order.Count; i++) rank.TryAdd(order[i], i);

        var choices = new List<RecipeChoice> { new(null, "Any recipe (by weight)") };
        choices.AddRange(book.Recipes
            .Select((r, i) => (r, i))
            .OrderBy(t => rank.TryGetValue(t.r.Manifest.Id, out int k) ? k : int.MaxValue)
            .ThenBy(t => t.i)
            .Select(t =>
            {
                bool shelved = !book.Manifest.RecipeWeights.TryGetValue(t.r.Manifest.Id, out double w) || w <= 0;
                return new RecipeChoice(t.r.Manifest.Id, shelved ? $"{t.r.Manifest.Name} (shelved)" : t.r.Manifest.Name);
            }));
        return choices;
    }

    /// <summary>Whether the options form is showing rather than the progress view.</summary>
    public bool ShowForm => !IsRunning && !IsDone;

    /// <summary>The footer's left-hand hint, which is a different sentence in each of the three
    /// states this one card passes through.</summary>
    public string FootHint => IsRunning
        ? "Cancel to stop this cook."
        : IsDone ? "Browse and export the Set." : "Same inputs, same Set.";

    private bool CanCook() => ScanLanded && !IsRunning && Count > 0;

    [RelayCommand(CanExecute = nameof(CanCook))]
    private async Task Cook()
    {
        if (_cts is not null || IsRunning) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        CloseCommand.NotifyCanExecuteChanged();

        try
        {
            // Retain the accepted operation through scan and picker awaits. A dismissal can request
            // cancellation here too; a later picker answer must not start a new write.
            await ScanTask;
            cts.Token.ThrowIfCancellationRequested();
            var bookPath = _sourcePath;
            if (bookPath is null)
            {
                bookPath = await _picker.SaveFileAsync("Save a new source CookBook before cooking", ".cbk");
                if (bookPath is null) return;
                // Never replace a file from a save-before-cook prompt. Pin what actually reached disk.
                string temp = AtomicFile.TempBeside(bookPath);
                try
                {
                    await Task.Run(() => CookBookArchive.WriteForNativeItems(temp, _book), cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    File.Move(temp, bookPath);
                }
                finally { File.Delete(temp); }
                _sourcePath = bookPath;
            }
            string child = NameFolderAfterCookBook ? OutputFolderName : "items";
            var selected = await _picker.PickFolderAsync($"Create '{child}' in a parent folder, or choose a Set to extend");
            if (selected is null) return;
            cts.Token.ThrowIfCancellationRequested();

            // The folder picker can return a link, as can a Set's manifest. Inspect the
            // route before reading any header or displaying a confirmation based on it.
            SetLayout.NoLinks(selected);
            var selectedHeader = SetLayout.ManifestPath(selected);
            SetLayout.NoLinks(selectedHeader);
            string? previous = File.Exists(selectedHeader) ? selected : null;
            var dir = Path.Combine(selected,child);
            var options = new GenerateOptions(Count,Seed,RecipeId:SelectedRecipe.Id,EnforceUniqueDna:!Unlimited,Parallelism:Threads);
            IsExtending = previous is not null;
            bool recipeSetAside = false;
            ExistingCount = 0;
            ProvenanceWarning = "";
            if (previous is not null)
            {
                // Use the same source-bound policy as the original run. Core verifies the complete
                // parent again and refuses mismatches before publishing the new destination.
                var manifest = NativeSetContract.Read(SetLayout.ManifestPath(previous), nativeItems:true);
                var run = manifest.Lineage?.Runs[0] ?? throw new InvalidDataException("This Set has no verified run lineage.");
                if (IncludeModels && manifest.Models is null)
                    throw new InvalidOperationException("This Set was cooked without models. Extending it cannot add models. Start a new Set to include 3D models.");
                ExistingCount = manifest.Count;
                recipeSetAside = options.RecipeId is not null
                    && !string.Equals(options.RecipeId, run.Policy.ForcedRecipeId, StringComparison.Ordinal);
                options = options with { RecipeId=run.Policy.ForcedRecipeId, EnforceUniqueDna=manifest.UniqueDna==true,
                    MaxRerollsPerAsset=run.MaxRerollsPerAsset };
                string leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(previous)) + "-extended";
                var parent = await _picker.PickFolderAsync($"Choose a parent for '{leaf}'. The original Set stays unchanged.");
                if (parent is null) return;
                dir = Path.Combine(parent,leaf);
                if (!await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,"Extend into a new Set?",
                    $"Keep {previous} unchanged and write the extended collection to {dir}.","Extend"))) return;
            }

            var packPath = dir + ".set";
            // Classify a real link before the ordinary collision message. Core still
            // checks the destination again at the write boundary; this check is not approval.
            SetLayout.NoLinks(dir);
            if (Pack) SetLayout.NoLinks(packPath);
            string? occupied = Path.Exists(dir) ? dir : Pack && Path.Exists(packPath) ? packPath : null;
            if (occupied is not null)
                throw new IOException($"The new destination '{Path.GetFileName(occupied)}' already exists. Choose another parent. Nothing was changed.");
            IsRunning = true; IsDone = false; Progress = 0;
            PhaseText = IsExtending
                ? $"Extending {ExistingCount} assets into a new Set." + (recipeSetAside ? " " + RecipeSetAsideText : "")
                : "Cooking Set.";
            var modelOptions = IncludeModels && !BookIsTwoDOnly ? new RiseOptions {
                VoxelSize=(float)VoxelSize, Pivot=ModelPivot, Format=ModelFormat
            } : null;
            IAssetModeler? BuildModels(LoadedCookBook held, SetModels? recorded)
            {
                if (_book.SourceSha256 is {} expected && held.SourceSha256 != expected)
                    throw new IOException("The source CookBook changed since it was opened. Reopen it before cooking.");
                var choice = recorded is not null ? ModelTokens.OptionsOf(recorded) : previous is null ? modelOptions : null;
                return choice is null ? null : new SetModeler(held,choice);
            }
            var progress = new Progress<WriteProgress>(p => { if (ReferenceEquals(_cts,cts) && IsRunning) Progress=p.Fraction; });
            var written = previous is null
                ? await SetWriter.CookCurrentAsync(bookPath,options,dir,modelerFactory:BuildModels,progress:progress,ct:cts.Token)
                : await SetWriter.ExtendCurrentAsync(bookPath,previous,dir,options,modelerFactory:BuildModels,progress:progress,ct:cts.Token);

            _outDir = dir;
            OutputPath = dir;
            int made=written.Count-ExistingCount;
            string noun=made==1 ? "asset" : "assets";
            ResultText = IsExtending ? $"Added +{made} {noun} - {written.Count} total in the new collection." : $"Cooked {made} {noun}.";
            if (written.Models is {} savedModels)
            {
                int skipped = (savedModels.Skipped ?? []).Count(n=>n>ExistingCount);
                ResultText += $" · {made-skipped} models" + (skipped>0 ? $" · {skipped} skipped" : "");
            }
            if (Pack)
            {
                try { await SetWriter.PackCurrentAsync(dir,packPath,cts.Token); }
                catch(Exception ex) { await _dialogs.ShowErrorAsync("Set was cooked; packing did not finish",ErrorText.For(ex)); }
            }
            IsDone = true;
        }
        catch (OperationCanceledException) { PhaseText = "Canceled"; }
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Cook failed", ErrorText.For(ex));
        }
        finally
        {

            IsRunning = false;
            if (ReferenceEquals(_cts, cts)) _cts = null;
            CloseCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))] private void Cancel() => _cts?.Cancel();
    private bool CanCancel() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanReveal))] private void Reveal() { if (_outDir is not null) _revealer.Reveal(_outDir); }
    private bool CanReveal() => IsDone;

    /// <summary>Closes the dialog and hands the caller the folder the Set was written to.</summary>
    /// <remarks>
    /// <para>THIS IS THE ONLY WAY TO REACH THE EXPORT DIALOG FROM A BOOK YOU JUST COOKED. Export -
    /// pick the art, either metadata set, the source .cbk, and whether to seal - lives on the Set
    /// browser, because it is an operation on a cooked Set and there is nothing to plan before one
    /// exists. But cooking left you on the Explorer with a path on a card, so the only route to it
    /// was to go back to Landing and re-open by hand the folder the app had just written. Everything
    /// worked and the feature was unreachable in the flow that produces its input.</para>
    ///
    /// <para>The result is the PATH rather than a loaded Set: reading it is the caller's business,
    /// and a Set opened here would have to be disposed by whoever failed to navigate. Packing writes
    /// a <c>.set</c> INSIDE the folder rather than instead of it, so the folder is a readable Set
    /// either way and the answer does not depend on that checkbox.</para>
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanReveal))] private void OpenSet() => _dialogs.Close(this, _outDir);

    [RelayCommand(CanExecute = nameof(CanClose))] private void Close() { if (CanClose()) _dialogs.Close(this, null); }
    private bool CanClose() => !IsBusy;
}

/// <summary>One entry of the recipe picker.</summary>
/// <param name="Id">The recipe id the cook is limited to, or null for any recipe by weight.</param>
/// <param name="Label">What the picker shows.</param>
public sealed record RecipeChoice(string? Id, string Label);

/// <summary>One entry of the model format picker.</summary>
/// <param name="Value">What the choice sets.</param>
/// <param name="Label">What the picker shows.</param>
public sealed record ModelFormatChoice(ModelFormat Value, string Label);

/// <summary>One entry of the model pivot picker.</summary>
/// <param name="Value">What the choice sets.</param>
/// <param name="Label">What the picker shows.</param>
public sealed record ModelPivotChoice(Pivot Value, string Label);
