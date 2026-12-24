using System.IO.Compression;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>The current release writes from a verified disclosure, never directly from checkbox state.</summary>
public class ExportDialogTests
{
    private const string Pass = "local-only-critique-password";

    [AvaloniaFact]
    public async Task The_manifest_names_what_the_engine_would_actually_write()
    {
        using var r=new PublicationRig(rich:true); await r.Review();
        var expected=await SetExporter.PlanCurrentAsync(r.Source,new(NativePackage.Marketplace,new(PublicTarget.OpenSea),r.Output));
        Assert.Equal(expected.Entries.Select(e=>e.Name),r.Vm.Entries);
        Assert.Contains(expected.DisclosureDigest,r.Vm.Disclosure);
        Assert.EndsWith(System.Text.Encoding.UTF8.GetString(expected.ReadEntry(r.Vm.Entry!)),r.Vm.Content);
        Assert.DoesNotContain("lengthMm",r.Vm.Content,StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Unticking_a_box_removes_its_directory_on_the_next_review()
    {
        using var r=new PublicationRig(models:true); await r.Review();
        Assert.Contains(r.Vm.Entries,p=>p.StartsWith("models/"));
        r.Vm.IncludeModels=false; Assert.Empty(r.Vm.Entries);
        await r.Review(); Assert.DoesNotContain(r.Vm.Entries,p=>p.StartsWith("models/"));
    }

    [AvaloniaFact]
    public async Task Every_change_to_disclosed_inputs_revokes_approval_and_clears_old_bytes()
    {
        foreach (Action<ItemMetadataDialogViewModel> change in new Action<ItemMetadataDialogViewModel>[] {
            v=>v.Number="2", v=>v.Single=true, v=>v.Target=PublicTarget.Erc721, v=>v.IncludeModels=false,
            v=>v.IncludeCollection=false, v=>v.Images="ipfs://image/", v=>v.Models="ipfs://model/",
            v=>v.Tokens="ipfs://tokens/",v=>v.Packed=true,v=>v.BareNames=true,v=>v.ZeroBased=true,
            v=>v.Release=true,v=>v.Package=NativePackage.GamePack,v=>v.Source="different",
            v=>v.TraitNames="Tier",v=>v.CollectionLink="https://example.test/",v=>v.Royalty="4",v=>v.Units=true })
        {
            using var r=new PublicationRig(); await r.Review();
            change(r.Vm);Assert.False(r.Vm.Reviewed);Assert.Empty(r.Vm.Content);Assert.Empty(r.Vm.Entries);
            await r.Vm.ExportCommand.ExecuteAsync(null);Assert.Empty(Directory.GetFileSystemEntries(r.Out));
        }
    }

    [AvaloniaFact]
    public void The_rendered_package_selector_offers_every_Core_preset()
    {
        using var r=new PublicationRig();var (w,view)=r.Show();
        try
        {
            var selector=view.GetVisualDescendants().OfType<ComboBox>().Single(c=>ReferenceEquals(c.ItemsSource,r.Vm.Packages));
            Assert.Equal(Enum.GetValues<NativePackage>(),selector.Items.Cast<NativePackage>());
        }
        finally {w.Close();}
    }

    [AvaloniaFact]
    public async Task Applying_a_preset_determines_the_disclosed_contents()
    {
        using var r=new PublicationRig(models:true);
        r.Vm.Package=NativePackage.ImagesOnly; await r.Review();
        Assert.All(r.Vm.Entries,e=>Assert.StartsWith("images/",e));
        r.Vm.Package=NativePackage.ModelsOnly;await r.Review();Assert.All(r.Vm.Entries,e=>Assert.StartsWith("models/",e));
        r.Vm.Package=NativePackage.Marketplace;await r.Review();
        Assert.Contains("metadata/1",r.Vm.Entries);Assert.Contains("models/1.glb",r.Vm.Entries);
    }

    [AvaloniaFact]
    public async Task A_changed_custom_option_cannot_use_the_original_preset_receipt()
    {
        using var r=new PublicationRig();await r.Review();string before=r.Vm.Disclosure;
        r.Vm.BareNames=true;Assert.False(r.Vm.Reviewed);await r.Review();Assert.NotEqual(before,r.Vm.Disclosure);
        Assert.Contains("metadata/1",r.Vm.Entries);Assert.DoesNotContain("metadata/0001.json",r.Vm.Entries);
    }

    [AvaloniaFact]
    public async Task Sealing_forces_a_single_file_even_if_folder_was_selected()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;
        r.Vm.Password=Pass;r.Vm.ConfirmPassword=r.Vm.Password; r.Vm.Packed=false; await r.Review();
        Assert.Equal(1,r.FilePicks);Assert.Equal(0,r.FolderPicks);
        Assert.Contains("result.tin",r.Vm.Disclosure);
    }

    [AvaloniaFact]
    public async Task A_short_sealing_passphrase_writes_nothing_and_explains_why()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;r.Vm.Password="short";r.Vm.ConfirmPassword=r.Vm.Password;
        await r.Vm.ReviewCommand.ExecuteAsync(null);
        await r.Vm.ExportCommand.ExecuteAsync(null);
        Assert.False(File.Exists(r.Output));Assert.False(r.Vm.Reviewed);
        Assert.Contains("passphrase",r.Vm.Status,StringComparison.OrdinalIgnoreCase);
        r.Vm.Password=Pass;r.Vm.ConfirmPassword=Pass+"x";await r.Reject();
        Assert.Contains("match",r.Vm.Status,StringComparison.OrdinalIgnoreCase);
        r.Vm.ConfirmPassword=Pass;await r.Review();
    }

