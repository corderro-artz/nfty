using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// The export dialog's two remaining lies: a preset that stopped being lit for the wrong reason,
/// and a "source CookBook" the screen could not find.
/// </summary>
public class ExportPresetAndBookTests
{
    [AvaloniaFact]
    public async Task Changing_the_shape_does_not_change_the_preset_but_revokes_approval()
    {
        using var r=new PublicationRig();await r.Review();r.Vm.Packed=true;
        Assert.False(r.Vm.Reviewed);Assert.Equal(NativePackage.Marketplace,r.Vm.Package);await r.Review();
        Assert.Contains("result.zip",r.Vm.Disclosure);
    }

    [AvaloniaFact]
    public async Task Unticking_a_content_box_revokes_the_existing_package_receipt()
    {
        using var r=new PublicationRig();await r.Review();r.Vm.IncludeCollection=false;Assert.False(r.Vm.Reviewed);
        await r.Review();Assert.DoesNotContain("collection.json",r.Vm.Entries);
    }

    [AvaloniaFact]
    public async Task Every_preset_is_told_apart_by_its_own_review_even_if_members_overlap()
    {
        using var r=new PublicationRig(models:true,rich:true);
        var disclosures = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach(var mode in r.Vm.Packages)
        {
            r.Vm.Package=mode;r.SelectedBook=r.Book;r.Vm.Password="sample-critique-password";r.Vm.ConfirmPassword=r.Vm.Password;
            if(mode==NativePackage.Standalone) r.Vm.Single=true; else r.Vm.Single=false;
            await r.Review();Assert.True(disclosures.Add(r.Vm.Disclosure),mode.ToString());
        }
    }

    [AvaloniaFact]
    public async Task Full_project_keeps_the_original_source_when_a_single_archive_is_chosen()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.FullProject;r.SelectedBook=r.Book;r.Vm.Packed=true;
        await r.Review();Assert.Contains(r.Vm.Entries,x=>x.EndsWith(".cbk",StringComparison.Ordinal));Assert.Contains("set.json",r.Vm.Entries);
        await r.Vm.ExportCommand.ExecuteAsync(null);Assert.True(File.Exists(r.Output),r.Vm.Status);
        using var archive=System.IO.Compression.ZipFile.OpenRead(r.Output);
        var cbk=Assert.Single(archive.Entries,e=>e.Name.EndsWith(".cbk"));
        using var input=cbk.Open();using var actual=new MemoryStream();input.CopyTo(actual);Assert.Equal(File.ReadAllBytes(r.Book),actual.ToArray());
    }

    [AvaloniaFact]
    public async Task Choosing_folder_really_writes_a_new_directory()
    {
        using var r=new PublicationRig();r.Vm.Packed=false;await r.Review();
        Assert.Equal(1,r.FolderPicks);Assert.Equal(0,r.FilePicks);await r.Vm.ExportCommand.ExecuteAsync(null);
        Assert.True(Directory.Exists(r.Output));Assert.True(File.Exists(Path.Combine(r.Output,"collection.json")));
    }

    [AvaloniaFact]
    public async Task The_source_book_is_verified_against_the_hash_the_set_recorded()
    {
        using var r=new PublicationRig();r.SelectedBook=r.Book;r.Vm.Package=NativePackage.FullProject;await r.Review();
        using var opened=SetReader.ReadCurrent(r.Source);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(r.Book))),opened.Manifest.CookbookSha256);
        Assert.Contains(r.Vm.Entries,x=>x.EndsWith(".cbk"));
    }

    [AvaloniaFact]
    public async Task A_book_next_to_the_set_is_found_by_verified_hash_not_merely_filename()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.FullProject;r.SelectedBook=null;
        await r.Review();Assert.Contains(r.Vm.Entries,x=>x.EndsWith(".cbk"));
    }

    [AvaloniaFact]
    public async Task A_different_book_is_not_accepted_even_if_the_artist_names_it()
    {
        using var r=new PublicationRig();File.Move(r.Book,Path.Combine(r.Out,"original.bin"));
        using(var wrong=CoreTestBook.Tiny())CookBookArchive.WriteForNativeItems(r.Book,wrong);
        r.SelectedBook=r.Book;r.Vm.Package=NativePackage.FullProject;await r.Reject();
    }

    [AvaloniaFact]
    public async Task A_source_with_the_right_name_but_changed_bytes_reports_refusal_and_leaves_the_input_intact()
    {
        using var r=new PublicationRig();string manifest=SetLayout.ManifestPath(r.Source);var saved=File.ReadAllBytes(manifest);
        File.WriteAllText(r.Book,"not a matching archive");r.SelectedBook=r.Book;r.Vm.Package=NativePackage.FullProject;
        await r.Reject();Assert.NotEmpty(r.Vm.Status);Assert.Equal(saved,File.ReadAllBytes(manifest));
    }

    [AvaloniaFact]
    public async Task Missing_provenance_is_an_explicit_refusal_instead_of_silently_attaching_a_book()
    {
        using var r=new PublicationRig();string manifest=SetLayout.ManifestPath(r.Source);
        var json=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();json.Remove("cookbookSha256");File.WriteAllText(manifest,json.ToJsonString());
        r.Vm.Source=r.Source; // Explicitly reopen the now-invalid input, not the prior verified snapshot.
        r.Vm.Package=NativePackage.FullProject;r.SelectedBook=r.Book;await r.Reject();
        Assert.DoesNotContain(r.Vm.Entries,x=>x.EndsWith(".cbk"));Assert.Empty(Directory.GetFileSystemEntries(r.Out));
    }
}
