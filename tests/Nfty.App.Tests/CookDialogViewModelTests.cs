using System.IO;
using Avalonia.Headless.XUnit;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Output;
using Xunit;

namespace Nfty.App.Tests;

public class CookDialogViewModelTests
{
    private sealed class FolderPicker : IFilePickerService
    {
        private string? _folder;
        public void SetFolder(string? path)=>_folder=path;
        public FolderPicker(string? folder) => _folder = folder;
        public Task<string?> OpenFileAsync(string t, params string[] e) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string t, string e) => Task.FromResult<string?>(null);
        public int FolderPicks { get; private set; }
        public Task<string?> PickFolderAsync(string t) { FolderPicks++; return Task.FromResult(_folder); }
    }
    private sealed class RecordingRevealer : IFolderRevealer
    { public string? Revealed; public void Reveal(string p) => Revealed = p; }

    private sealed class CookFixture(bool cancel = false) : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("nfty-app-cook-card-");
        private readonly LoadedCookBook _book = ExplorerViewModelTests.TwoRecipeBook();
        public string Parent => _root.FullName;
        public string Child => Path.Combine(Parent,"items");
        public string Source => Path.Combine(Parent,"source.cbk");
        public FolderPicker Picker { get; } = new(null);
        public RecordingRevealer Revealer { get; } = new();
        public FakeDialogs Dialogs { get; } = new();
        public CookDialogViewModel Open()
        {
            CookBookArchive.WriteForNativeItems(Source,_book);
            Picker.SetFolder(cancel ? null : Parent);
            return new CookDialogViewModel(_book,Picker,Revealer,Dialogs,sourcePath:Source)
            { Count=2, Seed="seed1" };
        }
        public void Dispose(){_book.Dispose();_root.Delete(true);}
    }
    [AvaloniaFact]
    public async Task Cook_writes_a_set_to_the_chosen_folder()
    {
        using var f=new CookFixture();var vm=f.Open();vm.Pack=false;
        await vm.CookCommand.ExecuteAsync(null);
        Assert.True(vm.IsDone);Assert.Equal(1,f.Picker.FolderPicks);
        Assert.True(File.Exists(SetLayout.ManifestPath(f.Child)));Assert.False(File.Exists(SetLayout.ManifestPath(f.Parent)));
        using var set=SetReader.ReadCurrent(f.Child);Assert.Equal(2,set.Items.Count);
        Assert.Equal(f.Child,vm.OutputPath);Assert.Contains("2",vm.ResultText);
    }
    [AvaloniaFact]
    public async Task Pack_puts_the_set_archive_in_the_folder_the_user_chose()
    {
        using var f=new CookFixture();var vm=f.Open();vm.Pack=true;
        await vm.CookCommand.ExecuteAsync(null);Assert.True(vm.IsDone);
        vm.RevealCommand.Execute(null);Assert.Equal(f.Child,f.Revealer.Revealed);
        string file=f.Child+".set";Assert.Equal(f.Parent,Path.GetDirectoryName(file));
        using var archive=SetReader.ReadCurrent(file);using var folder=SetReader.ReadCurrent(f.Child);
        Assert.Equal(folder.Items.Select(x=>x.Dna),archive.Items.Select(x=>x.Dna));
        Assert.Equal(2,archive.Items.Count);Assert.False(File.Exists(f.Parent+".set"));
    }
    [AvaloniaFact]
    public async Task Canceled_pick_does_nothing()
    {
        using var f=new CookFixture(cancel:true);var vm=f.Open();
        await vm.CookCommand.ExecuteAsync(null);
        Assert.Equal(1,f.Picker.FolderPicks);Assert.False(vm.IsDone);Assert.False(vm.IsRunning);
        Assert.False(Directory.Exists(f.Child));Assert.True(File.Exists(f.Source));
    }
    [AvaloniaFact]
    public async Task Too_large_count_surfaces_an_error_dialog()
    {
        using var f=new CookFixture();var vm=f.Open();vm.Count=100000;vm.Pack=false;
        await vm.CookCommand.ExecuteAsync(null);
        Assert.Equal(1,f.Picker.FolderPicks);Assert.False(vm.IsDone);Assert.False(vm.IsRunning);
        var error=Assert.IsType<ErrorDialogViewModel>(f.Dialogs.Active);
        Assert.Equal("Cook failed",error.Title);Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.False(Directory.Exists(f.Child));Assert.True(File.Exists(f.Source));
    }
}
