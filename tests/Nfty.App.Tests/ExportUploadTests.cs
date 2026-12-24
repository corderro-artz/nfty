using Avalonia;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Ipfs;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// The export card's UPLOAD page: it names the provider and its live connection, refuses what
/// cannot be uploaded in words, runs the whole drop through a (fake) service, shows the addresses a
/// contract needs, and counts as busy to the close guard while it runs.
/// </summary>
public class ExportUploadTests
{
    internal sealed class FixedFolder(string dir) : IFilePickerService
    {
        public Task<string?> OpenFileAsync(string t, params string[] e) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string t, string e) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string t) => Task.FromResult<string?>(dir);
    }

    /// <summary>Answers a CID per folder; optionally holds every upload until released.</summary>
    internal sealed class FakePinning(bool reachable, TaskCompletionSource? gate = null, bool pinata = false) : IPinningService
    {
        public List<string> Labels { get; } = new();
        public string Provider => pinata ? "Pinata" : "Local IPFS";
        public Task<PinningStatus> StatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pinata
                ? new PinningStatus(reachable, Provider, reachable ? "connected · pinata" : "key refused",
                    reachable ? "Pinata accepted the key." : "Pinata refused the key (401). Check it, or save a new one.")
                : new PinningStatus(reachable, Provider, reachable ? "connected · kubo 0.29.0" : "not reachable",
                reachable ? "Connected to kubo 0.29.0 at http://127.0.0.1:5001."
                    : "Local IPFS is not reachable at http://127.0.0.1:5001. Start IPFS Desktop or Kubo (ipfs daemon)."));

        public Task<bool> RemoveAsync(string cid, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public async Task<string> AddFolderAsync(string folder, string label, IProgress<PinProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!reachable) throw new IOException("Local test pinning provider is not reachable.");
            if (gate is not null) await gate.Task.WaitAsync(cancellationToken);
            Labels.Add(label);
            return $"bafyfake{Labels.Count}000000000000000000";
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
    }

    internal static PublishingSettingsService Publishing(IPinningService pinning) =>
        new(StateStore.InMemory(), new InMemorySecretStore(), (_, _, _) => pinning);

    [AvaloniaFact]
    public async Task A_connected_provider_uploads_only_after_review_then_shows_resolved_addresses()
    {
        var fake=new FakePinning(true);using var r=new PublicationRig(publishing:Publishing(fake));r.Vm.Upload=true;
        await r.Review();Assert.Empty(fake.Labels);Assert.Contains("PUBLIC UPLOAD",r.Vm.Disclosure);
        Assert.Contains(fake.Provider,r.Vm.Disclosure);await r.Vm.ExportCommand.ExecuteAsync(null);
        Assert.Equal(2,fake.Labels.Count);Assert.Contains("ipfs://bafyfake2",r.Vm.Disclosure);
        Assert.Contains("collection.json",r.Vm.Disclosure);
        var row=File.ReadAllText(Path.Combine(r.Output,"metadata","0001.json"));Assert.Contains("ipfs://bafyfake1",row);
        Assert.DoesNotContain("approved-image-directory",row);
    }

    [AvaloniaFact]
    public async Task Resolved_metadata_reflects_the_actual_model_and_no_undisclosed_private_bytes()
    {
        var fake=new FakePinning(true);using var r=new PublicationRig(models:true,publishing:Publishing(fake));r.Vm.Upload=true;
        await r.Review();Assert.Contains("models/0001.glb",r.Vm.Entries);await r.Vm.ExportCommand.ExecuteAsync(null);
        Assert.Equal(3,fake.Labels.Count);var token=File.ReadAllText(Path.Combine(r.Output,"metadata","0001.json"));
        Assert.Contains("ipfs://bafyfake2",token);Assert.DoesNotContain("approved-model-directory",token);
        Assert.DoesNotContain("dna",token,StringComparison.OrdinalIgnoreCase);Assert.False(File.Exists(Path.Combine(r.Output,"set.json")));
        Assert.Empty(r.Vm.Content);Assert.False(r.Vm.Reviewed);
    }

    [AvaloniaFact]
    public async Task The_dialog_words_its_public_disclosure_without_command_line_flags()
    {
        using var r=new PublicationRig(publishing:Publishing(new FakePinning(true)));r.Vm.Upload=true;await r.Review();
        Assert.Contains("PUBLIC UPLOAD",r.Vm.Disclosure);Assert.Contains("IPFS",r.Vm.Disclosure);
        Assert.DoesNotContain("--",r.Vm.Disclosure);Assert.DoesNotContain("passphrase",r.Vm.Content,StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task An_unreachable_provider_cannot_write_a_local_success_or_invent_addresses()
    {
        var fake=new FakePinning(false);using var r=new PublicationRig(publishing:Publishing(fake));r.Vm.Upload=true;
        await r.Review();Assert.Empty(fake.Labels);await r.Vm.ExportCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(r.Output));Assert.Empty(fake.Labels);Assert.DoesNotContain("ipfs://bafy",r.Vm.Disclosure);
        Assert.False(r.Vm.Status.EndsWith("complete.",StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task Private_packages_cannot_be_sent_even_when_a_prior_marketplace_review_existed()
    {
        var fake=new FakePinning(true);using var r=new PublicationRig(publishing:Publishing(fake));r.Vm.Upload=true;await r.Review();
        r.Vm.Package=Nfty.Core.Publish.NativePackage.GamePack;Assert.False(r.Vm.CanUpload);Assert.False(r.Vm.Upload);
        await r.Vm.ExportCommand.ExecuteAsync(null);Assert.Empty(fake.Labels);Assert.Empty(Directory.GetFileSystemEntries(r.Out));
    }

    [AvaloniaFact]
    public async Task A_running_upload_can_be_canceled_and_leaves_no_new_files()
    {
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogs=new FakeDialogs();var fake=new FakePinning(true,gate);using var r=new PublicationRig(publishing:Publishing(fake),dialogs:dialogs);
        var marker=Path.Combine(r.Out,"keep.txt");File.WriteAllText(marker,"original");r.Vm.Upload=true;await r.Review();
        var run=r.Vm.ExportCommand.ExecuteAsync(null);await Until(()=>dialogs.Active is BusyViewModel);
        var busy=Assert.IsType<BusyViewModel>(dialogs.Active);Assert.True(busy.CanCancel);await busy.CancelAndWaitAsync();await run;
        Assert.False(Directory.Exists(r.Output));Assert.Equal("original",File.ReadAllText(marker));Assert.Empty(fake.Labels);
    }

    [AvaloniaFact]
    public async Task The_footer_action_tracks_local_or_remote_approval_without_resizing_the_card()
    {
        using var r=new PublicationRig(publishing:Publishing(new FakePinning(true)));var(w,v)=r.Show(ShellViewModel.MinWindowWidth/ShellViewModel.BaseScale,
            (ShellViewModel.MinWindowHeight-ShellViewModel.ChromeReserve)/ShellViewModel.BaseScale);
        try{var card=v.GetVisualDescendants().OfType<Border>().First(b=>b.Classes.Contains("modal"));var height=card.Bounds.Height;
            var button=v.GetVisualDescendants().OfType<Button>().Single(b=>ReferenceEquals(b.Command,r.Vm.ExportCommand));
            var anchor=button.TranslatePoint(new Avalonia.Point(),v);var buttonHeight=button.Bounds.Height;
            Assert.Equal("Approve and write",button.Content);r.Vm.Upload=true;Dispatcher.UIThread.RunJobs();
            Assert.Equal("Approve and upload",button.Content);Assert.Equal(height,card.Bounds.Height);
            Assert.Equal(anchor,button.TranslatePoint(new Avalonia.Point(),v));Assert.Equal(buttonHeight,button.Bounds.Height);await r.Review();
            Assert.True(button.Focusable);Assert.True(button.Focus());
            Assert.True(button.IsEffectivelyEnabled);r.Vm.Upload=false;Dispatcher.UIThread.RunJobs();Assert.False(button.IsEffectivelyEnabled);}
        finally{w.Close();}
    }

    [AvaloniaTheory]
    [InlineData("ready")]
    [InlineData("unreachable")]
    [InlineData("running")]
    [InlineData("done")]
    [InlineData("contents")]
    [InlineData("contents-models")]
    [InlineData("export-done")]
    public async Task The_smallest_supported_window_keeps_review_and_approval_reachable(string state)
    {
        bool running=state=="running";var gate=running?new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously):null;
        var fake=new FakePinning(state!="unreachable",gate);var dialogs=new FakeDialogs();
        using var r=new PublicationRig(models:state=="contents-models",publishing:Publishing(fake),dialogs:dialogs);
        r.Vm.Upload=state!="export-done";await r.Review();
        Task? job=null;
        if(state is "done" or "export-done" or "unreachable")await r.Vm.ExportCommand.ExecuteAsync(null);
        if(running){job=r.Vm.ExportCommand.ExecuteAsync(null);await Until(()=>dialogs.Active is BusyViewModel);}
        var(w,v)=r.Show(ShellViewModel.MinWindowWidth/ShellViewModel.BaseScale,(ShellViewModel.MinWindowHeight-ShellViewModel.ChromeReserve)/ShellViewModel.BaseScale);
        try
        {
            var button=v.GetVisualDescendants().OfType<Button>().Single(b=>ReferenceEquals(b.Command,r.Vm.ExportCommand));
            var pos=button.TranslatePoint(new Avalonia.Point(),v);Assert.True(pos is {} pt && pt.X>=0 && pt.Y>=0 && pt.Y+button.Bounds.Height<=v.Bounds.Height+1);
            Assert.True(button.IsEffectivelyVisible);Assert.Equal(r.Vm.WriteLabel,button.Content);
            if(state=="unreachable"){Assert.False(Directory.Exists(r.Output));Assert.Empty(fake.Labels);}
            if(state=="contents-models") Assert.Contains("models/0001.glb",r.Vm.Entries);
        }
        finally {w.Close();if(job is not null){gate!.TrySetResult();await job;}}
    }
}
