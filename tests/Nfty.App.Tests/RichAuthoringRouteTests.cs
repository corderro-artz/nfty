using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.App.Views;
using Nfty.Core.Editing;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.App.Tests;

public sealed class RichAuthoringRouteTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("nfty-rich-routes-");
    public void Dispose() => _work.Delete(true);
    private string PathFor(string name) => Path.Combine(_work.FullName, name);

    private static string Sample(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            string path = Path.Combine(d.FullName, "samples", "Nfty.ItemReader.Sample", "data", name + ".cbk");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(name + ".cbk");
    }

    private static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private string Copy(string source, string name) { string path = PathFor(name); File.Copy(source, path); return path; }

    private string PortableRecipe(string source, string recipe, string output)
    {
        string path = PathFor(output);
        using var book = CookBookArchive.ReadForNativeItems(source);
        using var extracted = PortableAssetEdits.ExtractRecipe(book, recipe);
        RecipeArchive.WriteForNativeItems(path, extracted);
        return path;
    }

    private string PortableIngredient(string source, string recipe, string layer, string output)
    {
        string path = PathFor(output);
        using var book = CookBookArchive.ReadForNativeItems(source);
        using var extracted = PortableAssetEdits.ExtractIngredient(book, recipe, layer);
        IngredientArchive.WriteForNativeItems(path, extracted);
        return path;
    }

    private KitchenSession KitchenHere()
    {
        string path = PathFor("kitchen.ktn");
        Kitchen.Create(path, new KitchenManifest("workspace", "Hardware workspace"));
        var kitchen = new KitchenSession(); kitchen.Open(path); return kitchen;
    }

    private sealed class Picker(string? open = null, string? output = null) : IFilePickerService
    {
        internal int SaveCalls { get; private set; }
        public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult(open);
        public Task<string?> SaveFileAsync(string title, string extension) { SaveCalls++; return Task.FromResult(output); }
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
    }

    private sealed class ReviewDialogs(Func<ConfirmDialogViewModel, bool>? onReview = null) : IDialogService
    {
        internal List<string> Errors { get; } = [];
        internal List<string> Reviews { get; } = [];
        public ViewModelBase? Active => null;
        public event Action? Changed { add { } remove { } }
        public Task<TResult?> ShowAsync<TResult>(ViewModelBase dialog)
        {
            if (dialog is ConfirmDialogViewModel c)
            {
                Reviews.Add(c.ReviewDetails);
                return Task.FromResult((TResult?)(object)(onReview?.Invoke(c) ?? true));
            }
            if (dialog is ErrorDialogViewModel error) Errors.Add(error.Message);
            return Task.FromResult<TResult?>(default);
        }
        public void Close(object? result) { }
    }

    private static ExplorerViewModel Explorer(CookBookSession session, Picker picker, ReviewDialogs dialogs,
        StatusService status, FakeNav? nav = null)
    {
        nav ??= new FakeNav();
        return new ExplorerViewModel(session.Current!, nav, dialogs, new ImageBridge(),
            ExplorerViewModelTests.EditorFactory(nav, session, dialogs), ExplorerViewModelTests.CookFactory(dialogs),
            session, picker, ExplorerViewModelTests.LooseEditorFactory(nav, session, dialogs), status);
    }

    private static void Select(ExplorerViewModel explorer, string recipe) =>
        explorer.SelectNodeCommand.Execute(explorer.Root.Children.Single(n => n.Domain is LoadedRecipe r && r.Manifest.Id == recipe));

    private static LoadedCookBook BlankBook(int width = 32, int height = 32)
    {
        var layer = new LoadedIngredient
        {
            Manifest = new IngredientManifest("base", "Base", LayerKind.Custom, null, [new("plain", "Plain", 1)]),
            VariantImages = new Dictionary<string, Image<Rgba32>> { ["plain"] = new(width, height) },
        };
        return new LoadedCookBook
        {
            Manifest = new CookBookManifest("blank", "Blank", new Dimensions(width, height),
                new Collection("Blank", "", "BLANK"), new Dictionary<string, double> { ["base"] = 3 }),
            Recipes = [new LoadedRecipe { Manifest = new RecipeManifest("base", "Base", ["base"], []), Ingredients = [layer] }],
        };
    }

    private string WriteBase()
    {
        string path = PathFor("destination.cbk");
        using var book = BlankBook();
        CookBookArchive.Write(path, book.Manifest, book.Recipes);
        return path;
    }

    private string OrdinaryPart(string id)
    {
        string path = PathFor(id + ".igt");
        using var image = new Image<Rgba32>(32, 32, new Rgba32(120, 180, 20, 255));
        IngredientArchive.Write(path, new IngredientManifest(id, id, LayerKind.Custom, null, [new("one", "One", 1)]),
            new Dictionary<string, Image<Rgba32>> { ["one"] = image }, DepthMaps.None);
        return path;
    }

    [AvaloniaFact]
    public async Task Kitchen_shelf_lists_rich_sources_and_selects_through_real_native_open_routes()
    {
        string bookPath = Copy(Sample("hardware"), "hardware.cbk");
        string recipePath = PortableRecipe(Sample("medical"), "afak", "afak.rcp");
        string ingredientPath = PortableIngredient(Sample("medical"), "afak", "pouch", "pouch.igt");
        Copy(Sample("art"), "art.cbk");
        OrdinaryPart("ordinary");
        var kitchen = KitchenHere();
        var cards = KitchenShelfViewModel.CardsFor(kitchen.Current!);
        Assert.Equal(5, cards.Count);
        Assert.All(cards, c => Assert.True(c.Readable, c.FileName));
        Assert.Contains(cards, c => c.Path == bookPath && c.Name == "Bench" && c.Meta.Contains("2 recipes"));
        using var session = new CookBookSession();
        var nav = new FakeNav(); var dialogs = new ReviewDialogs(); var picker = new Picker(); var status = new StatusService();
        var landing = new LandingViewModel(nav, dialogs, picker, new RecentsService(PathFor("recents")), session,
            book => Explorer(session, picker, dialogs, status, nav), set => new SetBrowserViewModel(set),
            ExplorerViewModelTests.LooseEditorFactory(nav, session, dialogs), kitchen: kitchen);
        try
        {
            foreach (string path in new[] { bookPath, recipePath, ingredientPath })
            {
                landing.KitchenShelf.OpenCardCommand.Execute(cards.Single(c => c.Path == path));
                await (landing.PendingOpen ?? Task.CompletedTask);
                if (path == bookPath) Assert.Equal("Bench", session.Current!.Manifest.Name);
                else if (path == recipePath) Assert.Equal("afak", Assert.Single(session.Current!.Recipes).Manifest.Id);
                else Assert.IsType<IngredientEditorViewModel>(nav.Current);
            }
            Assert.Empty(dialogs.Errors);
        }
        finally { foreach (var page in nav.Pages.OfType<IDisposable>()) page.Dispose(); }
    }

    // The actual audited source folder, when explicitly supplied for replay; private proof names,
    // digests and counts come from the caller rather than being tracked in the public repository.
    [Fact]
    public void Actual_hardware_card_audit_when_requested()
    {
        string? proof = Environment.GetEnvironmentVariable("NFTY_RICH_KITCHEN_ARTIFACTS");
        Assert.SkipWhen(proof is null, "Explicit hardware proof directory required.");
        string expectedDigest = RequiredEnv("NFTY_RICH_KITCHEN_BOOK_SHA");
        int expectedTotal = int.Parse(RequiredEnv("NFTY_RICH_KITCHEN_CARD_COUNT"), System.Globalization.CultureInfo.InvariantCulture);
        int expectedRich = int.Parse(RequiredEnv("NFTY_RICH_KITCHEN_RICH_COUNT"), System.Globalization.CultureInfo.InvariantCulture);
        string proofBook = Assert.Single(Directory.EnumerateFiles(proof!, "*.cbk"));
        Assert.Equal(expectedDigest, Digest(proofBook));
        var parts = Directory.EnumerateFiles(Path.Combine(proof!, "portable")).ToArray();
        string bookPath = Copy(proofBook, Path.GetFileName(proofBook));
        foreach (var f in parts) Copy(f, Path.GetFileName(f));
        var kitchen = KitchenHere();
        var cards = KitchenShelfViewModel.CardsFor(kitchen.Current!);
        Assert.Equal(expectedTotal, cards.Count);
        Assert.Equal(expectedRich, cards.Count(c => c.Kind switch {
            KitchenItemKind.CookBook => AuthoringContract.HasBlock(ArchivePeek.Peek<CookBookManifest>(c.Path, true)),
            KitchenItemKind.Recipe => AuthoringContract.HasBlock(ArchivePeek.Peek<RecipeManifest>(c.Path, true)),
            _ => AuthoringContract.HasBlock(ArchivePeek.Peek<IngredientManifest>(c.Path, true)),
        }));
        Assert.All(cards, c => Assert.True(c.Readable, c.FileName));
        using var source = CookBookArchive.ReadForNativeItems(proofBook);
        var card = Assert.Single(cards, c => c.Path == bookPath);
        Assert.Equal(source.Manifest.Name, card.Name);
        Assert.Contains(source.Recipes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " recipes", card.Meta);
        Assert.Contains(CanvasWords.Subtitle(CookBookCanvas.Distinct(source)), card.Meta);
        Assert.Equal(expectedDigest, Digest(proofBook));
    }

    private static string RequiredEnv(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException("Supply " + name + " for the explicit replay.");

    private static Image<Rgba32> FromBitmap(Bitmap bitmap)
    {
        using var stream = new MemoryStream(); bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0; return SixLabors.ImageSharp.Image.Load<Rgba32>(stream);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rich_external_reference_checks_canvas_and_previews_pixels_without_importing(bool wrongSize)
    {
        // Reusable standalone variant-only contributions; they are not part of the book being edited.
        string part = PortableIngredient(Sample("medical"), "afak", "pouch", "medical-pouch.igt");
        await CheckReference(part, wrongSize);
    }

    [AvaloniaFact]
    public async Task Actual_hardware_reference_preview_when_requested()
    {
        string? original = Environment.GetEnvironmentVariable("NFTY_RICH_REFERENCE_PART");
        Assert.SkipWhen(original is null, "Explicit hardware reference part required.");
        string expectedDigest = RequiredEnv("NFTY_RICH_REFERENCE_SHA");
        Assert.Equal(expectedDigest, Digest(original!));
        string part = Copy(original!, "hardware-reference.igt");
        await CheckReference(part, false);
        Assert.Equal(expectedDigest, Digest(original!));
    }

    private async Task CheckReference(string part, bool wrongSize)
    {
        using var incoming = IngredientArchive.ReadForNativeItems(part);
        var expected = incoming.VariantImages[incoming.Manifest.Variants[0].Id];
        var kitchen = KitchenHere();
        using var book = BlankBook(expected.Width + (wrongSize ? 1 : 0), expected.Height);
        var recipe = Assert.Single(book.Recipes); var layer = Assert.Single(recipe.Ingredients);
        var dialogs = new ReviewDialogs();
        using var editor = IngredientEditorReferencesTests.Editor(layer, recipe, book, kitchen, dialogs);
        editor.GhostAbove = false;
        var row = Assert.Single(editor.KitchenLayers);
        Assert.Equal(wrongSize, row.IsUnavailable);
        string before = Digest(part);
        await editor.ToggleReferenceCommand.ExecuteAsync(row);
        Assert.Equal(!wrongSize, row.IsOn);
        if (!wrongSize)
        {
            Assert.Equal(incoming.Manifest.Name, row.Name);
            Assert.Equal("C", row.KindMark);
            using var shown = FromBitmap(editor.Canvas);
            Assert.Equal(expected.Size, shown.Size);
            int opaque = 0;
            for (int y = 0; y < expected.Height; y++) for (int x = 0; x < expected.Width; x++)
                if (expected[x, y].A == 255) { Assert.Equal(expected[x, y], shown[x, y]); opaque++; }
            Assert.True(opaque > 0);
            if (Environment.GetEnvironmentVariable("NFTY_RICH_AUTHORING_CAPTURE_DIR") is { Length: > 0 } dir && Path.GetFileName(part) == "hardware-reference.igt")
            {
                Directory.CreateDirectory(dir);
                // The actual editor composite pixel bitmap, not a recreated mockup.
                editor.Canvas.Save(Path.Combine(dir, "hardware-reference-preview.png"), PngBitmapEncoderOptions.Default);
            }
        }
        Assert.Equal(["base"], recipe.Manifest.LayerOrder);
        Assert.Null(layer.Manifest.ItemMetadata); Assert.Null(book.Manifest.ItemMetadata);
        Assert.Equal(before, Digest(part)); Assert.Empty(dialogs.Errors);
    }

    private static void CheckReview(ConfirmDialogViewModel c, string source, string part, string output, string? target)
    {
        Assert.Equal("Review portable import", c.Title);
        using var doc = JsonDocument.Parse(c.ReviewDetails);
        var root = doc.RootElement;
        Assert.Equal(source, root.GetProperty("sourceBook").GetString());
        Assert.Equal(part, root.GetProperty("portableSource").GetString());
        Assert.Equal(output, root.GetProperty("destination").GetString());
        Assert.Equal(target, root.GetProperty("targetRecipe").GetString());
        Assert.Equal(64, root.GetProperty("approvalDigest").GetString()!.Length);
        Assert.Equal(JsonValueKind.Object, root.GetProperty("declarations").ValueKind);
    }

    [AvaloniaTheory]
    [InlineData("recipe")]
    [InlineData("ingredient")]
    public async Task Regular_explorer_import_reviews_rich_portable_part_into_new_copy_and_leaves_project_open(string kind)
    {
        bool ingredient = kind == "ingredient";
        string source = WriteBase(), output = PathFor("approved.cbk");
        string part = ingredient ? PortableIngredient(Sample("medical"), "afak", "pouch", "incoming.igt")
            : PortableRecipe(Sample("medical"), "afak", "incoming.rcp");
        string original = Digest(source), partDigest = Digest(part);
        using var session = new CookBookSession(); session.Open(CookBookArchive.ReadForNativeItems(source), source);
        var current = session.Current; var picker = new Picker(part, output); var nav = new FakeNav();
        var dialogs = new ReviewDialogs(c => {
            CheckReview(c, source, part, output, ingredient ? "base" : null);
            CaptureReview(c, kind);
            return true;
        });
        using var explorer = Explorer(session, picker, dialogs, new StatusService(), nav);
        explorer.ToggleLockCommand.Execute(null);
        if (ingredient) Select(explorer, "base");
        await explorer.ImportCommand.ExecuteAsync(null);
        Assert.Single(dialogs.Reviews); Assert.Empty(dialogs.Errors);
        Assert.Equal(1, picker.SaveCalls);
        Assert.Equal(original, Digest(source)); Assert.Equal(partDigest, Digest(part));
        Assert.Same(current, session.Current); Assert.Equal(source, session.SourcePath); Assert.Empty(nav.Pages);
        using var imported = CookBookArchive.ReadForNativeItems(output);
        using var input = CookBookArchive.ReadForNativeItems(Sample("medical"));
        Assert.NotNull(imported.Manifest.ItemMetadata);
        var layer = ingredient ? imported.Recipe("base").Ingredient("pouch") : imported.Recipe("afak").Ingredient("pouch");
        Assert.Equal(JsonSerializer.Serialize(input.Recipe("afak").Ingredient("pouch").Manifest.Variants[0].ItemMetadata, Nfty.Core.Formats.Json.Options),
            JsonSerializer.Serialize(layer.Manifest.Variants[0].ItemMetadata, Nfty.Core.Formats.Json.Options));
        var originalArt = input.Recipe("afak").Ingredient("pouch").VariantImages["zip"];
        EqualPixels(originalArt, layer.VariantImages["zip"]);
        EqualPixels(current!.Recipe("base").Ingredient("base").VariantImages["plain"],
            imported.Recipe("base").Ingredient("base").VariantImages["plain"]);
        Assert.Equal(current.Manifest.RecipeWeights["base"], imported.Manifest.RecipeWeights["base"]);
        if (!ingredient) Assert.Equal(current.Manifest.RecipeWeights["base"], imported.Manifest.RecipeWeights["afak"]);
    }

    private static void EqualPixels(Image<Rgba32> expected, Image<Rgba32> actual)
    {
        Assert.Equal(expected.Size, actual.Size);
        for (int y = 0; y < expected.Height; y++) for (int x = 0; x < expected.Width; x++) Assert.Equal(expected[x,y], actual[x,y]);
    }

    [AvaloniaTheory]
    [InlineData("cancel")]
    [InlineData("stale")]
    [InlineData("race")]
    [InlineData("same-destination")]
    public async Task Explorer_review_cancel_stale_or_colliding_destination_never_replaces_the_original(string scenario)
    {
        string source = WriteBase(), part = PortableIngredient(Sample("medical"), "afak", "pouch", "incoming.igt");
        string output = scenario == "same-destination" ? source : PathFor("copy.cbk");
        string original = Digest(source);
        var marker = new byte[] { 13, 37, 9 };
        using var session = new CookBookSession(); session.Open(CookBookArchive.ReadForNativeItems(source), source);
        var current = session.Current;
        var dialogs = new ReviewDialogs(c =>
        {
            CheckReview(c, source, part, output, "base");
            if (scenario == "stale") { using var zip = ZipFile.Open(part, ZipArchiveMode.Update); zip.Comment = "changed after review"; }
            if (scenario == "race") File.WriteAllBytes(output, marker);
            return scenario != "cancel";
        });
        using var explorer = Explorer(session, new Picker(part, output), dialogs, new StatusService());
        explorer.ToggleLockCommand.Execute(null); Select(explorer, "base");
        await explorer.ImportCommand.ExecuteAsync(null);
        Assert.Equal(original, Digest(source)); Assert.Same(current, session.Current);
        if (scenario == "same-destination") { Assert.Empty(dialogs.Reviews); Assert.Single(dialogs.Errors); }
        else
        {
            Assert.Single(dialogs.Reviews);
            Assert.Equal(scenario == "cancel" ? 0 : 1, dialogs.Errors.Count);
            if (scenario == "race") Assert.Equal(marker, File.ReadAllBytes(output)); else Assert.False(File.Exists(output));
        }
    }

    [AvaloniaFact]
    public async Task Explorer_refuses_a_copy_review_instead_of_importing_into_a_stale_open_project()
    {
        string source = WriteBase(), part = PortableIngredient(Sample("medical"), "afak", "pouch", "incoming.igt");
        string output = PathFor("copy.cbk");
        using var session = new CookBookSession(); session.Open(CookBookArchive.ReadForNativeItems(source), source);
        var current = session.Current!;
        // An external editor changed the on-disk source before we asked to review a copy.
        using (var zip = ZipFile.Open(source, ZipArchiveMode.Update)) zip.Comment = "changed outside Explorer";
        string changed = Digest(source); Assert.NotEqual(current.SourceSha256, changed);
        var dialogs = new ReviewDialogs();
        using var explorer = Explorer(session, new Picker(part, output), dialogs, new StatusService());
        explorer.ToggleLockCommand.Execute(null); Select(explorer, "base");
        await explorer.ImportCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Reviews); Assert.Contains("Reopen it", Assert.Single(dialogs.Errors));
        Assert.False(File.Exists(output)); Assert.Equal(changed, Digest(source)); Assert.Same(current, session.Current);
    }

    [AvaloniaFact]
    public void Malformed_rich_card_stays_present_but_is_not_claimed_readable()
    {
        string path = Copy(Sample("hardware"), "invalid.cbk");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            System.Text.Json.Nodes.JsonObject value;
            using (var read = entry.Open()) value = System.Text.Json.Nodes.JsonNode.Parse(read)!.AsObject();
            value["itemMetadata"]!["schemas"]!.AsObject().Remove("pc:gpu");
            entry.Delete();
            using var output = new StreamWriter(zip.CreateEntry("manifest.json").Open()); output.Write(value.ToJsonString());
        }
        var kitchen = KitchenHere();
        var card = Assert.Single(KitchenShelfViewModel.CardsFor(kitchen.Current!));
        Assert.False(card.Readable); Assert.Equal("could not be read", card.Meta);
    }

    private static void CaptureReview(ConfirmDialogViewModel review, string name)
    {
        if (Environment.GetEnvironmentVariable("NFTY_RICH_AUTHORING_CAPTURE_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var view = new ConfirmDialogView { DataContext = review };
            var window = new Window { Content = view, Width = 720, Height = 580, RequestedThemeVariant = theme };
            try
            {
                window.Show(); Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(dir, $"explorer-review-{name}-{theme.Key}.png"), PngBitmapEncoderOptions.Default);
            }
            finally { window.Content = null; window.Close(); }
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_incoming_part_cannot_downgrade_a_rich_project_or_replace_its_owner(bool collision)
    {
        string source = Copy(Sample("medical"), "destination.cbk"), part = OrdinaryPart(collision ? "pouch" : "extra");
        string output = PathFor("copy.cbk"), original = Digest(source);
        using var session = new CookBookSession(); session.Open(CookBookArchive.ReadForNativeItems(source), source);
        var current = session.Current;
        var dialogs = new ReviewDialogs(c => { CheckReview(c, source, part, output, "afak"); return true; });
        using var explorer = Explorer(session, new Picker(part, output), dialogs, new StatusService());
        explorer.ToggleLockCommand.Execute(null); Select(explorer, "afak"); await explorer.ImportCommand.ExecuteAsync(null);
        Assert.Equal(original, Digest(source)); Assert.Same(current, session.Current);
        if (collision)
        {
            Assert.Empty(dialogs.Reviews); Assert.Contains("existing ingredient ID", Assert.Single(dialogs.Errors));
            Assert.False(File.Exists(output)); return;
        }
        Assert.Single(dialogs.Reviews); Assert.Empty(dialogs.Errors);
        using var added = CookBookArchive.ReadForNativeItems(output);
        Assert.Equal(JsonSerializer.Serialize(current!.Manifest.ItemMetadata, Nfty.Core.Formats.Json.Options),
            JsonSerializer.Serialize(added.Manifest.ItemMetadata, Nfty.Core.Formats.Json.Options));
        Assert.NotNull(added.Recipe("afak").Ingredient("pouch").Manifest.Variants[0].ItemMetadata);
        Assert.Null(added.Recipe("afak").Ingredient("extra").Manifest.ItemMetadata);
        EqualPixels(current.Recipe("afak").Ingredient("pouch").VariantImages["zip"], added.Recipe("afak").Ingredient("pouch").VariantImages["zip"]);
        using var art = IngredientArchive.Read(part);
        EqualPixels(art.VariantImages["one"], added.Recipe("afak").Ingredient("extra").VariantImages["one"]);
    }
}
