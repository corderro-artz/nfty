using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Nfty.Model;

namespace Nfty.App.Tests;

/// <summary>Drive the same saved-source, verified-reader and reviewed-projection APIs as an artist.
/// An ephemeral source is never placed inside the Set, and never substitutes for a specified source.</summary>
internal static class CurrentSetFixtures
{
    public static string FreshDestination(string prefix = "nfty-app-set-") =>
        Path.Combine(Directory.CreateTempSubdirectory(prefix).FullName, "set");

    internal sealed class FolderSequence(params string[] paths):IFilePickerService
    {
        private readonly Queue<string> _paths=new(paths);
        public Task<string?> OpenFileAsync(string title,params string[] types)=>Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title,string suffix)=>Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title)=>Task.FromResult<string?>(_paths.Dequeue());
    }

    // A real immutable source outside every selected output folder.
    internal sealed class SavedSource : IDisposable
    {
        private readonly DirectoryInfo _root=Directory.CreateTempSubdirectory("nfty-app-source-");
        public string FileName { get; }
        public SavedSource(LoadedCookBook book)
        {
            FileName=Path.Combine(_root.FullName,"source.cbk");
            CookBookArchive.WriteForNativeItems(FileName,book);
        }
        public void Dispose()=>_root.Delete(true);
    }

    public static void Cook(LoadedCookBook book, GenerateOptions options, string destination, bool models = false)
    {
        string path = Path.Combine(Path.GetDirectoryName(destination)!, Guid.NewGuid().ToString("N") + ".cbk");
        try
        {
            CookBookArchive.WriteForNativeItems(path, book);
            SetWriter.CookCurrent(path, options, destination,
                modelerFactory: models ? (source, _) => new SetModeler(source, new RiseOptions()) : null);
        }
        finally { File.Delete(path); }
    }

    public static void Tiny(GenerateOptions options, string destination)
    {
        using var book = CoreTestBook.Tiny();
        Cook(book, options, destination);
    }

    // The staged HTTP protocol still has a historical wire shape. Use the exact committed witness,
    // never an ordinary current Set or a new legacy writer. These helpers are for fake transport only.
    public static string ProtocolFixture(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "nfty.sln")))
                return Path.Combine([d.FullName, "tests", .. parts]);
        throw new DirectoryNotFoundException("NFTY test fixture root not found.");
    }

    public static byte[] PrecutoverBytes()
    {
        byte[] bytes = File.ReadAllBytes(ProtocolFixture("contracts", "community-precutover", "v4-vaporpets-3.set"));
        Xunit.Assert.Equal("72286c7bed59459dab93635297c7d196a00c41b44e0b6bafeeb667661f7a726d",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        return bytes;
    }

    public static async Task<Nfty.App.Viewer.GallerySubject> OpenCritique(string file, string passphrase)
    {
        var dialogs = new ArchiveGalleryTests.Scripted(passphrase) { PublicCritique = true };
        var result = await Nfty.App.Viewer.ViewerOpener.OpenAsync(file, dialogs);
        Xunit.Assert.Empty(dialogs.Errors);
        return Xunit.Assert.IsType<Nfty.App.Viewer.GallerySubject>(result);
    }

    public static async Task<string> SealCritique(string directory, string passphrase, string? note = null)
    {
        string file = Path.Combine(Directory.CreateTempSubdirectory("nfty-app-critique-").FullName, "review.tin");
        var plan = await SetExporter.PlanCurrentAsync(directory,
            new(NativePackage.SealedCritique, new(PublicTarget.OpenSea), file) { SealNote = note });
        return await SetExporter.CommitCurrentAsync(plan, plan.Approve(plan.DisclosureDigest), passphrase);
    }
}


