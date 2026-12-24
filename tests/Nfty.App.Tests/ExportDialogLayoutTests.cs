using Avalonia;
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

/// <summary>Options may scroll; the payload preview, review action and final approval must stay accessible.</summary>
public class ExportDialogLayoutTests
{
    private const double MinWidth=ShellViewModel.MinWindowWidth/ShellViewModel.BaseScale;
    private const double MinHeight=(ShellViewModel.MinWindowHeight-ShellViewModel.ChromeReserve)/ShellViewModel.BaseScale;
    private static Button Action(Control v, object command) =>
        v.GetVisualDescendants().OfType<Button>().Single(b=>ReferenceEquals(b.Command,command));
    private static Rect Visible(Control c,Control view)
    {
        var pos=c.TranslatePoint(new Point(),view);
        Assert.True(c.IsEffectivelyVisible && pos.HasValue && c.Bounds.Width>0 && c.Bounds.Height>0);
        var rect=new Rect(pos!.Value,c.Bounds.Size);
        Assert.True(rect.X>=-1 && rect.Y>=-1 && rect.Right<=view.Bounds.Width+1 && rect.Bottom<=view.Bounds.Height+1, $"{rect} outside {view.Bounds}");
        return rect;
    }

    [AvaloniaTheory]
    [InlineData(MinHeight)]
    [InlineData(1000)]
    public void Switching_package_or_shape_does_not_move_review_or_approval(double height)
    {
        using var r=new PublicationRig();var (w,v)=r.Show(MinWidth,height);
        try
        {
            var review=Action(v,r.Vm.ReviewCommand);var approve=Action(v,r.Vm.ExportCommand);var first=Visible(review,v);var second=Visible(approve,v);
            foreach(var mode in new[]{NativePackage.ImagesOnly,NativePackage.SealedCritique,NativePackage.FullProject,NativePackage.Marketplace})
            {r.Vm.Package=mode;r.Vm.Packed=!r.Vm.Packed;Dispatcher.UIThread.RunJobs();Assert.Equal(first,Visible(review,v));Assert.Equal(second,Visible(approve,v));}
        }finally{w.Close();}
    }
    [AvaloniaFact]
    public void The_normal_window_shows_package_profile_and_approval_without_scrolling()
    {
        using var r=new PublicationRig();var(w,v)=r.Show(1180,720);
        try {Visible(v.GetVisualDescendants().OfType<ComboBox>().Single(x=>ReferenceEquals(x.ItemsSource,r.Vm.Packages)),v);
            Visible(v.GetVisualDescendants().OfType<ComboBox>().Single(x=>ReferenceEquals(x.ItemsSource,r.Vm.Targets)),v);Visible(Action(v,r.Vm.ExportCommand),v);}
        finally{w.Close();}
    }
    [AvaloniaFact]
    public void The_password_field_is_reachable_in_the_sealed_form()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;var(w,v)=r.Show();
        try {var field=v.GetVisualDescendants().OfType<TextBox>().First(t=>t.PasswordChar!='\0');
            Assert.True(field.IsEffectivelyEnabled);field.BringIntoView();Dispatcher.UIThread.RunJobs();Visible(field,v);}
        finally{w.Close();}
    }
    [AvaloniaFact]
    public void A_short_window_can_reveal_the_password_without_scrolling_approval_away()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;var(w,v)=r.Show(MinWidth,MinHeight);
        try {var field=v.GetVisualDescendants().OfType<TextBox>().First(t=>t.PasswordChar!='\0');
            var commit=Action(v,r.Vm.ExportCommand);var before=Visible(commit,v);
            field.Focus();field.BringIntoView();Dispatcher.UIThread.RunJobs();Visible(field,v);Assert.Equal(before,Visible(commit,v));}
        finally{w.Close();}
    }
    [AvaloniaFact]
    public async Task The_disclosure_inventory_and_footer_are_outside_the_option_scroller()
    {
        using var r=new PublicationRig();await r.Review();var(w,v)=r.Show(MinWidth,MinHeight);
        try {var field=v.GetVisualDescendants().OfType<TextBox>().First(t=>t.PlaceholderText=="Image base URI");
            var scroll=field.GetVisualAncestors().OfType<ScrollViewer>().First();
            var inventory=v.GetVisualDescendants().OfType<ComboBox>().Single(c=>ReferenceEquals(c.ItemsSource,r.Vm.Entries));
            Assert.DoesNotContain(scroll,inventory.GetVisualAncestors());
            Assert.DoesNotContain(scroll,Action(v,r.Vm.ExportCommand).GetVisualAncestors());Visible(inventory,v);}
        finally{w.Close();}
    }
    [AvaloniaFact]
    public void The_card_never_exceeds_the_space_it_is_given()
    {
        using var r=new PublicationRig();var(w,v)=r.Show(MinWidth,MinHeight);
        try{var card=v.GetVisualDescendants().OfType<Border>().First(b=>b.Classes.Contains("modal"));Visible(card,v);}
        finally{w.Close();}
    }
    [AvaloniaFact]
    public void Tall_windows_keep_the_review_inventory_and_secret_field_accessible()
    {
        using var r=new PublicationRig();r.Vm.Package=NativePackage.SealedCritique;var(w,v)=r.Show(1180,900);
        try{var pw=v.GetVisualDescendants().OfType<TextBox>().First(t=>t.PasswordChar!='\0');pw.BringIntoView();Dispatcher.UIThread.RunJobs();
            Visible(pw,v);Visible(Action(v,r.Vm.ReviewCommand),v);Visible(Action(v,r.Vm.ExportCommand),v);}
        finally{w.Close();}
    }
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approval_is_reachable_but_disabled_until_there_is_a_real_review(bool sealedCopy)
    {
        using var r=new PublicationRig();if(sealedCopy){r.Vm.Package=NativePackage.SealedCritique;r.Vm.Password="valid-review-passphrase";r.Vm.ConfirmPassword=r.Vm.Password;}
        var(w,v)=r.Show(MinWidth,MinHeight);
        try{var approve=Action(v,r.Vm.ExportCommand);Visible(approve,v);Assert.False(approve.IsEffectivelyEnabled);
            await r.Review();Dispatcher.UIThread.RunJobs();Assert.True(approve.IsEffectivelyEnabled);Visible(approve,v);}
        finally{w.Close();}
    }
}
