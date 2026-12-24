using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Services;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Imaging;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using Nfty.Core.Publish.Ipfs;
using Nfty.Model;

namespace Nfty.App.ViewModels;

internal sealed partial class ItemMetadataDialogViewModel
{
    private readonly IPublishingSettings? _publishing;
    [ObservableProperty] private string _folder="items";
    [ObservableProperty] private bool _makeModels;
    [ObservableProperty] private ModelFormat _modelFormat=ModelFormat.Glb;
    [ObservableProperty] private Pivot _pivot=Pivot.BottomCenter;
    [ObservableProperty] private string _scale="1";
    [ObservableProperty] private bool _forceRecipe;
    public ModelFormat[] ModelFormats { get; } = Enum.GetValues<ModelFormat>();
    public Pivot[] Pivots { get; } = Enum.GetValues<Pivot>();

    [ObservableProperty] private string _count="1";
    [ObservableProperty] private string _seed="nfty";
    [ObservableProperty] private string _setId="items";
    [ObservableProperty] private bool _unique=true;
    [ObservableProperty] private string _rates="";
    [ObservableProperty] private string _source="";
    [ObservableProperty] private string _number="1";
    [ObservableProperty] private string _report="";
    [ObservableProperty] private bool _single;
    [ObservableProperty] private string _images="";
    [ObservableProperty] private string _models="";
    [ObservableProperty] private bool _packed;
    [ObservableProperty] private bool _includeModels=true;
    [ObservableProperty] private bool _includeCollection=true;
    [ObservableProperty] private string _password="";
    [ObservableProperty] private string _confirmPassword="";
    [ObservableProperty] private bool _numberWatermark;
    [ObservableProperty] private StampCorner _watermarkCorner=StampCorner.BottomRight;
    [ObservableProperty] private bool _spriteSheet;
    [ObservableProperty] private string _spriteSheetColumns="";
    [ObservableProperty] private string _spriteSheetRows="";
    [ObservableProperty] private string _sealNote="";
    public StampCorner[] WatermarkCorners { get; }=Enum.GetValues<StampCorner>();
    public bool SealPasswordConfirmed => Seal.IsUsablePassphrase(Password) && Password == ConfirmPassword;
    [ObservableProperty] private NativePackage _package=NativePackage.Marketplace;
    [ObservableProperty] private PublicTarget _target=PublicTarget.OpenSea;
    [ObservableProperty] private string _disclosure="";
    [ObservableProperty] private bool _reviewed;
    [ObservableProperty] private string[] _entries=[];
    [ObservableProperty] private string? _entry;
    [ObservableProperty] private string _content="";
    [ObservableProperty] private Bitmap? _reviewImage;
    [ObservableProperty] private string _visualSummary="";
    [ObservableProperty] private bool _upload;
    [ObservableProperty] private bool _release;
    [ObservableProperty] private bool _bareNames;
    [ObservableProperty] private bool _zeroBased;
    [ObservableProperty] private bool _units;
    [ObservableProperty] private bool _properties;
    [ObservableProperty] private string _tokens="";
    [ObservableProperty] private string _externalUrl="";
    [ObservableProperty] private string _decimals="";
    [ObservableProperty] private string _template="";
    [ObservableProperty] private string _traitNames="";
    [ObservableProperty] private string _collectionLink="";
    [ObservableProperty] private string _collectionCover="";
    [ObservableProperty] private string _royalty="";
    [ObservableProperty] private string _recipient="";
    private NativePublishPlan? _plan;
    public bool CanUpload => Package == NativePackage.Marketplace && _publishing is not null;
    public bool Is1155 => Target == PublicTarget.Erc1155;
    public bool IsOpenSea => Target is PublicTarget.OpenSea or PublicTarget.Erc721OpenSea;
    public string WriteLabel => Upload ? "Approve and upload" : "Approve and write";
    partial void OnTargetChanged(PublicTarget value)
    {
        OnPropertyChanged(nameof(Is1155));
        OnPropertyChanged(nameof(IsOpenSea));
    }
    partial void OnUploadChanged(bool value) => OnPropertyChanged(nameof(WriteLabel));
    public NativePackage[] Packages { get; } = Enum.GetValues<NativePackage>();
    public PublicTarget[] Targets { get; } = Enum.GetValues<PublicTarget>();
    public bool HasSource => Source.Length>0;
    public bool IsSeal => Package == NativePackage.SealedCritique;
    public bool IsGame => Package == NativePackage.GamePack;

