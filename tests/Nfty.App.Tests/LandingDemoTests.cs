using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Demo;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// Landing's "Open the demo CookBook": the one action on that screen that works on a machine with
/// no nfty files on it at all.
/// </summary>
/// <remarks>
/// Every test here pins the <see cref="IStateStore"/> to a temp folder. Left to its own discovery
/// the store resolves to <c>AppContext.BaseDirectory</c>, which under the harness is the test
/// project's own build output — the same rule that keeps <c>RecentsService</c> off the developer's
/// real list, applied to the folder the demo is unpacked into.
/// </remarks>
public class LandingDemoTests
{
    private sealed class NoPicker : IFilePickerService
    {
        public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string defaultExtension) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
    }

    private static LandingViewModel Make(string root, out FakeNav nav, out CookBookSession session)
    {
        var n = new FakeNav();
        var d = new FakeDialogs();
        var s = new CookBookSession();
        nav = n; session = s;
        return new LandingViewModel(n, d, new NoPicker(),
            new RecentsService(Directory.CreateTempSubdirectory().FullName), s,
            book => new ExplorerViewModel(book, n, d, new ImageBridge(), ExplorerViewModelTests.EditorFactory(n),
                ExplorerViewModelTests.CookFactory(d), new CookBookSession(),
                new FilePickerService(), ExplorerViewModelTests.LooseEditorFactory(n, new CookBookSession(), d),
                new StatusService()),
            set => new SetBrowserViewModel(set),
            (_, _, _) => null!,
            kitchen: null,
            // StateStore.At uses the folder exactly as given, so the demo lands in <root>/demo -
            // beside the store rather than inside it, which is what the app does with a real
            // <root>/.nfty.
            store: StateStore.At(Path.Combine(root, ".nfty")));
    }

    [Fact]
    public async Task Opening_the_demo_unpacks_it_beside_the_app_and_navigates_to_the_explorer()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var vm = Make(root, out var nav, out var session);

        vm.OpenDemoCommand.Execute(null);
        await vm.PendingOpen!;

        var expected = Path.Combine(root, "demo", "v4", DemoCookBook.FileName);
        Assert.True(File.Exists(expected), $"the demo was not unpacked to {expected}");
        Assert.IsType<ExplorerViewModel>(nav.Current);
        Assert.NotNull(session.Current);
        Assert.Equal(DemoCookBook.DisplayName, session.Current!.Manifest.Name);
        // The session has to know the FILE, not just the book: without a source path the Explorer
        // opens permanently read-only and the demo cannot be edited, which is its whole job.
        Assert.Equal(expected, session.SourcePath);
    }

    [Fact]
    public async Task The_demo_joins_the_recent_list_like_any_other_cookbook()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var vm = Make(root, out _, out _);

        vm.OpenDemoCommand.Execute(null);
        await vm.PendingOpen!;

        var recent = Assert.Single(vm.Recents);
        Assert.Equal(DemoCookBook.DisplayName, recent.Name);
        Assert.False(recent.Loose);
        Assert.False(vm.HasNoRecents);
    }

    [Fact]
    public async Task Opening_it_a_second_time_keeps_the_edits_made_to_it()
    {
        // Driven through the command rather than DemoCookBook.WriteTo, because the promise being
        // kept here is the BUTTON's: the user clicks the same thing twice and finds their work.
        var root = Directory.CreateTempSubdirectory().FullName;
        var vm = Make(root, out _, out _);
        vm.OpenDemoCommand.Execute(null);
        await vm.PendingOpen!;

        var path = Path.Combine(root, "demo", "v4", DemoCookBook.FileName);
        var stamp = File.GetLastWriteTimeUtc(path).AddDays(-1);
        File.SetLastWriteTimeUtc(path, stamp);

        vm.OpenDemoCommand.Execute(null);
        await vm.PendingOpen!;

        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task New_version_opens_a_current_demo_without_reading_or_replacing_author_edits_in_the_previous_location()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var old = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "demo")).FullName, DemoCookBook.FileName);
        // Contents deliberately differ from both shipped files: an author can have edited this.
        var prior = "previous local edits"u8.ToArray();
        File.WriteAllBytes(old, prior);
        var vm = Make(root, out var nav, out var session);
        vm.OpenDemoCommand.Execute(null);
        await vm.PendingOpen!;
        Assert.IsType<ExplorerViewModel>(nav.Current);
        Assert.Equal(Path.Combine(root, "demo", "v4", DemoCookBook.FileName), session.SourcePath);
        Assert.Equal(prior, File.ReadAllBytes(old));
    }

    [Fact]
    public async Task With_no_store_it_still_opens_from_a_temp_folder()
    {
        // The in-memory store is a real state - nowhere on the machine was writable - and the demo
        // is worth having anyway. A null store takes the same branch, which is what a ViewModel
        // constructed without one gets.
        var n = new FakeNav();
        var d = new FakeDialogs();
        var s = new CookBookSession();
        var vm = new LandingViewModel(n, d, new NoPicker(),
            new RecentsService(Directory.CreateTempSubdirectory().FullName), s,
            book => new ExplorerViewModel(book, n, d, new ImageBridge(), ExplorerViewModelTests.EditorFactory(n),
                ExplorerViewModelTests.CookFactory(d), new CookBookSession(),
                new FilePickerService(), ExplorerViewModelTests.LooseEditorFactory(n, new CookBookSession(), d),
                new StatusService()),
            set => new SetBrowserViewModel(set),
            (_, _, _) => null!) { DemoFallbackRoot = Directory.CreateTempSubdirectory().FullName };

        vm.OpenDemoCommand.Execute(null);
        await vm.PendingOpen!;

        Assert.IsType<ExplorerViewModel>(n.Current);
        Assert.Equal(Path.Combine(vm.DemoFallbackRoot, "v4", DemoCookBook.FileName), s.SourcePath);
    }
}
