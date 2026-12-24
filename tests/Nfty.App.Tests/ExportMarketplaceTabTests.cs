using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Demo;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// The export card's MARKETPLACE tab: the values map onto <see cref="ExportOptions"/>, each field
/// says why it is wrong, the manifest comes from the plan, and the page fits like its siblings.
/// </summary>
public class ExportMarketplaceTabTests
{
    private static string DemoSet()
    {
        string root = Directory.CreateTempSubdirectory("nfty-mkt-").FullName;
        var book = DemoCookBook.WriteTo(root);
        string dir = Path.Combine(root, "Chest Demo");
        SetWriter.CookCurrent(book, new GenerateOptions(30, "market"), dir);
        return dir;
    }

    [AvaloniaFact]
    public async Task The_values_reach_only_their_selected_public_profile()
    {
        using var r=new PublicationRig();r.Vm.Target=Nfty.Core.Publish.Profiles.PublicTarget.Erc721;
        r.Vm.ExternalUrl="not-a-website";r.Vm.Decimals="not-an-integer";await r.Review();
        Assert.DoesNotContain("external_url",r.Vm.Content);Assert.DoesNotContain("decimals",r.Vm.Content);
        r.Vm.Target=Nfty.Core.Publish.Profiles.PublicTarget.OpenSea;r.Vm.ExternalUrl="https://items.example/";
        await r.Review();Assert.Contains("https://items.example/1",r.Vm.Content);
    }

    [AvaloniaTheory]
    [InlineData("image")]
    [InlineData("model")]
    [InlineData("token")]
    public async Task Unsafe_URI_fields_report_the_Core_validation_failure_without_writing(string field)
    {
        using var r=new PublicationRig();const string invalid="relative/untrusted/";
        if(field=="image")r.Vm.Images=invalid;else if(field=="model")r.Vm.Models=invalid;else r.Vm.Tokens=invalid;
        await r.Reject();Assert.NotEmpty(r.Vm.Status);Assert.False(r.Vm.Status.EndsWith("complete."));
    }

    [AvaloniaFact]
    public async Task A_royalty_without_a_recipient_is_refused_by_the_core_and_shown()
    {
        using var r=new PublicationRig();r.Vm.Royalty="5";await r.Reject();Assert.NotEmpty(r.Vm.Status);
        r.Vm.Recipient="0x1234567890abcdef1234567890ABCDEF12345678";await r.Review();
        r.Vm.Entry="collection.json";Assert.Contains("500",r.Vm.Content);
    }

    [AvaloniaFact]
    public async Task A_value_in_a_field_nothing_reads_does_not_block_the_export()
    {
        using var r=new PublicationRig();r.Vm.IncludeCollection=false;r.Vm.Royalty="not a percent";r.Vm.CollectionCover="??";
        await r.Review();Assert.DoesNotContain("collection.json",r.Vm.Entries);
    }

    [AvaloniaFact]
    public async Task Applying_marketplace_keeps_typed_values_but_never_includes_private_working_records()
    {
        using var r=new PublicationRig();r.Vm.Images="ipfs://image/";
        r.Vm.Package=NativePackage.ImagesOnly;r.Vm.Package=NativePackage.Marketplace;
        Assert.True(r.Vm.BareNames);await r.Review();Assert.Contains("collection.json",r.Vm.Entries);
        Assert.DoesNotContain("set.json",r.Vm.Entries);Assert.Contains("ipfs://image/1.png",r.Vm.Content);
    }

    [AvaloniaFact]
    public async Task The_manifest_lists_what_the_marketplace_options_add_and_leave_out()
    {
        using var r=new PublicationRig(models:true);r.Vm.IncludeCollection=false;r.Vm.IncludeModels=false;await r.Review();
        Assert.Contains("metadata/0001.json",r.Vm.Entries);Assert.Contains("images/0001.png",r.Vm.Entries);
        Assert.DoesNotContain(r.Vm.Entries,x=>x=="collection.json"||x.StartsWith("models/"));
        Assert.DoesNotContain("animation_url",r.Vm.Content);
    }