    partial void OnPackageChanged(NativePackage value)
    {
        OnPropertyChanged(nameof(IsSeal)); OnPropertyChanged(nameof(IsGame));
        Password=ConfirmPassword="";
        // The explicitly applied marketplace preset is for token-id baseURI hosting. The
        // untouched default package retains padded names, and the author can override either.
        if (value == NativePackage.Marketplace) BareNames=true;
        OnPropertyChanged(nameof(CanUpload));
        if (!CanUpload) Upload=false;
    }
    partial void OnSourceChanged(string value)
    {
        OnPropertyChanged(nameof(HasSource)); OnPropertyChanged(nameof(SourceLabel)); Report="";
    }
    partial void OnNumberChanged(string value) => Report="";

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Source) or nameof(Package) or nameof(Target)
            or nameof(Images) or nameof(Models) or nameof(Number) or nameof(Single) or nameof(Packed)
            or nameof(IncludeModels) or nameof(IncludeCollection) or nameof(Rates)
            or nameof(Upload) or nameof(Release) or nameof(BareNames) or nameof(ZeroBased)
            or nameof(Units) or nameof(Properties) or nameof(Tokens) or nameof(ExternalUrl)
            or nameof(Decimals) or nameof(Template) or nameof(TraitNames) or nameof(CollectionLink)
            or nameof(CollectionCover) or nameof(Royalty) or nameof(Recipient) or nameof(Password) or nameof(ConfirmPassword)
            or nameof(NumberWatermark) or nameof(WatermarkCorner) or nameof(SpriteSheet)
            or nameof(SpriteSheetColumns) or nameof(SpriteSheetRows) or nameof(SealNote))
            InvalidateReview();
    }

    private long _reviewRevision;
    private void InvalidateReview()
    {
        ++_reviewRevision;
        if (_plan is not null) ForgetPlan();
    }

    private void ForgetPlan()
    {
        _plan=null; Reviewed=false; Entries=[]; Entry=null; Disclosure=""; Content=""; VisualSummary="";
        ReviewImage?.Dispose(); ReviewImage=null;
    }

    [RelayCommand] private async Task BrowseRates()
    {
        if(await _picker.OpenFileAsync("Private game rates",".json") is {} path) Rates=path;
    }
    [RelayCommand] private void ClearRates() => Rates="";
    [RelayCommand] private async Task ChooseSet()
    {
        if(await _picker.OpenFileAsync("Select set.json, a native .set, or an item",".json",".set") is {} path)
        {
            Source=path; Page=3;
            await Inspect();
        }
    }
    [RelayCommand] private async Task Cook(string mode)
    {
        bool extend=mode=="extend";
        if(extend && !HasSource) { Status="Choose a native Set to extend first."; return; }
        if(await _picker.PickFolderAsync("Choose where to create a new Set") is not {} dir) return;
        if(string.IsNullOrWhiteSpace(Folder) || Folder is "." or ".." || Folder.Contains('/') || Folder.Contains('\\') ||
           Folder.IndexOfAny(Path.GetInvalidFileNameChars())>=0)
        { Status="Enter a valid folder name."; return; }
        string output=Path.Combine(dir,Folder);
        bool complete=false;
        await Run(extend?"Extend Set":"Cook Set",async ct=>
        {
            var opts = new GenerateOptions(int.Parse(Count,CultureInfo.InvariantCulture),Seed,
                ForceRecipe ? Recipe : null,EnforceUniqueDna:Unique);
            var chosen = MakeModels ? new RiseOptions {
                Format=ModelFormat,Pivot=Pivot,VoxelSize=float.Parse(Scale,NumberStyles.Float,CultureInfo.InvariantCulture)
            } : null;
            IAssetModeler? Modeler(LoadedCookBook held, SetModels? original)
            {
                if (held.SourceSha256 != _editor!.Book!.SourceSha256)
                    throw new IOException("The source CookBook changed outside this editor. Reopen it before cooking.");
                var model = original is not null ? ModelTokens.OptionsOf(original) : extend ? null : chosen;
                return model is null ? null : new SetModeler(held,model);
            }
            if (extend)
            {
                // Folders and packed Sets pass the same Core validation; never guess the original
                // model settings, reroll or recipe policy from current controls.
                using var original = await SetReader.ReadCurrentAsync(Source,ct);
                var prior = original.Manifest;
                var run = prior.Lineage?.Runs[0] ?? throw new InvalidDataException("No verified native run lineage.");
                opts = opts with { RecipeId=run.Policy.ForcedRecipeId,MaxRerollsPerAsset=run.MaxRerollsPerAsset,EnforceUniqueDna=prior.UniqueDna==true };
                await SetWriter.ExtendCurrentAsync(_path,Source,output,opts,Optional(Rates),Modeler,ct:ct);
            }
            else await SetWriter.CookCurrentAsync(_path,opts,output,SetId,Optional(Rates),Modeler,ct:ct);
            complete=true;
        });
        if(complete) { Source=output; Number="1"; Page=3; await Inspect(); }
    }

    [RelayCommand] private async Task Pack()
    {
        if(await _picker.SaveFileAsync("Pack native Set",".set") is not {} file) return;
        await Run("Pack Set",ct=>SetWriter.PackCurrentAsync(SetReader.FolderOfManifest(Source),file,ct));
    }

    private bool Detached => Path.GetExtension(Source).Equals(".json",StringComparison.OrdinalIgnoreCase)
        && !Path.GetFileName(Source).Equals("set.json",StringComparison.OrdinalIgnoreCase);
    private static string? Optional(string value) => value.Length == 0 ? null : value;
    private static int? OptionalInteger(string value) => value.Length == 0 ? null : int.Parse(value, CultureInfo.InvariantCulture);
    private PublicProfile Profile() => new(Target)
    {
        Files=new SetFiles(BareNames ? SetFiles.TokenIdWord : SetFiles.PaddedWord, ZeroBased ? 0 : 1),
        ForRelease=Release,
        ImageBaseUri=Upload ? null : Optional(Images),
        ModelBaseUri=Upload ? null : Optional(Models),
        TokenBaseUri=Upload ? null : Optional(Tokens),
        ExternalUrlBase=IsOpenSea ? Optional(ExternalUrl) : null,
        Erc1155Decimals=Is1155 ? OptionalInteger(Decimals) : null,
        Erc1155FileTemplate=Is1155 ? Optional(Template) : null,
        Erc1155Properties=Is1155 && Properties,
        IncludeTraits=TraitNames.Length == 0 ? null : TraitNames.Split('\n').Select(t => t.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal),
        FormatNumbersWithUnits=Units
    };

    [RelayCommand] internal async Task Inspect()
    {
        Report="";
        string? result=null;
        int? detachedNumber=null;
        await Run("Inspect",async ct=>
        {
            if(Detached)
            {
                var item=SetReader.ReadNativeItem(Source);
                detachedNumber=item.SetNumber;
                result=NativeRateReport.RenderItem(Source)+"\n"+JsonSerializer.Serialize(item.Item,Json.Options);
                return;
            }
            var n=int.Parse(Number,CultureInfo.InvariantCulture);
            result=await NativeRateReport.RenderSetItemAsync(Source,n,ct);
            await foreach(var m in SetReader.StreamNativeAsync(Source,ct))
                if(m.SetNumber==n) result+="\n"+JsonSerializer.Serialize(m.Item,Json.Options);
        });
        if(detachedNumber is {} id) { Number=id.ToString(CultureInfo.InvariantCulture); Single=true; }
        Report=result ?? "";
    }

    [RelayCommand] private async Task Review()
    {
        if (_closedOrDisposed) return;
        ForgetPlan();
        long revision = ++_reviewRevision;
        if(!HasSource) { Status="Choose a native Set or detached item first."; return; }
        if (IsSeal && !SealPasswordConfirmed)
        {
            Status=!Seal.IsUsablePassphrase(Password)
                ? $"A sealing passphrase must be at least {Seal.MinimumPassphraseLength} characters."
                : "Passphrase confirmation must match before reviewing a sealed critique.";
            return;
        }
        string? original=null;
        if(Package==NativePackage.FullProject)
        {
            // An original location is an untrusted discovery hint, not a Set media source.
            // The supplied path is explicit in the plan and Core authenticates it again.
            if (Source == _path && _bookDigest is not null)
            {
                var named = (_bookCandidates?.Invoke() ?? Array.Empty<string>()).ToArray();
                original = await Task.Run(() => CookBookLocator.Find(_bookDigest,named.Concat(CookBookLocator.Nearby(_bookSearchDirectory))));
                if (_closedOrDisposed || revision != _reviewRevision) return;
                if (original is not null && !await _dialogs.ShowAsync<bool>(new ConfirmDialogViewModel(_dialogs,
                    "Include matching source CookBook?", $"This complete project will contain the private source archive at {original}.",
                    "Include source"))) return;
            }
            if (_closedOrDisposed || revision != _reviewRevision) return;
            if (original is null && (original=await _picker.OpenFileAsync("Include the original CookBook",".cbk")) is null) return;
        }
        if (_closedOrDisposed || revision != _reviewRevision) return;
        string? destination;
        if(IsSeal || Packed) destination=await _picker.SaveFileAsync("Save approved package",IsSeal?".tin":".zip");
        else destination=await _picker.PickFolderAsync("Choose parent for a new "+Package+" folder") is {} dir
            ? Path.Combine(dir,Package.ToString()) : null;
        if(destination is null || _closedOrDisposed || revision != _reviewRevision) return;
        NativePublishPlan? plan=null;
        await Run("Prepare disclosure",async (ct,progress)=>
        {
            BoundGameRates? revised=null;
            if(IsGame && Rates.Length>0)
            {
                if(_editor?.Book is {} book) revised=BookRateTargets.Read(book,Rates,ct);
                else
                {
                    var keys=new HashSet<DefinitionKey>();
                    await foreach(var m in SetReader.StreamNativeAsync(Source,ct))
                        if(m.Item?.Key is {} key) keys.Add(key);
                    revised=BookRateTargets.Read(keys,Rates,ct);
                }
            }
            var request=new NativePublishRequest(Package,Profile(),destination)
            {
                LogicalNumber=Single || Package==NativePackage.Standalone ? int.Parse(Number,CultureInfo.InvariantCulture):null,
                Packed=Packed && !IsSeal, CookBookPath=original, IncludeModels=IncludeModels,
                IncludeCollection=IncludeCollection, RevisedRates=revised,
                NumberWatermark=NumberWatermark, WatermarkCorner=WatermarkCorner, SpriteSheet=SpriteSheet,
                SpriteSheetColumns=OptionalInteger(SpriteSheetColumns), SpriteSheetRows=OptionalInteger(SpriteSheetRows),
                SealNote=Optional(SealNote),
                CollectionExternalLink=IncludeCollection ? Optional(CollectionLink) : null,
                CollectionImageNumber=IncludeCollection ? OptionalInteger(CollectionCover) : null,
                RoyaltyPercent=IncludeCollection && Royalty.Length>0 ? double.Parse(Royalty,NumberStyles.Float,CultureInfo.InvariantCulture) : null,
                FeeRecipient=IncludeCollection ? Optional(Recipient) : null
            };
            plan=Upload
                ? await MarketplaceUpload.PlanNativeAsync(Source,request,_publishing!.CreateService(),ct)
                : await SetExporter.PlanCurrentAsync(Source,request,ct,progress);
        });
        if(plan is null || _closedOrDisposed || revision != _reviewRevision) return;
        _plan=plan;
        Entries=plan.Entries.Select(x=>x.Name).ToArray();
        Entry=Entries.FirstOrDefault(x=>x.StartsWith("metadata/",StringComparison.Ordinal)) ?? Entries.FirstOrDefault();
        string upload = plan.Service is null ? "" : $"PUBLIC UPLOAD via {plan.Service.Provider}. IPFS replaces the preview directory addresses with acquired CIDs.\n";
        Disclosure=upload+plan.Summary+"\n"+(plan.Request.CookBookPath is {} included ? "Private source: "+included+"\n" : "")+
            plan.Request.Destination+"\n"+plan.DisclosureDigest+
            string.Concat(plan.Conversions.Select(c => $"\n{c.Trait}  {c.NumericValue} → {c.PublishedText}"));
        if(plan.SpriteSheet is {} sheet)
            VisualSummary=FormattableString.Invariant($"Sprite sheet: {sheet.Columns} × {sheet.Rows} cells, {sheet.Width} × {sheet.Height} px total.");
        if (VisualSummary.Length>0) Disclosure+="\n"+VisualSummary;
        if(plan.Request.NumberWatermark)
            Disclosure+="\nNumber watermark: "+plan.Request.WatermarkCorner+". Derivative PNGs only.";
        foreach(var notice in plan.PublicationNotices) Disclosure+="\n"+notice;
        Reviewed=true;
    }
    partial void OnEntryChanged(string? value)
    {
        ReviewImage?.Dispose(); ReviewImage=null;
        if(_plan is null || value is null) { Content=""; return; }
        var info=_plan.Entries.First(x=>x.Name==value);
        Content=FormattableString.Invariant($"{info.Length} bytes  ·  {info.Sha256}");
        if(value.StartsWith("metadata/",StringComparison.Ordinal) || value.EndsWith(".json",StringComparison.Ordinal) && info.Length<=2*1024*1024)
            Content+="\n"+Encoding.UTF8.GetString(_plan.ReadEntry(value));
        else if (value.EndsWith(".png",StringComparison.Ordinal) && info.Length<=8*1024*1024)
        {
            // Decode only a bounded display preview of this exact reviewed byte array.
            // Large package members still retain their actual length/hash in the report.
            using var stream=new MemoryStream(_plan.ReadEntry(value));
            var size=ImageFormats.Identify(stream);
            if ((long)size.Width*size.Height<=4_194_304)
            {
                stream.Position=0;
                ReviewImage=new Bitmap(stream);
            }
            else Content+="\nImage too large for the inline preview; exact bytes remain bound to the receipt.";
        }
    }

    [RelayCommand] private async Task Export()
    {
        if(_plan is not {} plan || _closedOrDisposed) return;
        if (IsSeal && !SealPasswordConfirmed)
        {
            ForgetPlan(); Status="Enter the matching passphrase and review again."; return;
        }
        string? password=IsSeal?Password:null;
        Password=ConfirmPassword="";
        string? result = null;
        ForgetPlan();
        await Run(plan.Service is null ? "Write package" : "Upload public package", async (ct,progress)=>
        {
            var approval = plan.Approve(plan.DisclosureDigest);
            if (plan.Service is {} service)
            {
                var uploaded = await MarketplaceUpload.UploadNativeAsync(plan,approval,service,ct);
                result = "Token URI " + uploaded.BaseUri + Environment.NewLine + uploaded.ContractUri;
            }
            else result = await SetExporter.CommitCurrentAsync(plan,approval,password,ct,progress);
        });
        if (result is not null) Disclosure = result;
    }
}
