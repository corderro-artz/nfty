using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Nfty.App.Services;
using Nfty.App.Viewer;
using Nfty.App.ViewModels;
using Nfty.App.Views;
using Nfty.Core.Formats;
using Nfty.Core.Imaging;
using Nfty.Core.Editing;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using Nfty.Core.Generation;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using Nfty.Ticket;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.App.Tests;

public sealed class RecoveryAppParityTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory();
    public void Dispose() => _work.Delete(true);

    private static string Sample()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var source = Path.Combine(dir.FullName, "samples", "Nfty.ItemReader.Sample", "data", "hardware.cbk");
            if (File.Exists(source)) return source;
        }
        throw new FileNotFoundException("hardware.cbk");
    }

    private sealed class Picker(string file) : IFilePickerService
    {
        public Task<string?> OpenFileAsync(string title, params string[] ext) => Task.FromResult<string?>(file);
        public Task<string?> SaveFileAsync(string title, string ext) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
    }

    [AvaloniaFact]
    public async Task Load_ticket_sets_held_controls_and_matches_core_pixels_then_rejects_stale_source()
    {
        string source = Sample(), file = Path.Combine(_work.FullName, "held.json");
        var editor = new ItemMetadataService(source);
        using var vm = new ItemMetadataDialogViewModel(source,editor,new CookToExportJourneyTests.PathDialogs(true),
            new Picker(file),new ImageBridge());
        TicketLayer[] layers = [new("cooler", "long", null, null, null, LayerKind.Custom, 0, 0)];
        var ticket = new AssetTicket(AssetTicket.ComputeDna("gpu",layers),"gpu",layers);
        void Write(string digest) => File.WriteAllBytes(file,JsonSerializer.SerializeToUtf8Bytes(new {format=1,bookDigest=digest,ticket},Json.Options));
        var book = editor.Book!;
        Write(book.SourceSha256!);
        await vm.LoadTicketCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Art);
        Assert.Equal("long",vm.Layers.Single(l=>l.Id=="cooler").Selected.Id);
        Assert.Null(vm.Layers.Single(l=>l.Id=="badge").Selected.Id);
        var accepted = SelectionValidator.ReadTicketDocument(book,file).Result!;
        using var expected = Generator.RenderSelection(book,accepted);
        using var stream = new MemoryStream();
        vm.Art.Save(stream,PngBitmapEncoderOptions.Default);
        stream.Position=0;
        using var shown = SixLabors.ImageSharp.Image.Load<Rgba32>(stream);
        Assert.Equal(expected.Image.Size,shown.Size);
        for(int y=0;y<shown.Height;++y)
            for(int x=0;x<shown.Width;++x) Assert.Equal(expected.Image[x,y],shown[x,y]);
        Capture(new ItemMetadataDialogView { DataContext = vm }, "ticket", () => vm.Page=1);
        Write(new string('0',64));
        await vm.LoadTicketCommand.ExecuteAsync(null);
        Assert.Contains("selection.source",vm.Status);
        Assert.Null(vm.Art);
        Assert.Empty(vm.Trace);
        Assert.Empty(vm.Odds);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forced_ticket_reprices_the_same_event_and_can_render_a_shelved_recipe(bool shelved)
    {
        string path = Path.Combine(_work.FullName,"source.cbk"), file=Path.Combine(_work.FullName,"ticket.json");
        using var author=CookBookArchive.ReadForNativeItems(Sample());
        var graph = shelved ? Nfty.Core.Editing.CookBookEdits.SetRecipeWeight(author,"gpu",0) : author;
        CookBookArchive.WriteForNativeItems(path,graph);
        var editor=new ItemMetadataService(path);
        using var vm=new ItemMetadataDialogViewModel(path,editor,new CookToExportJourneyTests.PathDialogs(),new Picker(file),new ImageBridge())
            { Recipe="gpu" };
        TicketLayer[] present=[new("cooler","long",null,null,null,LayerKind.Custom,0,0)];
        var ticket=new AssetTicket(AssetTicket.ComputeDna("gpu",present),"gpu",present);
        File.WriteAllBytes(file,JsonSerializer.SerializeToUtf8Bytes(new {format=1,bookDigest=editor.Book!.SourceSha256,ticket},Json.Options));
        await vm.LoadTicketCommand.ExecuteAsync(null);
        if(shelved) { Assert.Null(vm.Art); Assert.Contains("selection.recipe.disabled",vm.Status); }
        else { Assert.NotNull(vm.Art); Assert.Contains("6.25%",vm.Odds); }
        vm.ForceRecipe=true;
        Assert.Null(vm.Art);
        Assert.Empty(vm.Odds);
        await vm.LoadTicketCommand.ExecuteAsync(null);
        Assert.True(vm.Art is not null,vm.Status);
        Assert.Contains("25%",vm.Odds);
        Assert.Contains("forced",vm.Odds,StringComparison.OrdinalIgnoreCase);
        vm.ForceRecipe=false;
        Assert.Null(vm.Art);
        Assert.Empty(vm.Trace);
    }

    [Fact]
    public void Unavailable_rate_preserves_cores_actual_reason_without_guessing_a_zero()
    {
        using var book = CookBookArchive.ReadForNativeItems(Sample());
        var rate = new NativeRateCalculator(PeekedCookBook.Of(book),true).Generation("missing",[]);
        Assert.Equal("unknown",rate.Certainty);
        Assert.False(string.IsNullOrEmpty(rate.Reason));
        Assert.Equal("Unavailable: "+rate.Reason,ItemMetadataDialogViewModel.GenerationText(rate));
    }

    [AvaloniaFact]
    public void Explicit_marketplace_preset_defaults_to_baseuri_names_without_changing_ordinary_defaults()
    {
        string source=Sample();
        using var vm=new ItemMetadataDialogViewModel(source,new ItemMetadataService(source),
            new CookToExportJourneyTests.PathDialogs(),new Picker(source),new ImageBridge());
        Assert.Equal(NativePackage.Marketplace,vm.Package);
        Assert.False(vm.BareNames);
        vm.Package=NativePackage.GamePack;
        vm.Package=NativePackage.Marketplace;
        Assert.True(vm.BareNames);
        vm.BareNames=false;
        Assert.False(vm.BareNames);
    }

    private sealed class SealedDialogs(PublicTarget target) : IDialogService
    {
        public List<string> Errors { get; }=[];
        public ViewModelBase? Active => null;
        public event Action? Changed { add {} remove {} }
        public Task<TResult?> ShowAsync<TResult>(ViewModelBase vm)
        {
            if (vm is PassphraseDialogViewModel p)
            {
                p.Payload = p.Payloads.Single(x=>x.Target==target);
                Capture(new PassphraseDialogView { DataContext=p },"sealed-contents");
                return Task.FromResult((TResult?)(object)"test-only-passphrase");
            }
            if (vm is ErrorDialogViewModel e) Errors.Add(e.Message);
            return Task.FromResult<TResult?>(default);
        }
        public void Close(object? answer) {}
    }

    [AvaloniaFact]
    public async Task VisualCapture_sealed_public_critique_opens_via_normal_viewer_and_never_allows_export()
    {
        using var b = CookBookArchive.ReadForNativeItems(Sample());
        string folder = Path.Combine(_work.FullName,"set"), file = Path.Combine(_work.FullName,"critique.tin");
        await SetWriter.CookNativeAsync(b,new(1,"sealed-critique"),folder,"test:sealed");
        var plan = await SetExporter.PlanNativeAsync(folder,new(NativePackage.SealedCritique,new(PublicTarget.OpenSea),file));
        await SetExporter.WriteNativeAsync(plan,plan.Approve(plan.DisclosureDigest),"test-only-passphrase");
        var dialogs = new SealedDialogs(PublicTarget.OpenSea);
        using var subject = await ViewerOpener.OpenAsync(file,dialogs);
        Assert.Empty(dialogs.Errors);
        var gallery = Assert.IsType<GallerySubject>(subject);
        Assert.False(gallery.AllowExport);
        using var tile = await Assert.Single(gallery.Gallery.Items).Open();
        Assert.False(tile.AllowExport);
        Assert.NotNull(tile.Art);
        Assert.DoesNotContain(tile.Facts,f=>f.Label.Contains("DNA",StringComparison.OrdinalIgnoreCase));
        using var vm = new ViewerViewModel(tile,new Picker(file),new NoopClipboardService(),dialogs,new ImageBridge());
        Assert.False(vm.CanCopyFacts);
        Capture(new ViewerView { DataContext=vm },"sealed-tile");
        var wrong = new SealedDialogs(PublicTarget.Erc721);
        Assert.Null(await ViewerOpener.OpenAsync(file,wrong));
        Assert.Single(wrong.Errors);
    }

    private sealed class Folders(params string[] values): IFilePickerService
    {
        private readonly Queue<string> _picks = new(values);
        public Task<string?> OpenFileAsync(string title, params string[] ext) => throw new InvalidOperationException(title);
        public Task<string?> SaveFileAsync(string title,string ext) => throw new InvalidOperationException(title);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(_picks.Dequeue());
    }

    private sealed class JourneyDialogs(string root): IDialogService
    {
        public ViewModelBase? Active => null;
        public event Action? Changed {add {} remove {}}
        public List<string> Errors { get; }=[];
        public string? ReviewedBytes { get; private set; }
        public bool ConfirmedExtension { get; private set; }
        public async Task<TResult?> ShowAsync<TResult>(ViewModelBase dialog)
        {
            if (dialog is ConfirmDialogViewModel)
            {
                ConfirmedExtension=true;
                return (TResult?)(object)true;
            }
            if (dialog is ErrorDialogViewModel err) Errors.Add(err.Message);
            if (dialog is ItemMetadataDialogViewModel export)
            {
                Assert.Equal(4,export.Page);
                Assert.Equal("1",export.Number);
                await export.ReviewCommand.ExecuteAsync(null);
                Assert.True(export.Reviewed,export.Status);
                Assert.Contains("Local preview: image links are relative",export.Disclosure);
                ReviewedBytes=export.Content;
                Capture(new ItemMetadataDialogView {DataContext=export},"ordinary-opensea");
                await export.ExportCommand.ExecuteAsync(null);
                Assert.EndsWith(File.ReadAllText(Path.Combine(root,"Marketplace","metadata","0001.json")),ReviewedBytes);
            }
            return default;
        }
        public void Close(object? result) {}
    }

    [AvaloniaFact]
    public async Task VisualCapture_ordinary_art_cook_reopen_export_and_extend_preserves_source_without_metadata_choices()
    {
        var source=Path.Combine(Path.GetDirectoryName(Sample())!,"art.cbk");
        using var book=CookBookArchive.ReadForNativeItems(source);
        var dialogs=new JourneyDialogs(_work.FullName);
        var cook=new CookDialogViewModel(book,new Folders(_work.FullName),new NoopFolderRevealer(),dialogs,sourcePath:source)
        { Count=1,Seed="ordinary-a",Pack=true,Unlimited=true };
        await cook.ScanTask;
        await cook.CookCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Errors);
        Assert.True(cook.IsDone,cook.PhaseText);
        Assert.Equal(Path.Combine(_work.FullName,"items"),cook.OutputPath);
        var oldPng=File.ReadAllBytes(Path.Combine(cook.OutputPath,"images","0001.png"));
        using(var snapshot=await SetReader.ReadCurrentAsync(cook.OutputPath+".set"))
        {
            Assert.Equal(1,snapshot.Manifest.ItemFormat);
            Assert.NotNull(Assert.Single(snapshot.Items).Native);
            using var browser=new SetBrowserViewModel(snapshot,new Folders(_work.FullName),dialogs,bridge:new ImageBridge());
            browser.SelectedItem=browser.Items[0];
            Capture(new SetBrowserView {DataContext=browser},"ordinary-set");
            await browser.ExportCommand.ExecuteAsync(null);
            Assert.NotNull(dialogs.ReviewedBytes);
        }
        var more=new CookDialogViewModel(book,new Folders(cook.OutputPath,_work.FullName),new NoopFolderRevealer(),dialogs,sourcePath:source)
        { Count=1,Seed="ordinary-b" };
        await more.ScanTask;
        await more.CookCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Errors);
        Assert.True(dialogs.ConfirmedExtension);
        Assert.True(more.IsDone);
        Assert.Equal(Path.Combine(_work.FullName,"items-extended"),more.OutputPath);
        Assert.Equal(oldPng,File.ReadAllBytes(Path.Combine(cook.OutputPath,"images","0001.png")));
        Assert.Equal(oldPng,File.ReadAllBytes(Path.Combine(more.OutputPath,"images","0001.png")));
        using var kept=SetReader.ReadCurrent(cook.OutputPath);
        using var extended=SetReader.ReadCurrent(more.OutputPath);
        Assert.Single(kept.Items);
        Assert.Equal(2,extended.Items.Count);
        Assert.Equal(kept.Items[0].Native!.Dna,extended.Items[0].Native!.Dna);
        Assert.Equal(kept.Manifest.SetId,extended.Manifest.SetId);
    }

    private sealed class WorkPicker(string root, string? part = null, string? save = null) : IFilePickerService
    {
        public int OpenCalls;
        public Task<string?> OpenFileAsync(string title, params string[] ext) { OpenCalls++; return Task.FromResult(part); }
        public Task<string?> SaveFileAsync(string title, string ext) => Task.FromResult(save);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(root);
    }

    private sealed class ReviewDialogs(Action<ConfirmDialogViewModel>? review=null): IDialogService
    {
        public List<string> Errors {get;}=[];
        public ViewModelBase? Active => null;
        public event Action? Changed {add {} remove {}}
        public Task<TResult?> ShowAsync<TResult>(ViewModelBase dialog)
        {
            if(dialog is ConfirmDialogViewModel c)
            {
                review?.Invoke(c);
                return Task.FromResult((TResult?)(object)true);
            }
            if(dialog is ErrorDialogViewModel e) Errors.Add(e.Message);
            return Task.FromResult<TResult?>(default);
        }
        public void Close(object? result) {}
    }

    private string BuildReviewBook()
    {
        var path=Path.Combine(_work.FullName,"review.cbk");
        using var source=CookDialogModelsTests.Book();
        var ing=source.Recipes[0].Ingredients[0];
        var img=new SixLabors.ImageSharp.Image<Rgba32>(16,16);
        for (int y=2;y<14;y++)
            for(int x=2;x<14;x++)
                img[x,y]= (x+y)%2==0 ? new Rgba32(230,80,22,255) : new Rgba32(20,150,180,255);
        using (img)
        {
            var layer=new LoadedIngredient {
                Manifest=ing.Manifest with {Variants=[ing.Manifest.Variants[0]]},
                VariantImages=new Dictionary<string,SixLabors.ImageSharp.Image<Rgba32>> { [ing.Manifest.Variants[0].Id]=img }
            };
            var recipe=new LoadedRecipe {Manifest=source.Recipes[0].Manifest,Ingredients=[layer]};
            var graph=new LoadedCookBook {Manifest=source.Manifest with {Canvas=new(16,16)},Recipes=[recipe]};
            CookBookArchive.WriteForNativeItems(path,graph);
        }
        return path;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matching_adjacent_book_is_found_from_current_view_and_explicit_fullproject_review(bool packed)
    {
        var book=BuildReviewBook();
        var source=Path.Combine(_work.FullName,"working");
        await SetWriter.CookCurrentAsync(book,new(1,"find-me"),source);
        string input=source;
        if(packed) {input=source+".set";await SetWriter.PackCurrentAsync(source,input);}
        using var set=await SetReader.ReadCurrentAsync(input);
        Assert.NotEqual(source,set.SourceDirectory);
        using var opened=await ModelSubjects.ForSetAssetAsync(set,Assert.Single(set.Items));
        Assert.NotNull(opened.Model);
        Assert.Contains(opened.Facts,f=>f.Value.Contains("risen from the CookBook",StringComparison.Ordinal));
        var picker=new WorkPicker(_work.FullName);
        bool explicitlyConfirmed=false;
        var dialogs=new ReviewDialogs(c=>{Assert.Contains(book,c.Message);explicitlyConfirmed=true;});
        using var vm=new ItemMetadataDialogViewModel(set.SourceDirectory,null,dialogs,picker,new ImageBridge(),
            displayName:set.Manifest.Name,bookDigest:set.Manifest.CookbookSha256,bookSearchDirectory:set.CookbookSearchDirectory);
        vm.Package=NativePackage.FullProject;
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.True(vm.Reviewed,vm.Status);
        Assert.True(explicitlyConfirmed);
        Assert.Equal(0,picker.OpenCalls);
        Assert.Contains(book,vm.Disclosure);
    }

    [AvaloniaFact]
    public async Task VisualCapture_reviewed_derivatives_and_sealed_model_views_use_verified_current_art()
    {
        var book=BuildReviewBook();
        var source=Path.Combine(_work.FullName,"modeled");
        await SetWriter.CookCurrentAsync(book,new(2,"models",EnforceUniqueDna:false),source,
            modelerFactory:(b,_)=>new Nfty.Model.SetModeler(b,new Nfty.Model.RiseOptions { Format=Nfty.Model.ModelFormat.Glb }));
        using var set=SetReader.ReadCurrent(source);
        var row=set.Items[0];
        using(var view=await ModelSubjects.ForSetAssetAsync(set,row))
        {
            Assert.NotNull(view.Model);
            var model=Assert.Single(view.Model.Files!);
            Assert.Equal(File.ReadAllBytes(Path.Combine(source,"models",model.FileName)),model.Bytes);
        }

        string seal=Path.Combine(_work.FullName,"review.tin");
        var picker=new WorkPicker(_work.FullName,save:seal);
        var dialogs=new ReviewDialogs();
        using var vm=new ItemMetadataDialogViewModel(source,null,dialogs,picker,new ImageBridge())
        {
            Package=NativePackage.ArtOnly, NumberWatermark=true, WatermarkCorner=StampCorner.TopLeft,
            SpriteSheet=true, SpriteSheetColumns="2", SpriteSheetRows="1", Page=4
        };
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.True(vm.Reviewed,vm.Status);
        Assert.Contains("2 × 1 cells",vm.Disclosure);
        Assert.Contains("32 × 16 px total",vm.Disclosure);
        Assert.Contains("spritesheet.png",vm.Entries);
        Assert.Contains(vm.Entries,x=>x.StartsWith("models/",StringComparison.Ordinal));
        Assert.DoesNotContain(vm.Entries,x=>x.StartsWith("metadata/",StringComparison.Ordinal));
        string destination=Path.Combine(_work.FullName,"ArtOnly");
        var expected=await SetExporter.PlanCurrentAsync(source,new(NativePackage.ArtOnly,new(PublicTarget.OpenSea),destination)
        {
            NumberWatermark=true,WatermarkCorner=StampCorner.TopLeft,SpriteSheet=true,SpriteSheetColumns=2,SpriteSheetRows=1
        });
        Assert.Contains(expected.DisclosureDigest,vm.Disclosure);
        vm.Entry="spritesheet.png";
        CaptureExportControls(vm,"visual-options");
        vm.SpriteSheetRows="2";
        Assert.False(vm.Reviewed); Assert.Empty(vm.Content);
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.False(Path.Exists(destination));
        vm.SpriteSheetRows="1";
        await vm.ReviewCommand.ExecuteAsync(null);
        await vm.ExportCommand.ExecuteAsync(null);
        foreach (var entry in expected.Entries)
            Assert.Equal(expected.ReadEntry(entry.Name),File.ReadAllBytes(Path.Combine(destination,entry.Name)));

        vm.Package=NativePackage.SealedCritique; // incompatible requested sheet must explicitly refuse
        vm.Password=vm.ConfirmPassword="test-only-passphrase";
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.False(vm.Reviewed);
        Assert.Contains("Sheets require",vm.Status);
        vm.SpriteSheet=false;vm.SpriteSheetColumns=vm.SpriteSheetRows="";
        vm.NumberWatermark=false;vm.WatermarkCorner=StampCorner.BottomRight;
        vm.Password="short";vm.ConfirmPassword="short";
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.False(vm.Reviewed);Assert.Contains("passphrase",vm.Status);
        vm.Password=vm.ConfirmPassword="test-only-passphrase";
        vm.SealNote="Review caption, intentionally in the clear";
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.True(vm.Reviewed,vm.Status);
        Assert.Contains(vm.SealNote,vm.Disclosure);
        vm.SealNote+=".";
        Assert.False(vm.Reviewed);
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.False(File.Exists(seal));
        await vm.ReviewCommand.ExecuteAsync(null);
        Assert.True(vm.Reviewed,vm.Status);
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Empty(vm.Password);Assert.Empty(vm.ConfirmPassword);
        Assert.Equal(vm.SealNote,Seal.Peek(seal).Note);

        var open=new SealedDialogs(PublicTarget.OpenSea);
        using var gallery=Assert.IsType<GallerySubject>(await ViewerOpener.OpenAsync(seal,open));
        using var tile=await gallery.Gallery.Items[0].Open();
        Assert.False(tile.AllowExport); Assert.NotNull(tile.Model);
        Assert.Null(tile.Model.Files); // display only; no encoded bytes
        using var renderer=new ViewerViewModel(tile,picker,new NoopClipboardService(),open,new ImageBridge()) {Layout=ViewerLayout.Both};
        Assert.True(renderer.CanShowThreeD);
        Assert.False(renderer.CanExportModel);Assert.False(renderer.CanCopyFacts);
        Capture(new ViewerView { DataContext=renderer },"sealed-three-d",()=>renderer.Preview.Orbit(new System.Numerics.Vector2(110,60)));
    }

    [AvaloniaFact]
    public async Task VisualCapture_portable_import_review_binds_actual_schema_definition_and_refuses_changed_input()
    {
        var path=BuildReviewBook(); var part=Path.Combine(_work.FullName,"extra.igt"); var output=Path.Combine(_work.FullName,"approved.cbk");
        void Part(string unit)
        {
            var block=new ItemMetadataBlock {Format=1,
                Schemas=new Dictionary<string,ComponentSchema> {["test:measure"]=new(1,new Dictionary<string,ComponentField> {["length"]=new("int"){Unit=unit}})},
                Values=new Dictionary<string,MetadataValue> {["test:measure"]=new MetadataValue.Object(new Dictionary<string,MetadataValue>{["length"]=new MetadataValue.Integer(7)})}};
            using var layer=new LoadedIngredient {
                Manifest=new IngredientManifest("extra","Extra",LayerKind.Custom,null,[new("v","V",1)]) {ItemMetadata=block},
                VariantImages=new Dictionary<string,SixLabors.ImageSharp.Image<Rgba32>> {["v"]=new(16,16,new Rgba32(230,80,22,255))}
            };
            IngredientArchive.WriteForNativeItems(part,layer);
        }
        Part("mm");
        bool mutate=true;
        string? first=null;
        var dialogs=new ReviewDialogs(c=>
        {
            Assert.Contains("test:measure",c.ReviewDetails);
            Assert.Contains("approvalDigest",c.ReviewDetails);
            Assert.Contains(output,c.Message);
            if (mutate)
            {
                Assert.Contains("\"mm\"",c.ReviewDetails);
                first=c.ReviewDetails;
                Capture(new ConfirmDialogView {DataContext=c},"import-review");
                Part("cm");
            }
            else { Assert.Contains("\"cm\"",c.ReviewDetails);Assert.NotEqual(first,c.ReviewDetails); }
        });
        using var vm=new ItemMetadataDialogViewModel(path,new ItemMetadataService(path),dialogs,new WorkPicker(_work.FullName,part,output),new ImageBridge());
        await vm.ImportCommand.ExecuteAsync(null);
        Assert.Contains("changed",vm.Status);Assert.False(File.Exists(output));
        mutate=false;
        await vm.ImportCommand.ExecuteAsync(null);
        Assert.True(File.Exists(output),vm.Status);
        using var approved=CookBookArchive.ReadForNativeItems(output);
        Assert.Equal("cm",approved.Manifest.ItemMetadata!.Schemas!["test:measure"].Fields["length"].Unit);
    }

    [AvaloniaFact]
    public async Task Late_destination_from_a_closed_review_never_creates_a_plan_or_output()
    {
        string source=Path.Combine(_work.FullName,"fresh");
        await SetWriter.CookCurrentAsync(BuildReviewBook(),new(1,"late-review"),source);
        var picker=new DeferredFolder();
        using var vm=new ItemMetadataDialogViewModel(source,null,new ReviewDialogs(),picker,new ImageBridge());
        Task pending=vm.ReviewCommand.ExecuteAsync(null);
        Assert.False(pending.IsCompleted);
        vm.CloseCommand.Execute(null);
        picker.Answer.TrySetResult(_work.FullName);
        await pending;
        Assert.False(vm.Reviewed);
        Assert.Empty(vm.Entries);
        Assert.Empty(vm.Disclosure);
        Assert.False(Path.Exists(Path.Combine(_work.FullName,"Marketplace")));
    }

    private sealed class DeferredFolder:IFilePickerService
    {
        public TaskCompletionSource<string?> Answer{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> OpenFileAsync(string title,params string[] ext)=>Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title,string ext)=>Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title)=>Answer.Task;
    }

    [AvaloniaFact]
    public async Task Shell_escape_closes_review_before_the_held_folder_can_return_and_leaves_next_dialog_live()
    {
        string source=Path.Combine(_work.FullName,"pending");
        await SetWriter.CookCurrentAsync(BuildReviewBook(),new(1,"shell-dismiss"),source);
        var picker=new DeferredFolder();
        var dialogs=new DialogService();
        var shell=new ShellViewModel(new FakeNav(),dialogs,new ThemeService(),new StatusService());
        using var vm=new ItemMetadataDialogViewModel(source,null,dialogs,picker,new ImageBridge()) { Page=4 };
        var answer=dialogs.ShowAsync<object>(vm);
        var pending=vm.ReviewCommand.ExecuteAsync(null);
        Assert.False(pending.IsCompleted);
        await shell.CloseDialogCommand.ExecuteAsync(null);
        await answer;
        var next=new HelpViewModel(dialogs);
        var nextAnswer=dialogs.ShowAsync<object>(next);
        picker.Answer.TrySetResult(_work.FullName);
        await pending;
        Assert.False(vm.Reviewed);
        Assert.Empty(vm.Entries);
        Assert.Empty(vm.Disclosure);
        Assert.Same(next,dialogs.Active);
        Assert.False(nextAnswer.IsCompleted);
        Assert.False(Path.Exists(Path.Combine(_work.FullName,"Marketplace")));
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.False(Path.Exists(Path.Combine(_work.FullName,"Marketplace")));
        dialogs.Close(next,null);
        await nextAnswer;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Review_card_caption_and_disabled_placeholders_follow_existing_accessibility_gate(bool dark)
    {
        var theme=dark?ThemeVariant.Dark:ThemeVariant.Light;
        var publishing=ExportUploadTests.Publishing(new ExportUploadTests.FakePinning(false));
        Action<ItemMetadataDialogViewModel>[] states =
        [
            _=>{},
            vm=>vm.Upload=true,
            vm=>{vm.Upload=true;vm.Disclosure="Public upload completed." ;},
            vm=>vm.IncludeModels=false,
            vm=>{vm.Package=NativePackage.GamePack;vm.SpriteSheet=true;},
            vm=>{vm.Package=NativePackage.SealedCritique;vm.Password="test-passphrase";vm.ConfirmPassword="mismatch";}
        ];
        // Reuse the exact existing complete composited-ink audit (including its
        // receded floor), while keeping its original fixture-owned tests untouched.
        var scan=typeof(DarkModeContrastTests).GetMethod("Scan",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
        foreach(var state in states)
        {
            using var vm=new ItemMetadataDialogViewModel("set",null,new ReviewDialogs(),new DeferredFolder(),new ImageBridge(),publishing)
            {Page=4};
            state(vm);
            var result=(System.Collections.IEnumerable)scan.Invoke(null,["current review",new ItemMetadataDialogView {DataContext=vm},theme])!;
            Assert.Empty(result.Cast<object>().ToArray());
        }
    }

    [AvaloniaFact]
    public void VisualCapture_current_review_keeps_disabled_fields_readable_at_small_window()
    {
        var publishing=ExportUploadTests.Publishing(new ExportUploadTests.FakePinning(false));
        using var vm=new ItemMetadataDialogViewModel("set",null,new ReviewDialogs(),new DeferredFolder(),new ImageBridge(),publishing)
        {Page=4,Upload=true};
        var view=new ItemMetadataDialogView{DataContext=vm};
        void ScrollTo(string name)
        {
            var field=view.GetVisualDescendants().OfType<TextBox>().Single(t=>t.PlaceholderText==name);
            Assert.False(field.IsEffectivelyEnabled);
            var scroll=field.GetVisualAncestors().OfType<ScrollViewer>().First();
            scroll.Offset=new Vector(0,Math.Max(0,scroll.Offset.Y+field.TranslatePoint(new Point(),scroll)!.Value.Y-25));
            Dispatcher.UIThread.RunJobs();
        }
        Capture(view,"disabled-upload",()=>ScrollTo("Image base URI"));
        Capture(view,"disabled-profile",()=>ScrollTo("Optional path"));
    }

    [AvaloniaFact]
    public void Metadata_header_baselines_match_and_writer_button_geometry_is_stable()
    {
        using var vm=new ItemMetadataDialogViewModel("set",null,new ReviewDialogs(),new DeferredFolder(),new ImageBridge()) { Page=4 };
        var view=new ItemMetadataDialogView { DataContext=vm };
        var w=new Window{Content=view,Width=1047,Height=526,RequestedThemeVariant=ThemeVariant.Dark};
        try
        {
            w.Show();Dispatcher.UIThread.RunJobs();
            var texts=view.GetVisualDescendants().OfType<TextBlock>().Where(t=>t.Text is "Item metadata" or "set" or "PRIVATE WORKSPACE").Take(3).ToArray();
            Assert.Equal(3,texts.Length);
            var baselines=texts.Select(t=>t.TranslatePoint(new Point(0,t.Padding.Top+t.TextLayout.Baseline),w)!.Value.Y).ToArray();
            Assert.True(baselines.Max()-baselines.Min()<=1.25,string.Join(", ",baselines));
            var approve=view.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"Approve and write"));
            var before=approve.Bounds;
            vm.Upload=true;Dispatcher.UIThread.RunJobs();
            Assert.Equal(before,approve.Bounds);
        }
        finally { w.Close(); }
    }

    private static void CaptureExportControls(ItemMetadataDialogViewModel vm,string label)
    {
        foreach(var theme in new[]{ThemeVariant.Light,ThemeVariant.Dark})
        {
            var view=new ItemMetadataDialogView {DataContext=vm};
            var window=new Window{Content=view,Width=1047,Height=526,RequestedThemeVariant=theme};
            try
            {
                window.Show();Dispatcher.UIThread.RunJobs();
                var controls=view.GetVisualDescendants().OfType<CheckBox>();
                var watermark=controls.Single(x=>Equals(x.Content,"Number watermark"));
                var scroll=watermark.GetVisualAncestors().OfType<ScrollViewer>().First();
                scroll.Offset=new Avalonia.Vector(0,Math.Max(0,watermark.TranslatePoint(new Avalonia.Point(),scroll)!.Value.Y-70));
                Dispatcher.UIThread.RunJobs();
                Assert.True(watermark.Focus());
                window.KeyPressQwerty(PhysicalKey.Tab,RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Tab,RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                var corner=view.GetVisualDescendants().OfType<ComboBox>().Single(c=>ReferenceEquals(c.ItemsSource,vm.WatermarkCorners));
                Assert.True(corner.IsKeyboardFocusWithin);
                var approve=view.GetVisualDescendants().OfType<Button>().First(x=>Equals(x.Content,vm.WriteLabel));
                Assert.True(approve.IsVisible && approve.IsEnabled);
                Assert.True(approve.Focus());
                var dir=Environment.GetEnvironmentVariable("NFTY_CAPTURE_DIR");
                if(Environment.GetEnvironmentVariable("NFTY_CAPTURE") is not null && dir is not null)
                {
                    using var frame=window.CaptureRenderedFrame()!;
                    frame.Save(Path.Combine(dir,$"recovery-{theme.Key}-{label}.png"),PngBitmapEncoderOptions.Default);
                }
            }
            finally {window.Close();}
        }
    }

    private static void Capture(Control view,string name,Action? setup=null)
    {
        var dir=Environment.GetEnvironmentVariable("NFTY_CAPTURE_DIR");
        if (Environment.GetEnvironmentVariable("NFTY_CAPTURE") is null || dir is null) return;
        Directory.CreateDirectory(dir);
        foreach(var theme in new[]{ThemeVariant.Light,ThemeVariant.Dark})
        {
            var win=new Window { Content=view,Width=1047,Height=526,RequestedThemeVariant=theme };
            try
            {
                win.Show();setup?.Invoke();Dispatcher.UIThread.RunJobs();
                using var frame=win.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(dir,$"recovery-{theme.Key}-{name}.png"),PngBitmapEncoderOptions.Default);
            }
            finally { win.Content=null;win.Close(); }
        }
    }
}