    [AvaloniaFact]
    public async Task Art_only_has_pixels_and_real_models_and_only_marketplace_links_models()
    {
        using var r=new PublicationRig(models:true);r.Vm.Package=NativePackage.ArtOnly;await r.Review();
        Assert.Contains(r.Vm.Entries,x=>x.StartsWith("images/"));Assert.Contains(r.Vm.Entries,x=>x.StartsWith("models/"));
        Assert.DoesNotContain(r.Vm.Entries,x=>x.StartsWith("metadata/"));
        r.Vm.Package=NativePackage.Marketplace;r.Vm.Models="ipfs://geometry/";await r.Review();
        Assert.Contains("ipfs://geometry/1.glb",r.Vm.Content);
    }

    [AvaloniaFact]
    public async Task Release_refuses_missing_public_media_addresses_instead_of_publishing_dangling_links()
    {
        using var r=new PublicationRig();r.Vm.Release=true;await r.Reject();
        r.Vm.Images="ipfs://images/";r.Vm.Tokens="ipfs://tokens/";await r.Review();
        Assert.Contains("ipfs://images/0001.png",r.Vm.Content);
    }

    [AvaloniaFact]
    public async Task A_view_only_seal_never_requires_or_includes_a_private_set_manifest()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;r.Vm.Password="review-only-password";r.Vm.ConfirmPassword=r.Vm.Password;
        await r.Review();Assert.DoesNotContain("set.json",r.Vm.Entries);
        Assert.DoesNotContain(r.Vm.Entries,x=>x.StartsWith("nfty/"));Assert.Contains("metadata/0001.json",r.Vm.Entries);
    }

    [AvaloniaFact]
    public void The_export_tab_is_a_real_page_with_a_working_profile_selector()
    {
        using var r=new PublicationRig();var (w,v)=r.Show();
        try
        {
            Assert.Equal(4,v.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex);
            var target=v.GetVisualDescendants().OfType<ComboBox>().Single(b=>ReferenceEquals(b.ItemsSource,r.Vm.Targets));
            target.SelectedItem=Nfty.Core.Publish.Profiles.PublicTarget.Erc1155;Dispatcher.UIThread.RunJobs();
            Assert.True(r.Vm.Is1155);
        }finally{w.Close();}
    }

    [AvaloniaFact]
    public async Task Profile_errors_leave_review_and_approval_visible_at_minimum_size()
    {
        using var r=new PublicationRig();var (w,v)=r.Show(820,520);
        try
        {
            r.Vm.Images="relative";await r.Reject();Dispatcher.UIThread.RunJobs();
            var buttons=v.GetVisualDescendants().OfType<Button>().ToList();
            Assert.True(buttons.Single(b=>ReferenceEquals(b.Command,r.Vm.ReviewCommand)).IsEffectivelyVisible);
            var approve=buttons.Single(b=>ReferenceEquals(b.Command,r.Vm.ExportCommand));
            Assert.True(approve.IsEffectivelyVisible);Assert.False(approve.IsEffectivelyEnabled);
            Assert.Contains(v.GetVisualDescendants().OfType<TextBlock>(),b=>b.Text==r.Vm.Status);
        }finally{w.Close();}
    }

    [AvaloniaFact]
    public void The_set_browser_rail_shows_color_traits_and_None()
    {
        string dir = DemoSet();
        using var set = SetReader.ReadCurrent(dir);
        var browser = new SetBrowserViewModel(set);
        browser.SelectedItem = browser.Items[0];

        var rows = browser.ShownRarity;
        Assert.Contains(rows, r => r.Trait_type.EndsWith(" Color", StringComparison.Ordinal));

        // An item of the demo whose optional glow layer was left out reads "None" in the rail.
        var none = browser.Items.First(i => i.Item.Rarity.Any(r => r.Trait_type == "Glow" && r.Value == MetadataTraits.Absent));
        browser.SelectedItem = none;
        Assert.Contains(browser.ShownRarity, r => r.Trait_type == "Glow" && r.Value == MetadataTraits.Absent);
    }
}
