using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Output;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>Extending a selected working Set writes a new checked copy without changing its source.</summary>
public class CookExtendTests
{
    private sealed class NoReveal : IFolderRevealer { public void Reveal(string path) { } }

    private static CookDialogViewModel Cook(LoadedCookBook book,string dir,params string[] folders)
    {
        var source=Path.Combine(dir,"source.cbk");
        if(!File.Exists(source))CookBookArchive.WriteForNativeItems(source,book);
        return new(book,new CurrentSetFixtures.FolderSequence(folders.Length==0?[dir]:folders),new NoReveal(),
            new CookToExportJourneyTests.PathDialogs(true),sourcePath:source);
    }

    private static Dictionary<string,byte[]> Contents(string folder) =>
        Directory.GetFiles(folder,"*",SearchOption.AllDirectories).ToDictionary(f=>Path.GetRelativePath(folder,f),File.ReadAllBytes);
    private static void Unchanged(string folder,Dictionary<string,byte[]> original)
    {
        var actual=Contents(folder);
        Assert.Equal(original.Keys.Order(),actual.Keys.Order());
        foreach(var entry in original)Assert.Equal(entry.Value,actual[entry.Key]);
    }

    [AvaloniaFact]
    public async Task A_second_cook_adds_to_the_set_instead_of_overwriting_it()
    {
        var dir=Directory.CreateTempSubdirectory("nfty-app-extend-");
        try
        {
            using var book=ExplorerViewModelTests.TwoRecipeBook();
            var first=Cook(book,dir.FullName);first.Count=1;first.Seed="seed-a";await first.CookCommand.ExecuteAsync(null);
            Assert.True(first.IsDone);Assert.False(first.IsExtending);
            string source=first.OutputPath!;var before=Contents(source);
            using var original=SetReader.ReadCurrent(source);var row=Assert.Single(original.Items);
            var second=Cook(book,dir.FullName,source,dir.FullName);
            second.Count=1;second.Seed="seed-b";await second.CookCommand.ExecuteAsync(null);
            Assert.True(second.IsDone);Assert.True(second.IsExtending);Assert.NotEqual(source,second.OutputPath);
            Unchanged(source,before);using var extended=SetReader.ReadCurrent(second.OutputPath!);
            Assert.Equal(2,extended.Items.Count);Assert.Equal(2,extended.Items.Select(x=>x.Dna).Distinct().Count());
            Assert.Equal(row.Dna,extended.Items[0].Dna);Assert.Equal(row.Number,extended.Items[0].Number);
            Assert.Equal(File.ReadAllBytes(row.ImagePath),File.ReadAllBytes(extended.Items[0].ImagePath));
        }
        finally {dir.Delete(true);}
    }

    [AvaloniaFact]
    public async Task Extending_numbers_the_new_assets_after_the_existing_ones()
    {
        var dir=Directory.CreateTempSubdirectory("nfty-app-number-");
        try
        {
            using var book=ExplorerViewModelTests.TwoRecipeBook();
            var first=Cook(book,dir.FullName);first.Count=1;first.Seed="s1";await first.CookCommand.ExecuteAsync(null);
            Assert.True(first.IsDone);var source=first.OutputPath!;var before=Contents(source);
            var second=Cook(book,dir.FullName,source,dir.FullName);second.Count=1;second.Seed="s2";
            await second.CookCommand.ExecuteAsync(null);
            Assert.True(second.IsDone);Assert.Contains("+1",second.ResultText);Assert.Contains("2 total",second.ResultText);
            Assert.Contains("1 asset ",second.ResultText);Unchanged(source,before);
            using var result=SetReader.ReadCurrent(second.OutputPath!);Assert.Equal(new[]{1,2},result.Items.Select(x=>x.Number));
            Assert.Equal(new[]{"0001.json","0002.json"},Directory.GetFiles(Path.Combine(second.OutputPath!,"nfty"),"*.json")
                .Select(Path.GetFileName).Order(StringComparer.Ordinal));
        }
        finally {dir.Delete(true);}
    }

    [AvaloniaFact]
    public async Task A_first_cook_into_an_empty_folder_is_not_reported_as_an_extend()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var book = ExplorerViewModelTests.TwoRecipeBook();
            var vm = Cook(book, dir);
            vm.Count = 1; vm.Seed = "only";
            await vm.CookCommand.ExecuteAsync(null);

            Assert.True(vm.IsDone);
            Assert.Equal(Path.Combine(dir,"items"),vm.OutputPath);
            using var actual=SetReader.ReadCurrent(vm.OutputPath!);
            Assert.Equal(1,Assert.Single(actual.Items).Number);
            Assert.False(File.Exists(SetLayout.ManifestPath(dir)));
            Assert.False(vm.IsExtending);
            Assert.DoesNotContain("+", vm.ResultText);
            Assert.DoesNotContain("total", vm.ResultText);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
