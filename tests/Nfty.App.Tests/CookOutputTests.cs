using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Output;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>The Cook dialog refuses unsafe destinations before generating or changing their files.</summary>
public class CookOutputTests
{
    private static void CaptureRefusal(ErrorDialogViewModel error)
    {
        if (Environment.GetEnvironmentVariable("NFTY_CAPTURE") is null
            || Environment.GetEnvironmentVariable("NFTY_CAPTURE_DIR") is not { } destination) return;
        Directory.CreateDirectory(destination);
        foreach (var (theme, name) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
        {
            var view = new Views.ErrorDialogView { DataContext = error };
            var area = RisePages.MinArea;
            var window = new Window { Content = view, Width = area.Width, Height = area.Height,
                RequestedThemeVariant = theme };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var card = view.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("modal"));
                Assert.True(card.Bounds.Height <= area.Height);
                using var frame = window.CaptureRenderedFrame()!;
                using var stream = File.Create(Path.Combine(destination, $"cook-output-refusal-{name}.png"));
                frame.Save(stream, PngBitmapEncoderOptions.Default);
            }
            finally { window.Close(); }
        }
    }

    private sealed class RecordingDialogs : IDialogService
    {
        public ViewModelBase? Active { get; private set; }
        public object? Result { get; private set; }
        public event Action? Changed { add { } remove { } }
        public Task<TResult?> ShowAsync<TResult>(ViewModelBase dialog)
        {
            Active=dialog;
            return Task.FromResult(dialog is ConfirmDialogViewModel && typeof(TResult)==typeof(bool)?(TResult?)(object)true:default);
        }
        public void Close(object? result) { Result = result; Active = null; }
    }

    private static LoadedCookBook NamedBook(string name)
    {
        var book = CoreTestBook.Tiny();
        return new LoadedCookBook { Manifest = book.Manifest with { Name = name }, Recipes = book.Recipes };
    }

    [Theory]
    [InlineData("Chests Demo", "chests-demo")]
    [InlineData("  Chests -- Demo!  ", "chests-demo")]
    [InlineData("../Chests\\Demo: 2026?", "chests-demo-2026")]
    [InlineData("A\tB\nC", "a-b-c")]
    [InlineData("...", "cookbook")]
    [InlineData("雪", "cookbook")]
    [InlineData("CON", "set-con")]
    [InlineData("LPT1", "set-lpt1")]
    public void CookBook_names_become_portable_lowercase_hyphenated_single_folder_names(string name, string expected)
    {
        Assert.Equal(expected, CookOutputDirectory.Slug(name));
    }

    private sealed class Picker(params string[] folders) : IFilePickerService
    {
        private readonly Queue<string> _folders=new(folders);
        public string? LastTitle { get; private set; }
        public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string defaultExtension) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) { LastTitle = title; return Task.FromResult<string?>(_folders.Dequeue()); }
    }

    [AvaloniaFact]
    public async Task A_nonempty_non_Set_folder_gets_a_clear_refusal_and_keeps_every_existing_file()
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            var desktop = Directory.CreateDirectory(Path.Combine(temporary.FullName, "Desktop"));
            var occupied=Directory.CreateDirectory(Path.Combine(desktop.FullName,"items"));
            var note = Path.Combine(occupied.FullName,"personal-note.txt");
            await File.WriteAllTextAsync(note, "Keep this unrelated file exactly as it is.");
            var original = await File.ReadAllBytesAsync(note);
            using var book = CoreTestBook.Tiny();
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var dialogs = new FakeDialogs();
            var vm = new CookDialogViewModel(book, new Picker(desktop.FullName), new NoopFolderRevealer(), dialogs,sourcePath:saved.FileName)
                { Count = 1, Seed = "output-refusal" };
            Assert.False(vm.NameFolderAfterCookBook);

            await vm.CookCommand.ExecuteAsync(null);

            Assert.False(vm.IsDone);
            var error = Assert.IsType<ErrorDialogViewModel>(dialogs.Active);
            Assert.Contains("already exists",error.Message,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("did not expect", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("parent",error.Message,StringComparison.OrdinalIgnoreCase);
            CaptureRefusal(error);
            Assert.Equal(original, await File.ReadAllBytesAsync(note));
            Assert.Equal(["items"],Directory.EnumerateFileSystemEntries(desktop.FullName).Select(Path.GetFileName));
            Assert.Equal(["personal-note.txt"],Directory.EnumerateFileSystemEntries(occupied.FullName).Select(Path.GetFileName));
        }
        finally { temporary.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Named_mode_cooks_and_packs_only_in_the_slug_child_and_extends_that_same_Set()
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            var note = Path.Combine(temporary.FullName, "personal-note.txt");
            File.WriteAllText(note, "untouched");
            using var book = NamedBook("Chests Demo");
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var picker = new Picker(temporary.FullName,Path.Combine(temporary.FullName,"chests-demo"),temporary.FullName);
            var dialogs = new RecordingDialogs();
            CookDialogViewModel Vm(string seed) => new(book, picker, new NoopFolderRevealer(), dialogs,sourcePath:saved.FileName)
                { Count = 1, Seed = seed, NameFolderAfterCookBook = true, Pack = true };
            var first = Vm("first");
            await first.CookCommand.ExecuteAsync(null);
            Assert.True(first.IsDone);
            Assert.False(first.IsExtending);
            var child = Path.Combine(temporary.FullName, "chests-demo");
            Assert.Equal(child, first.OutputPath);
            Assert.Contains("parent", picker.LastTitle!, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(child+".set"));using(var packed=SetReader.ReadCurrent(child+".set"))Assert.Single(packed.Items);
            Assert.False(File.Exists(Path.Combine(temporary.FullName, SetLayout.ManifestFile)));
            var originalImage = File.ReadAllBytes(Path.Combine(child, "images", "0001.png"));
            first.OpenSetCommand.Execute(null);
            Assert.Equal(child, dialogs.Result);

            var second = Vm("second");
            await second.CookCommand.ExecuteAsync(null);
            Assert.True(second.IsDone);
            Assert.True(second.IsExtending);
            Assert.Equal(child+"-extended",second.OutputPath);
            using var original=SetReader.ReadCurrent(child);Assert.Single(original.Items);
            using var written = SetReader.ReadCurrent(second.OutputPath!);
            using var packedCopy=SetReader.ReadCurrent(second.OutputPath!+".set");Assert.Equal(2,packedCopy.Items.Count);
            Assert.Equal(2, written.Items.Count);
            Assert.Equal(2, written.Items.Select(i => i.Dna).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(originalImage, File.ReadAllBytes(Path.Combine(child, "images", "0001.png")));
            Assert.Equal("untouched", File.ReadAllText(note));
            Assert.Equal(["chests-demo","chests-demo-extended","chests-demo-extended.set","chests-demo.set","personal-note.txt"],Directory.EnumerateFileSystemEntries(temporary.FullName)
                .Select(Path.GetFileName).Order(StringComparer.Ordinal));
        }
        finally { temporary.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("file")]
    [InlineData("nonempty-folder")]
    [InlineData("broken-set")]
    public async Task Named_mode_refuses_occupied_child_paths_without_changing_them(string collision)
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            using var book = NamedBook("Chests Demo");
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var child = Path.Combine(temporary.FullName, "chests-demo");
            if (collision == "file") File.WriteAllText(child, "untouched");
            else
            {
                Directory.CreateDirectory(child);
                File.WriteAllText(Path.Combine(child, collision == "broken-set" ? SetLayout.ManifestFile : "note.txt"), "untouched");
            }
            var before = Directory.GetFiles(temporary.FullName, "*", SearchOption.AllDirectories)
                .ToDictionary(p => p, File.ReadAllText, StringComparer.Ordinal);
            var dialogs = new FakeDialogs();
            var vm = new CookDialogViewModel(book, new Picker(temporary.FullName), new NoopFolderRevealer(), dialogs,sourcePath:saved.FileName)
                { Count = 1, NameFolderAfterCookBook = true };
            await vm.CookCommand.ExecuteAsync(null);
            Assert.False(vm.IsDone);
            var error = Assert.IsType<ErrorDialogViewModel>(dialogs.Active);
            Assert.Contains("chests-demo", error.Message, StringComparison.Ordinal);
            Assert.Contains("already exists", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(temporary.FullName,error.Message,StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("did not expect", error.Message, StringComparison.OrdinalIgnoreCase);
            var after = Directory.GetFiles(temporary.FullName, "*", SearchOption.AllDirectories);
            Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Order(StringComparer.Ordinal));
            Assert.All(before, pair => Assert.Equal(pair.Value, File.ReadAllText(pair.Key)));
        }
        finally { temporary.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("directory")]
    [InlineData("file")]
    [InlineData("dangling")]
    [InlineData("pack")]
    public async Task Named_mode_refuses_a_linked_child_instead_of_writing_outside_the_selected_parent(string collision)
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            var parent = Directory.CreateDirectory(Path.Combine(temporary.FullName, "parent"));
            var outside = Directory.CreateDirectory(Path.Combine(temporary.FullName, "outside"));
            var child = Path.Combine(parent.FullName, "book");
            var linkedPath = collision == "pack" ? child + ".set" : child;
            bool directory = collision is "directory" or "dangling";
            var target = collision == "directory" ? outside.FullName : Path.Combine(outside.FullName, "untouched");
            if (!directory) File.WriteAllText(target, "outside bytes stay unchanged");
            try
            {
                if (directory) Directory.CreateSymbolicLink(linkedPath, target);
                else File.CreateSymbolicLink(linkedPath, target);
            }
            catch (Exception ex) when (CannotCreateLink(ex)) { Assert.Skip("This host does not permit creating a test symbolic link."); }
            Assert.True((File.GetAttributes(linkedPath) & FileAttributes.ReparsePoint) != 0);
            using var book = CoreTestBook.Tiny();
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var dialogs = new FakeDialogs();
            var vm = new CookDialogViewModel(book, new Picker(parent.FullName), new NoopFolderRevealer(), dialogs,sourcePath:saved.FileName)
                { Count = 1, NameFolderAfterCookBook = true, Pack = collision == "pack" };
            await vm.CookCommand.ExecuteAsync(null);
            Assert.False(vm.IsDone);
            // Establish the safety postconditions even if the diagnostic is wrong.
            Assert.Equal([linkedPath], Directory.EnumerateFileSystemEntries(parent.FullName));
            Assert.True((File.GetAttributes(linkedPath) & FileAttributes.ReparsePoint) != 0);
            if (directory) Assert.Empty(outside.EnumerateFileSystemInfos());
            else
            {
                Assert.Equal("outside bytes stay unchanged", File.ReadAllText(target));
                Assert.Equal([target], Directory.EnumerateFileSystemEntries(outside.FullName));
            }
            var error = Assert.IsType<ErrorDialogViewModel>(dialogs.Active).Message;
            Assert.Contains("link", error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(temporary.FullName, error, StringComparison.OrdinalIgnoreCase);
        }
        finally { temporary.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Extending_refuses_linked_Set_metadata_instead_of_regrading_an_external_file(bool linkedManifest)
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            using var book = CoreTestBook.Tiny();
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var output=Path.Combine(temporary.FullName,"items");
            var dialogs=new RecordingDialogs();
            var picks=new Picker(temporary.FullName,output,temporary.FullName);
            CookDialogViewModel Vm()=>new(book,picks,new NoopFolderRevealer(),dialogs,sourcePath:saved.FileName){Count=1};
            var first = Vm();
            await first.CookCommand.ExecuteAsync(null);
            Assert.True(first.IsDone);
            var rich = linkedManifest ? SetLayout.ManifestPath(output) : Path.Combine(output, SetLayout.NftyDir, "0001.json");
            var external = Path.Combine(temporary.FullName, "external.json");
            var originalImage = File.ReadAllBytes(Path.Combine(output, SetLayout.ImagesDir, "0001.png"));
            File.Move(rich, external);
            var original = File.ReadAllBytes(external);
            try { File.CreateSymbolicLink(rich, external); }
            catch (Exception ex) when (CannotCreateLink(ex)) { Assert.Skip("This host does not permit creating a test file symbolic link."); }
            Assert.True((File.GetAttributes(rich) & FileAttributes.ReparsePoint) != 0);
            var before = Directory.EnumerateFileSystemEntries(temporary.FullName).Order(StringComparer.Ordinal).ToArray();
            var second = Vm();
            await second.CookCommand.ExecuteAsync(null);
            Assert.False(second.IsDone);
            Assert.Equal(original, File.ReadAllBytes(external));
            Assert.Equal(originalImage, File.ReadAllBytes(Path.Combine(output, SetLayout.ImagesDir, "0001.png")));
            Assert.False(File.Exists(Path.Combine(output, SetLayout.ImagesDir, "0002.png")));
            Assert.Equal(before, Directory.EnumerateFileSystemEntries(temporary.FullName).Order(StringComparer.Ordinal));
            Assert.True((File.GetAttributes(rich) & FileAttributes.ReparsePoint) != 0);
            var error = Assert.IsType<ErrorDialogViewModel>(dialogs.Active).Message;
            Assert.Contains("link", error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(temporary.FullName, error, StringComparison.OrdinalIgnoreCase);
        }
        finally { temporary.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Destination_created_after_preflight_is_not_overwritten()
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            using var book = CoreTestBook.Tiny();
            using var saved = new CurrentSetFixtures.SavedSource(book);
            var destination = Path.Combine(temporary.FullName, "book");
            var note = Path.Combine(destination, "other-writer.txt");
            var dialogs = new FakeDialogs();
            var vm = new CookDialogViewModel(book, new Picker(temporary.FullName), new NoopFolderRevealer(), dialogs, sourcePath: saved.FileName)
                { Count = 1, NameFolderAfterCookBook = true };
            bool raced = false;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(CookDialogViewModel.IsRunning) || !vm.IsRunning || raced) return;
                raced = true;
                Directory.CreateDirectory(destination);
                File.WriteAllText(note, "another writer's file");
            };
            await vm.CookCommand.ExecuteAsync(null);
            Assert.True(raced);
            Assert.False(vm.IsDone);
            Assert.Equal("another writer's file", File.ReadAllText(note));
            Assert.Equal([note], Directory.EnumerateFileSystemEntries(destination));
            Assert.Equal([destination], Directory.EnumerateFileSystemEntries(temporary.FullName));
            Assert.IsType<ErrorDialogViewModel>(dialogs.Active);
        }
        finally { temporary.Delete(true); }
    }

    private sealed class DelayedPicker : IFilePickerService
    {
        internal TaskCompletionSource Entered { get; } = new();
        internal TaskCompletionSource<string?> Answer { get; } = new();
        public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string defaultExtension) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) { Entered.SetResult(); return Answer.Task; }
    }

    private static bool CannotCreateLink(Exception exception) => exception is UnauthorizedAccessException
        || exception is IOException && (exception.HResult & 0xffff) == 1314; // ERROR_PRIVILEGE_NOT_HELD

    [AvaloniaFact]
    public async Task Naming_mode_is_captured_before_the_native_picker_await()
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            using var book = CoreTestBook.Tiny();
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var picker = new DelayedPicker();
            var vm = new CookDialogViewModel(book, picker, new NoopFolderRevealer(), new FakeDialogs(),sourcePath:saved.FileName)
                { Count = 1, NameFolderAfterCookBook = true };
            var run = vm.CookCommand.ExecuteAsync(null);
            await picker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.NameFolderAfterCookBook = false;
            picker.Answer.SetResult(temporary.FullName);
            await run;
            Assert.True(vm.IsDone);
            Assert.Equal(Path.Combine(temporary.FullName, "book"), vm.OutputPath);
            Assert.False(File.Exists(Path.Combine(temporary.FullName, SetLayout.ManifestFile)));
        }
        finally { temporary.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Canceled_picker_or_dismissal_creates_no_named_folder(bool dismiss)
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            using var book = CoreTestBook.Tiny();
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var picker = new DelayedPicker();
            var vm = new CookDialogViewModel(book, picker, new NoopFolderRevealer(), new FakeDialogs(),sourcePath:saved.FileName)
                { Count = 1, NameFolderAfterCookBook = true };
            var run = vm.CookCommand.ExecuteAsync(null);
            await picker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancellation = dismiss ? vm.CancelAndWaitAsync() : Task.CompletedTask;
            picker.Answer.SetResult(dismiss ? temporary.FullName : null);
            await Task.WhenAll(run, cancellation);
            Assert.False(vm.IsDone);
            Assert.False(vm.IsBusy);
            Assert.Empty(temporary.EnumerateFileSystemInfos());
        }
        finally { temporary.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Failed_generation_does_not_leave_an_empty_named_folder()
    {
        var temporary = Directory.CreateTempSubdirectory("nfty-cook-output-");
        try
        {
            using var book = CoreTestBook.Tiny();
            using var saved=new CurrentSetFixtures.SavedSource(book);
            var dialogs = new FakeDialogs();
            var vm = new CookDialogViewModel(book, new Picker(temporary.FullName), new NoopFolderRevealer(), dialogs,sourcePath:saved.FileName)
                { Count = 9, NameFolderAfterCookBook = true };
            await vm.CookCommand.ExecuteAsync(null);
            Assert.False(vm.IsDone);
            Assert.IsType<ErrorDialogViewModel>(dialogs.Active);
            Assert.Empty(temporary.EnumerateFileSystemInfos());
        }
        finally { temporary.Delete(true); }
    }
}