// Each review opens real current bytes; the picker returns only destinations under a fresh test root.
// The card, plan, byte disclosure, approval, cancellation and rendered controls are the real ones.
internal sealed class PublicationRig : IFilePickerService, IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("nfty-app-publication-");
    internal string Root => _root.FullName;
    internal string Book => Path.Combine(Root, "source.cbk");
    internal string Source => Path.Combine(Root, "set");
    internal string Out => Path.Combine(Root, "out");
    internal string? SelectedBook { get; set; }
    internal int FolderPicks { get; private set; }
    internal int FilePicks { get; private set; }
    internal bool CancelDestination { get; set; }
    internal string Output => Vm.Packed || Vm.IsSeal
        ? Path.Combine(Out, Vm.IsSeal ? "result.tin" : "result.zip") : Path.Combine(Out, Vm.Package.ToString());
    private readonly LoadedSet _verified;
    internal ItemMetadataDialogViewModel Vm { get; }

    private sealed class ReviewDialogs : IDialogService
    {
        public ViewModelBase? Active { get; private set; }
        public event Action? Changed;
        public Task<TResult?> ShowAsync<TResult>(ViewModelBase dialog)
        {
            Active=dialog;Changed?.Invoke();
            // This fixture deliberately approves disclosing its own, matching, locally authored CBK.
            if(dialog is ConfirmDialogViewModel && typeof(TResult)==typeof(bool))
                return Task.FromResult((TResult?)(object)true);
            return Task.FromResult<TResult?>(default);
        }
        public void Close(object? result){ Active=null;Changed?.Invoke(); }
    }

    internal PublicationRig(bool models = false, IPublishingSettings? publishing = null, IDialogService? dialogs = null, bool rich = false)
    {
        if (rich)
        {
            string root = Path.GetDirectoryName(Path.GetDirectoryName(CurrentSetFixtures.ProtocolFixture("fixtures"))!)!;
            File.Copy(Path.Combine(root, "samples", "Nfty.ItemReader.Sample", "data", "hardware.cbk"), Book);
        }
        else
        {
            using var book = RiseFixtures.ChestBook(withPine:true, withGhost:false);
            CookBookArchive.WriteForNativeItems(Book, book);
        }
        SetWriter.CookCurrent(Book, new GenerateOptions(3, "publication", RecipeId:rich ? "gpu" : null, EnforceUniqueDna:false), Source,
            modelerFactory: models ? (b, _) => new SetModeler(b, new RiseOptions()) : null);
        Directory.CreateDirectory(Out);
        _verified = SetReader.ReadCurrent(Source);
        Vm = new ItemMetadataDialogViewModel(_verified.SourceDirectory, null, dialogs ?? new ReviewDialogs(),
            this, new ImageBridge(), publishing, _verified.Manifest.Name, _verified.Manifest.CookbookSha256,
            _verified.CookbookSearchDirectory) { Page = 4 };
    }

    public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult(SelectedBook);
    public Task<string?> SaveFileAsync(string title, string extension)
    {
        ++FilePicks; return Task.FromResult<string?>(CancelDestination ? null : Path.Combine(Out, "result" + extension));
    }
    public Task<string?> PickFolderAsync(string title)
    {
        ++FolderPicks; return Task.FromResult<string?>(CancelDestination ? null : Out);
    }

    internal async Task Review()
    {
        await Vm.ReviewCommand.ExecuteAsync(null);
        Xunit.Assert.True(Vm.Reviewed, Vm.Status);
        Xunit.Assert.NotEmpty(Vm.Entries);
        Xunit.Assert.False(Path.Exists(Output));
    }
    internal async Task Reject()
    {
        await Vm.ReviewCommand.ExecuteAsync(null);
        Xunit.Assert.False(Vm.Reviewed, Vm.Status);
        Xunit.Assert.Empty(Vm.Entries);
        Xunit.Assert.False(Path.Exists(Output));
    }
    internal (Window Window, Nfty.App.Views.ItemMetadataDialogView View) Show(double width = 850, double height = 560)
    {
        var view = new Nfty.App.Views.ItemMetadataDialogView { DataContext = Vm };
        var window = new Window { Content=view, Width=width, Height=height };
        window.Show(); Dispatcher.UIThread.RunJobs(); return (window,view);
    }
    public void Dispose() { Vm.Dispose(); _verified.Dispose(); _root.Delete(true); }
}
