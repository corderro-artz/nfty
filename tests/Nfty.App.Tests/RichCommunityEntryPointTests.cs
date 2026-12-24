using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Output;
using Nfty.Core.Formats;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Community;
using Xunit;

namespace Nfty.App.Tests;

public sealed class RichCommunityEntryPointTests
{
    // No OAuth, identity or cached account operation is allowed to be the first observer.
    private sealed class UnreadAccount : IGitHubAccount
    {
        public int Reads { get; private set; }
        private T Read<T>() { Reads++; throw new InvalidOperationException("Account touched before admission."); }
        public string? Login => Read<string>();
        public bool IsConnected => Read<bool>();
        public long? UserId => Read<long>();
        public string? UnavailableReason => Read<string>();
        public Task<long?> EnsureUserIdAsync(CancellationToken ct) => Read<Task<long?>>();
        public Task<DeviceCode> BeginAsync(CancellationToken ct) => Read<Task<DeviceCode>>();
        public Task ConnectAsync(DeviceCode code, CancellationToken ct) => Read<Task>();
        public void Disconnect() => Read<int>();
        public GitHubShareClient? Client() => Read<GitHubShareClient>();
        public event EventHandler? Changed { add => Read<int>(); remove => Read<int>(); }
    }

    private static string Mark(string directory)
    {
        string path = Path.Combine(directory, "set.json");
        var header = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        header["itemFormat"] = 1;
        header["setId"] = "fixture-id";
        File.WriteAllText(path, header.ToJsonString());
        return typeof(SetManifest).GetProperty("ItemFormat", BindingFlags.NonPublic | BindingFlags.Instance) is null
            ? ShareRules.NotASet : ShareRules.RichNative;
    }

