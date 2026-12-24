using System.Globalization;
using System.Text.Json;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Services;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Publish;
using Nfty.Core.Stats;

namespace Nfty.App.ViewModels;

internal sealed record ItemField(string[] Keys, MetadataValue Value)
{
    public override string ToString() => string.Join(" › ", Keys);
    public string Text => Value is MetadataValue.Text t ? t.Value : JsonSerializer.Serialize(Value, Json.Options);
    public string Kind => Value switch
    {
        MetadataValue.Text => "Text", MetadataValue.Integer => "Integer", MetadataValue.Number => "Decimal",
        MetadataValue.Boolean => "Boolean", _ => "List"
    };

    internal static IEnumerable<ItemField> Fields(IReadOnlyDictionary<string, MetadataValue>? map, params string[] prefix)
    {
        if (map is null) yield break;
        foreach (var (key,value) in map.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (value is MetadataValue.Object obj)
            {
                foreach (var child in Fields(obj.Fields, [..prefix,key])) yield return child;
            }
            else yield return new([..prefix,key], value);
    }

    internal ItemMetadataBlock Replace(ItemMetadataBlock block, string text)
    {
        MetadataValue replacement = Value is MetadataValue.Text ? new MetadataValue.Text(text) :
            JsonSerializer.Deserialize<MetadataValue>(text, Json.Options) ?? throw new InvalidDataException("Enter a component value.");
        IReadOnlyDictionary<string, MetadataValue> Change(IReadOnlyDictionary<string, MetadataValue> fields, int i)
        {
            var result = fields.ToDictionary(StringComparer.Ordinal);
            result[Keys[i]] = i == Keys.Length-1 ? replacement :
                new MetadataValue.Object(Change(((MetadataValue.Object)fields[Keys[i]]).Fields,i+1));
            return result;
        }
        return block with { Values = Change(block.Values!,0) };
    }
}

internal sealed record ItemChoice(string? Id)
{
    public override string ToString() => Id ?? "Omit this layer";
}

internal sealed partial class LayerChoice : ViewModelBase
{
    public string Id { get; }
    public ItemChoice[] Options { get; }
    public bool Color { get; }
    [ObservableProperty] private ItemChoice _selected;
    [ObservableProperty] private string _hue = "";
    [ObservableProperty] private string _saturation = "";

    internal LayerChoice(LoadedRecipe recipe, string id)
    {
        Id = id;
        var layer = recipe.Ingredient(id).Manifest;
        Color = layer.Kind != LayerKind.Custom;
        var choices = layer.Variants.Where(v => v.Weight > 0).Select(v => new ItemChoice(v.Id)).ToList();
        if (recipe.Manifest.AbsentPercentOf(id) > 0) choices.Insert(0,new(null));
        Options = choices.ToArray();
        _selected = Options.FirstOrDefault() ?? new(null);
    }

    internal ExactLayerSelection Row() => new(Id, Selected.Id)
    {
        ExactH = Number(Hue), ExactS = Number(Saturation)
    };
    private double? Number(string text) => Selected.Id is null || string.IsNullOrWhiteSpace(text)
        ? null : double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
}

internal sealed partial class ItemMetadataDialogViewModel : ViewModelBase, IDisposable, IDialogDismissal
{
    private readonly IDialogService _dialogs;
    private readonly IFilePickerService _picker;
    private readonly IImageBridge _bridge;
    private readonly string _path;
    private bool _closedOrDisposed;
    private bool _disposed;
    private readonly ItemMetadataService? _editor;
    private readonly string? _displayName;
    private readonly string? _bookDigest;
    private readonly string? _bookSearchDirectory;
    private readonly Func<IEnumerable<string>>? _bookCandidates;
    public string Title => _displayName ?? Path.GetFileName(_path);
    public string SourceLabel => _displayName is not null && Source == _path ? _displayName + " · verified working Set" : Source;
    public bool IsBook => _editor?.Book is not null;
    public bool IsArchive => _editor is not null;
    public bool CanUndo => _editor?.CanUndo == true;
    public string[] Owners => _editor?.Owners.Edits.Select(e => e.Owner).ToArray() ?? [];
    public string[] Recipes => _editor?.Book?.Recipes.Select(r => r.Manifest.Id).ToArray() ?? [];
    [ObservableProperty] private int _page;
    [ObservableProperty] private string? _owner;
    [ObservableProperty] private string? _recipe;
    [ObservableProperty] private LayerChoice[] _layers = [];
    [ObservableProperty] private LayerChoice? _layer;
    [ObservableProperty] private string _declaration = "";
    [ObservableProperty] private ItemField[] _fields = [];
    [ObservableProperty] private ItemField? _field;
    [ObservableProperty] private string _input = "";
    [ObservableProperty] private string _status = "Local edits save directly to the selected archive.";
    [ObservableProperty] private string _odds = "";
    [ObservableProperty] private Bitmap? _art;
    [ObservableProperty] private ItemOrigin[] _trace = [];
    [ObservableProperty] private ItemOrigin? _origin;
    private ItemMetadataBlock? Block => _editor?.Owners.Edits.FirstOrDefault(e=>e.Owner==Owner)?.Block;
    public string OwnerSource => Block is null ? "Inherited · no local block" : "Local declarations";
    public string InputLabel => Field?.Kind ?? "Value";

