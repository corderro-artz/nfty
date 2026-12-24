using System.IO;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Output;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>The current format allows extending only the exact original source, into a new copy.</summary>
public class CookProvenanceTests
{
    private sealed class NoReveal : IFolderRevealer { public void Reveal(string path) { } }

    /// <summary>Writes the book to disk and reads it back, so it carries the hash of its own file.</summary>
    private static LoadedCookBook FromFile(string dir, string file, string? renamedTo = null)
    {
        using var src = CookDialogModelsTests.Book(variants:4);
        var manifest = renamedTo is null ? src.Manifest : src.Manifest with { Name = renamedTo };
        var path = Path.Combine(dir, file);
        CookBookArchive.Write(path, manifest, src.Recipes);
        return CookBookArchive.Read(path);
    }

    private static async Task<(CookDialogViewModel Vm,CookToExportJourneyTests.PathDialogs Dialogs)> CookInto(
        LoadedCookBook book,string source,string root,bool extend=false)
    {
        var picker=extend?new CurrentSetFixtures.FolderSequence(Path.Combine(root,"items"),root):new CurrentSetFixtures.FolderSequence(root);
        var dialogs=new CookToExportJourneyTests.PathDialogs(true);
        var vm=new CookDialogViewModel(book,picker,new NoReveal(),dialogs,sourcePath:source)
            {Count=2,Seed=extend?"second":"first",Unlimited=false};
        await vm.ScanTask;await vm.CookCommand.ExecuteAsync(null);
        return(vm,dialogs);
    }

    [AvaloniaFact]
    public async Task Extending_with_a_different_book_refuses_and_keeps_the_original_bytes()
    {
        var root=Directory.CreateTempSubdirectory("nfty-provenance-");
        try
        {
            using var original=FromFile(root.FullName,"a.cbk");using var edited=FromFile(root.FullName,"b.cbk","Edited");
            Assert.NotEqual(original.SourceSha256,edited.SourceSha256);
            var(first,_)=await CookInto(original,Path.Combine(root.FullName,"a.cbk"),root.FullName);
            Assert.True(first.IsDone);var old=first.OutputPath!;
            var before=Directory.GetFiles(old,"*",SearchOption.AllDirectories).ToDictionary(f=>f,File.ReadAllBytes);
            var(vm,dialogs)=await CookInto(edited,Path.Combine(root.FullName,"b.cbk"),root.FullName,true);
            Assert.True(vm.IsExtending);Assert.False(vm.IsDone);var error=Assert.IsType<ErrorDialogViewModel>(dialogs.Active);
            Assert.False(string.IsNullOrWhiteSpace(error.Message));Assert.False(Directory.Exists(old+"-extended"));
            Assert.Equal(before.Keys.Order(),Directory.GetFiles(old,"*",SearchOption.AllDirectories).Order());
            foreach(var pair in before)Assert.Equal(pair.Value,File.ReadAllBytes(pair.Key));
            using var set=SetReader.ReadCurrent(old);Assert.Equal(2,set.Items.Count);
        }finally{root.Delete(true);}
    }

    [AvaloniaFact]
    public async Task Extending_over_the_same_book_says_nothing()
    {
        var root=Directory.CreateTempSubdirectory("nfty-provenance-");
        try
        {
            using var book=FromFile(root.FullName,"a.cbk");var path=Path.Combine(root.FullName,"a.cbk");
            var(first,_)=await CookInto(book,path,root.FullName);Assert.True(first.IsDone);
            var(vm,_)=await CookInto(book,path,root.FullName,true);Assert.True(vm.IsDone);Assert.True(vm.IsExtending);
            Assert.Equal("",vm.ProvenanceWarning);Assert.False(vm.ProvenanceShown);
            var summary=await SetReader.SummarizeCurrentAsync(vm.OutputPath!);
            Assert.Equal(4,summary.Dnas.Count);Assert.Equal(4,summary.Dnas.Distinct(StringComparer.Ordinal).Count());
            using var set=SetReader.ReadCurrent(vm.OutputPath!);Assert.Equal(summary.Dnas,set.Items.Select(i=>i.Dna));
            using var original=SetReader.ReadCurrent(first.OutputPath!);Assert.Equal(2,original.Items.Count);
        }finally{root.Delete(true);}
    }

    [AvaloniaFact]
    public async Task A_fresh_cook_never_warns()
    {
        var root=Directory.CreateTempSubdirectory("nfty-provenance-");
        try
        {
            using var book=FromFile(root.FullName,"a.cbk");
            var(vm,_)=await CookInto(book,Path.Combine(root.FullName,"a.cbk"),root.FullName);
            Assert.True(vm.IsDone);Assert.False(vm.IsExtending);Assert.Equal("",vm.ProvenanceWarning);
            using var set=SetReader.ReadCurrent(vm.OutputPath!);Assert.Equal(book.SourceSha256,set.Manifest.CookbookSha256);
        }finally{root.Delete(true);}
    }
}