    [AvaloniaFact]
    public async Task The_seal_and_destination_are_visible_in_the_disclosure_before_approval()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;r.Vm.Password=Pass;r.Vm.ConfirmPassword=r.Vm.Password;await r.Review();
        Assert.Contains("seal",r.Vm.Disclosure,StringComparison.OrdinalIgnoreCase);
        Assert.Contains(r.Output,r.Vm.Disclosure);Assert.DoesNotContain(Pass,r.Vm.Disclosure);
    }

    [AvaloniaFact]
    public async Task Public_receipt_discloses_renamed_media_and_excludes_private_rows()
    {
        using var r=new PublicationRig(models:true);r.Vm.BareNames=true;r.Vm.ZeroBased=true;await r.Review();
        Assert.Contains("images/0.png",r.Vm.Entries);Assert.Contains("models/0.glb",r.Vm.Entries);
        Assert.Contains("metadata/0",r.Vm.Entries);
        Assert.DoesNotContain(r.Vm.Entries,e=>e.StartsWith("nfty/")||e.EndsWith(".cbk")||e=="set.json");
    }

    [AvaloniaFact]
    public async Task A_canceled_full_project_source_picker_cannot_authorize_an_unmatched_book()
    {
        using var r=new PublicationRig(); File.Move(r.Book,Path.Combine(r.Out,"not-neighbor.tmp"));
        r.Vm.Package=NativePackage.FullProject;r.SelectedBook=null;await r.Reject();
        await r.Vm.ExportCommand.ExecuteAsync(null);Assert.False(Directory.Exists(r.Output));
    }

    [AvaloniaFact]
    public async Task Export_writes_exactly_the_files_and_bytes_reviewed()
    {
        using var r=new PublicationRig();await r.Review();
        string token=r.Vm.Entry!,preview=r.Vm.Content;var inventory=r.Vm.Entries.ToArray();
        await r.Vm.ExportCommand.ExecuteAsync(null);
        Assert.Equal(inventory.Order(),Directory.GetFiles(r.Output,"*",SearchOption.AllDirectories)
            .Select(f=>Path.GetRelativePath(r.Output,f).Replace('\\','/')).Order());
        Assert.EndsWith(File.ReadAllText(Path.Combine(r.Output,token)),preview);
        Assert.False(r.Vm.Reviewed);
    }

    [AvaloniaFact]
    public async Task A_sealed_export_reopens_with_its_password_as_public_display_only()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;r.Vm.Password=Pass;r.Vm.ConfirmPassword=r.Vm.Password;await r.Review();
        await r.Vm.ExportCommand.ExecuteAsync(null);using var gallery=await CurrentSetFixtures.OpenCritique(r.Output,Pass);
        Assert.False(gallery.AllowExport);Assert.Equal(3,gallery.Gallery.Items.Count);
    }

    [AvaloniaFact]
    public async Task The_passphrase_is_not_kept_after_the_run()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;r.Vm.Password=Pass;r.Vm.ConfirmPassword=r.Vm.Password;await r.Review();
        await r.Vm.ExportCommand.ExecuteAsync(null);
        Assert.True(File.Exists(r.Output),r.Vm.Status);Assert.Empty(r.Vm.Password);Assert.Empty(r.Vm.ConfirmPassword);Assert.DoesNotContain(Pass,r.Vm.Disclosure);
    }

    [AvaloniaFact]
    public void The_rendered_preset_selector_changes_the_real_package()
    {
        using var r=new PublicationRig();var (w,view)=r.Show();
        try
        {
            var choice=view.GetVisualDescendants().OfType<ComboBox>().Single(c=>ReferenceEquals(c.ItemsSource,r.Vm.Packages));
            choice.SelectedItem=NativePackage.ImagesOnly;Dispatcher.UIThread.RunJobs();Assert.Equal(NativePackage.ImagesOnly,r.Vm.Package);
            choice.SelectedItem=NativePackage.SealedCritique;Dispatcher.UIThread.RunJobs();Assert.True(r.Vm.IsSeal);
        }
        finally{w.Close();}
    }
}