    [Fact]
    public async Task Submissions_pause_precedes_account_access_even_for_valid_ordinary_sets()
    {
        _ = ShareFixtures.Source(out string dir);
        try
        {
            var account = new UnreadAccount();
            var backend = new GitHubShareBackend(account);
            var sharing = new CommunitySharing(backend, new FakeCommunityCache(), account);
            var request = new ShareRequest(dir, false, null, false, "Ordinary", "", [], null, false);
            var info = new ShareRunInfo("Ordinary", 2, [new CommunityCanvas(2, 2)], false, false, 100, false);
            var outer = await Assert.ThrowsAsync<CommunityException>(() => sharing.ShareAsync(request, info, null, default));
            var direct = await Assert.ThrowsAsync<CommunityException>(() => backend.ShareAsync(request, [], null, default));
            Assert.Equal(ShareRules.SubmissionsPaused, outer.Message);
            Assert.Equal(outer.Message, direct.Message);
            Assert.Equal(0, account.Reads);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("native")]
    [InlineData("wrong-book")]
    [InlineData("naming")]
    [InlineData("future-field")]
    public async Task Coordinator_checker_and_direct_backend_refuse_before_identity_scratch_or_work(string scenario)
    {
        var temp = Directory.CreateTempSubdirectory();
        string original = Path.Combine(temp.FullName, "original.cbk");
        var source = ShareFixtures.Source(out string dir, original);
        try
        {
            string reason, work = Path.Combine(temp.FullName, "no-work");
            string? attachment = null;
            if (scenario == "wrong-book")
            {
                using var book = CoreTestBook.Tiny();
                attachment = Path.Combine(temp.FullName, "different.cbk");
                CookBookArchive.Write(attachment, book.Manifest with { Name = "A different source book" }, book.Recipes);
                reason = ShareRules.ForeignBook;
            }
            else if (scenario == "native") reason = Mark(dir);
            else
            {
                string header = Path.Combine(dir, "set.json");
                var parsed = JsonNode.Parse(File.ReadAllBytes(header))!.AsObject();
                if (scenario == "naming") parsed["files"] = new JsonObject { ["naming"] = "future" };
                else parsed["futureField"] = "later";
                File.WriteAllText(header, parsed.ToJsonString());
                reason = ShareRules.NotASet;
            }
            var cardOptions = new ExportOptions { IncludeCookBook = attachment is not null };
            var report = await new ShareChecker(tempRoot: work).CheckAsync(source, cardOptions, attachment, default);
            Assert.Equal([reason], report.Facts.Problems);
            Assert.Empty(report.Canvases);
            Assert.Equal(0, report.Bytes);
            Assert.False(Directory.Exists(work));
            var account = new UnreadAccount();
            var backend = new ScriptedBackend();
            var sharing = new CommunitySharing(backend, new FakeCommunityCache(), account);
            var request = new ShareRequest(dir, attachment is not null, attachment, false, "Name", "", [], null, false);
            var info = new ShareRunInfo("Name", 2, [new CommunityCanvas(2, 2)], false, false, 100, false);
            var outer = await Assert.ThrowsAsync<CommunityException>(() => sharing.ShareAsync(request, info, null, default));
            Assert.Equal(reason, outer.Message);
            Assert.Empty(backend.Shared);
            var direct = new GitHubShareBackend(account, tempRoot: work);
            var inner = await Assert.ThrowsAsync<CommunityException>(() => direct.ShareAsync(request, [], null, default));
            Assert.Equal(reason, inner.Message);
            Assert.Equal(0, account.Reads);
            Assert.False(Directory.Exists(work));
        }
        finally { Directory.Delete(dir, true); temp.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Direct_card_and_stale_browser_decline_before_callbacks_or_showing_dialog()
    {
        var source = ShareFixtures.Source(out string dir);
        try
        {
            using var opened = SetReader.Read(dir); // A previously ordinary Set remains displayed.
            var dialogs = new ShareScriptedDialogs();
            var account = new UnreadAccount();
            var repo = new FakeShareRepo();
            var checker = new ScriptedChecker();
            int calls = 0;
            // A normal working browser may query local source candidates while it opens. That
            // is not a share. Measure the admission barrier from immediately before the command.
            int localLookups=0;
            using var browser = new SetBrowserViewModel(opened, dialogs: dialogs, status: new StatusService(),
                bookCandidates: () => { localLookups++; return []; },
                shareCard: _ => { calls++; throw new InvalidOperationException(); });
            int localLookupsAtOpen=localLookups;
            Assert.True(browser.CanShare); // exact genuine pre-cutover witness, never a real submission
            string reason = Mark(dir);
            var ex = Assert.Throws<CommunityException>(() => new ShareDialogViewModel(source, dialogs, account,
                new FakeCommunityCache(), repo, checker, tags: () => { calls++; return []; },
                refreshTags: _ => { calls++; return Task.CompletedTask; }));
            Assert.Equal(reason, ex.Message);
            await browser.ShareCommand.ExecuteAsync(null);
            Assert.Equal(localLookupsAtOpen,localLookups);

            // The ordinary current working browser must refuse immediately, even with a supplied
            // card factory, and a direct command must have the same zero external side effects.
            string current=Path.Combine(dir,"current-set");
            CurrentSetFixtures.Tiny(new Nfty.Core.Generation.GenerateOptions(1,"share-guard"),current);
            using var actual=SetReader.ReadCurrent(current);
            using var nativeBrowser=new SetBrowserViewModel(actual,dialogs:dialogs,status:new StatusService(),
                shareCard:_=>{calls++;throw new InvalidOperationException();});
            Assert.False(nativeBrowser.CanShare);Assert.Equal(ShareRules.RichNative,nativeBrowser.ShareReason);
            await nativeBrowser.ShareCommand.ExecuteAsync(null);
            Assert.Equal(0, calls);
            Assert.Equal(0, account.Reads);
            Assert.Equal(0, repo.Fetches);
            Assert.Empty(checker.Calls);
            Assert.Empty(dialogs.Shown);
        }
        finally { Directory.Delete(dir, true); }
    }
}