    internal ItemMetadataDialogViewModel(string path, ItemMetadataService? editor, IDialogService dialogs,
        IFilePickerService picker, IImageBridge bridge, IPublishingSettings? publishing = null, string? displayName = null, string? bookDigest = null,
        string? bookSearchDirectory = null, Func<IEnumerable<string>>? bookCandidates = null)
    {
        _displayName=displayName; _publishing = publishing;
        _bookDigest=bookDigest; _bookSearchDirectory=bookSearchDirectory; _bookCandidates=bookCandidates;
        _dialogs=dialogs; _picker=picker; _bridge=bridge; _path=path; _editor=editor;
        Owner=Owners.FirstOrDefault();
        Recipe=Recipes.FirstOrDefault();
        if (!IsArchive) { Source=path; Page=3; Status="Private item details · inspect before exporting."; }
    }

    partial void OnRecipeChanged(string? value)
    {
        foreach (var old in Layers) old.PropertyChanged -= SelectionChanged;
        var r = value is null ? null : _editor!.Book!.Recipe(value);
        Layers = r is null ? [] : r.Manifest.LayerOrder.Select(id => new LayerChoice(r,id)).ToArray();
        foreach (var row in Layers) row.PropertyChanged += SelectionChanged;
        Layer = Layers.FirstOrDefault();
        ClearPreview();
    }

    private void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => ClearPreview();

    partial void OnForceRecipeChanged(bool value) => ClearPreview();
    partial void OnOwnerChanged(string? value) => Reload();
    private void Reload()
    {
        OnPropertyChanged(nameof(OwnerSource));
        OnPropertyChanged(nameof(CanUndo));
        Fields = ItemField.Fields(Block?.Values).ToArray();
        Field = Fields.FirstOrDefault();
        Input = Field?.Text ?? "";
        Declaration = Block is null ? "" : JsonSerializer.Serialize(Block, Json.Options);
    }
    partial void OnFieldChanged(ItemField? value)
    {
        Input=value?.Text ?? "";
        OnPropertyChanged(nameof(InputLabel));
    }

    private Task Run(string job, Func<CancellationToken,Task> action) => Run(job,(ct,_)=>action(ct));

    private async Task Run(string job, Func<CancellationToken,IProgress<ExportProgress>,Task> action)
    {
        if (_closedOrDisposed) return;
        try
        {
            await BusyViewModel.RunAsync(_dialogs,job,Title,(busy,ct)=>
            {
                var progress = new Progress<ExportProgress>(p=>
                {
                    if (!busy.IsBusy || p.Total<=0) return;
                    busy.IsIndeterminate=false;
                    busy.Progress=p.Fraction;
                    busy.PhaseText=$"{p.Phase}: {p.Done}/{p.Total}";
                });
                return Task.Run(async () =>
                {
                    await action(ct,progress);
                    return true;
                },ct);
            },cancellable:true);
            Status=job+" complete.";
        }
        catch(OperationCanceledException) { Status="Stopped."; }
        catch(Exception ex) { Status=ErrorText.For(ex); }
    }

    private async Task Edit(Func<ItemEditRequest>? changes)
    {
        bool applied=false;
        await Run(changes is null?"Undo":"Save", ct =>
        {
            if(changes is null) _editor!.Undo(ct); else _editor!.Apply(changes(),ct);
            applied=true;
            return Task.CompletedTask;
        });
        if(applied) { Reload(); ClearPreview(); InvalidateReview(); }
    }

