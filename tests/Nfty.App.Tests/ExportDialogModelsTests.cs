using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>The export card's 3D models row and the IMAGES-tab note about the mark.</summary>
public class ExportDialogModelsTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_real_manifest_controls_whether_a_model_is_offered(bool has)
    {
        using var r=new PublicationRig(models:has);await r.Review();
        Assert.Equal(has,r.Vm.Entries.Any(x=>x.StartsWith("models/")));
        if(has)Assert.Contains("animation_url",r.Vm.Content);else Assert.DoesNotContain("animation_url",r.Vm.Content);
    }
    [AvaloniaFact]
    public async Task Unticking_models_drops_geometry_and_token_animation_link_from_the_review()
    {
        using var r=new PublicationRig(models:true);await r.Review();Assert.Contains("animation_url",r.Vm.Content);
        r.Vm.IncludeModels=false;Assert.False(r.Vm.Reviewed);await r.Review();
        Assert.DoesNotContain("animation_url",r.Vm.Content);Assert.DoesNotContain(r.Vm.Entries,e=>e.StartsWith("models/"));
    }
    [AvaloniaFact]
    public async Task The_marketplace_preset_keeps_models_and_names_files_by_token_id()
    {
        using var r=new PublicationRig(models:true);r.Vm.Package=NativePackage.ImagesOnly;r.Vm.Package=NativePackage.Marketplace;
        await r.Review();Assert.Contains("models/1.glb",r.Vm.Entries);Assert.Contains("metadata/1",r.Vm.Entries);
    }
    [AvaloniaFact]
    public async Task Numbering_the_images_never_touches_the_model_or_its_texture()
    {
        using var r=new PublicationRig(models:true,rich:true);r.Vm.Package=NativePackage.ArtOnly;await r.Review();
        r.Vm.Entry="models/0001.glb";var geometry=r.Vm.Content;r.Vm.Entry="images/0001.png";var before=r.Vm.Content;
        r.Vm.NumberWatermark=true;await r.Review();r.Vm.Entry="models/0001.glb";Assert.Equal(geometry,r.Vm.Content);
        r.Vm.Entry="images/0001.png";Assert.NotEqual(before,r.Vm.Content);
    }
    [AvaloniaFact]
    public void The_model_control_preserves_the_card_height_as_packages_change()
    {
        using var r=new PublicationRig(models:true);var(w,v)=r.Show();
        try{var card=v.GetVisualDescendants().OfType<Border>().First(x=>x.Classes.Contains("modal"));var height=card.Bounds.Height;
            foreach(var m in new[]{NativePackage.ModelsOnly,NativePackage.ImagesOnly,NativePackage.Marketplace})
            {r.Vm.Package=m;Dispatcher.UIThread.RunJobs();Assert.Equal(height,card.Bounds.Height);}}
        finally{w.Close();}
    }
    [AvaloniaFact]
    public async Task Asking_for_models_only_on_an_unmodeled_set_explains_the_refusal()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.ModelsOnly;await r.Reject();
        Assert.Contains("model",r.Vm.Status,StringComparison.OrdinalIgnoreCase);
    }
    [AvaloniaFact]
    public async Task A_users_own_models_folder_beside_an_unmodeled_set_is_never_exported()
    {
        using var r=new PublicationRig();Directory.CreateDirectory(Path.Combine(r.Source,"models"));
        var path=Path.Combine(r.Source,"models","stray.glb");File.WriteAllText(path,"not part of the Set");
        await r.Vm.ReviewCommand.ExecuteAsync(null);
        Assert.DoesNotContain(r.Vm.Entries,x=>x.EndsWith("stray.glb"));Assert.Equal("not part of the Set",File.ReadAllText(path));
    }
}