    private ItemEditRequest ForOwner(ItemMetadataBlock? block) => new(ItemOperations.Format,[new(Owner!,block)]);
    [RelayCommand] private Task SaveField() => Edit(() => ForOwner(Field!.Replace(Block!,Input)));
    [RelayCommand] private Task SaveBlock() => Edit(() => ForOwner(JsonSerializer.Deserialize<ItemMetadataBlock>(Declaration,Json.Options)
        ?? throw new InvalidDataException("Use reset to remove the local block.")));
    [RelayCommand] private Task Undo() => Edit(null);
    [RelayCommand] private async Task Reset()
    {
        if(await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,"Reset to inherited values?",
            "Remove all local declarations from " + Owner + " and save the archive.","Reset")))
            await Edit(()=>ForOwner(null));
    }
    [RelayCommand] private async Task Batch()
    {
        if(await _picker.OpenFileAsync("Apply an edit document",".json") is not {} file) return;
        if(await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,"Apply related edits?",
            "Replace the owner blocks named in " + Path.GetFileName(file) + " and save " + Title + ".","Apply")))
            await Edit(()=>
            {
                using var input=File.OpenRead(file);
                if(input.Length>8*1024*1024) throw new InvalidDataException("Edit document exceeds 8 MiB.");
                return JsonSerializer.Deserialize<ItemEditRequest>(input,Json.Options) ?? throw new InvalidDataException("Missing edit document.");
            });
    }

    [RelayCommand] private async Task Extract(string kind)
    {
        bool part=kind=="ingredient";
        if(Recipe is null || part && Layer is null) return;
        if(await _picker.SaveFileAsync("Extract reusable "+kind,part?".igt":".rcp") is not {} file) return;
        await Run("Extract",ct=> { _editor!.Extract(Recipe,part?Layer!.Id:null,file,ct); return Task.CompletedTask; });
    }

    [RelayCommand] private async Task Import()
    {
        if(await _picker.OpenFileAsync("Import a portable part",".igt",".rcp") is not {} file || _closedOrDisposed) return;
        if (await _picker.SaveFileAsync("Save new CookBook", ".cbk") is not {} output || _closedOrDisposed) return;
        var target = Path.GetExtension(file).Equals(".igt", StringComparison.OrdinalIgnoreCase) ? Recipe : null;
        if (target is null && Path.GetExtension(file).Equals(".igt",StringComparison.OrdinalIgnoreCase))
        {
            Status="Choose the ingredient's target recipe first.";
            return;
        }

        PortableImportReview? plan=null;
        try
        {
            await Run("Review import",ct=>
            {
                plan=PortableImportReview.Open(_path,file,output,target,weight:1,ct:ct);
                return Task.CompletedTask;
            });
            if (plan is null) return;
            string text=target is null ? "Add Recipe with weight 1." : $"Add Ingredient to '{target}'.";
            string summary=$"{text} Source: {Path.GetFileName(file)}. New CookBook: {output}. Confirm the exact declarations shown.";
            string details=JsonSerializer.Serialize(new {
                schemaIds=plan.MissingSchemas, declarations=plan.Declarations, approvalDigest=plan.ApprovalDigest,
                sourceBook=_path, portableSource=file, destination=output, targetRecipe=target, weight=target is null ? (double?)1 : null
            },Json.Options);
            if (!await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,"Review portable import",summary,"Approve and import",details)) || _closedOrDisposed) return;
            await Run("Import",ct=>{ plan.Write(plan.MissingSchemas,plan.ApprovalDigest,ct); return Task.CompletedTask; });
        }
        finally { plan?.Dispose(); }
    }

    private long _previewRevision;
    private void ClearPreview()
    {
        ++_previewRevision;
        Art?.Dispose(); Art=null;
        Trace=[]; Origin=null; Odds="";
    }
    [RelayCommand] private async Task Resolve()
    {
        ClearPreview();
        if(Recipe is null) return;
        long revision = _previewRevision;
        var recipe = Recipe;
        bool force = ForceRecipe, unique = Unique;
        var rows = Layers;
        ItemOrigin[] trace=[];
        string odds="";
        GeneratedAsset? rendered=null;
        try
        {
            await Run("Preview",ct=>
            {
                var book=_editor!.Book!;
                var request=new ItemSelectionRequest(ItemOperations.Format,book.SourceSha256!,recipe,rows.Select(x=>x.Row()).ToArray());
                var result=ItemResolver.Preview(book,request,requireExactColors:false,localInspection:true,cancellation:ct,forcedRecipe:force);
                trace=result.Diagnostics.Select(d=>new ItemOrigin(d.Owner,d.Path,d.Message))
                    .Concat(result.Result?.Trace.Select(t=>new ItemOrigin(t.Owner,t.Path,
                        t.Reason+"  "+(t.Current is null?"":JsonSerializer.Serialize(t.Current,Json.Options)))) ?? []).ToArray();
                if(result.Result is null) throw new InvalidDataException(result.Diagnostics.First().Message);
                var rate = new NativeRateCalculator(PeekedCookBook.Of(book), unique, force ? recipe : null, cancellationToken:ct)
                    .Generation(request.RecipeId, request.Layers, ct);
                odds = (force ? "Forced recipe" : "Weighted book") + " · before uniqueness · " + GenerationText(rate);
                if(rows.Any(x=>x.Color && x.Selected.Id is not null &&
                    (string.IsNullOrWhiteSpace(x.Hue) || string.IsNullOrWhiteSpace(x.Saturation))))
                    odds+=" · Enter exact H and S to render.";
                else rendered=Generator.RenderSelection(book,request,ct,forcedRecipe:force);
                return Task.CompletedTask;
            });
            if (revision != _previewRevision) return;
            Trace=trace; Odds=odds;
            if(rendered is not null) Art=_bridge.ToBitmap(rendered.Image);
        }
        finally { rendered?.Dispose(); }
    }
    internal static string GenerationText(NativeGenerationRate rate, bool asOdds = false) => rate.Certainty switch
    {
        "exact" when rate.Probability is 0 => "0%",
        "exact" when rate.Probability is {} p => SelectionOdds.Describe(new(p, SpaceCertainty.Exact), asOdds),
        "atLeast" when rate.LowerBound is {} p => SelectionOdds.Describe(new(p, SpaceCertainty.AtLeast), asOdds),
        _ => "Unavailable: " + rate.Reason
    };

    [RelayCommand] private async Task LoadTicket()
    {
        if (await _picker.OpenFileAsync("Open a source-bound ticket document", ".json") is not {} file || _closedOrDisposed) return;
        ClearPreview();
        long revision = _previewRevision;
        ItemSelectionRequest? accepted = null;
        bool force = ForceRecipe;
        string? selectedRecipe = Recipe;
        await Run("Verify ticket", ct =>
        {
            var result = SelectionValidator.ReadTicketDocument(_editor!.Book!, file, forcedRecipe:force, ct:ct);
            if (result.Result is null)
            {
                var issue = result.Diagnostics.First();
                throw new InvalidDataException($"{issue.Code}: {issue.Message}");
            }
            if (force && !string.Equals(selectedRecipe,result.Result.RecipeId,StringComparison.Ordinal))
                throw new InvalidDataException("The ticket is for a different recipe. Select its recipe or turn off forced recipe mode.");
            accepted = result.Result;
            return Task.CompletedTask;
        });
        if (revision != _previewRevision || accepted is null) return;
        Recipe = accepted.RecipeId;
        foreach (var (layer, selection) in Layers.Zip(accepted.Layers))
        {
            layer.Selected = layer.Options.Single(x => x.Id == selection.VariantId);
            layer.Hue = selection.ExactH?.ToString("R", CultureInfo.InvariantCulture) ?? "";
            layer.Saturation = selection.ExactS?.ToString("R", CultureInfo.InvariantCulture) ?? "";
        }
        await Resolve();
    }

    [RelayCommand] private void GoToOwner()
    {
        if (Origin is not {} picked || !Owners.Contains(picked.Owner, StringComparer.Ordinal)) return;
        Owner = picked.Owner;
        var match = Fields.FirstOrDefault(f => "/" + string.Join("/", f.Keys) == picked.Path);
        if (match is not null) Field = match;
        Page = 0;
    }
    [RelayCommand] private void Close()
    {
        Dismiss();
        _dialogs.Close(this,null);
    }

    void IDialogDismissal.OnDialogDismissed() => Dismiss();

    private void Dismiss()
    {
        if (_closedOrDisposed) return;
        _closedOrDisposed=true;
        ClearPreview();
        InvalidateReview();
        Password=ConfirmPassword="";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed=true;
        Dismiss();
        _editor?.Dispose();
    }
}

internal sealed record ItemOrigin(string Owner,string Path,string Decision)
{
    public override string ToString() => $"{Path}  ·  {Decision}  ·  {Owner}";
}
