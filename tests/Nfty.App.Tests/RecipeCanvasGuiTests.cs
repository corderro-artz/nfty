using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// Per-recipe canvas in the app: the New Recipe field, the pane's size chip and Change size, the
/// import adopting a loose recipe's size, and every surface that words a book's sizes. The
/// Change size case is a journey: it starts at the pane's command and ends in the reopened archive.
/// </summary>
public class RecipeCanvasGuiTests
{
    /// <summary>Answers each wizard the way a test scripts it, and records error cards.</summary>
    private sealed class ScriptedDialogs : IDialogService
    {
        public Action<NewRecipeViewModel>? OnNewRecipe;
        public Action<RecipeCanvasDialogViewModel>? OnCanvas;
        public string? ErrorTitle { get; private set; }
        public string? ErrorMessage { get; private set; }
        public ViewModelBase? Active => null;
        public event Action? Changed { add { } remove { } }

        public Task<TResult?> ShowAsync<TResult>(ViewModelBase dialog)
        {
            switch (dialog)
            {
                case NewRecipeViewModel w when OnNewRecipe is not null:
                    OnNewRecipe(w);
                    return Task.FromResult((TResult?)(object?)w);
                case RecipeCanvasDialogViewModel c when OnCanvas is not null:
                    OnCanvas(c);
                    return Task.FromResult((TResult?)(object?)c);
                case ErrorDialogViewModel e:
                    ErrorTitle = e.Title; ErrorMessage = e.Message;
                    break;
            }
            return Task.FromResult(default(TResult));
        }

        public void Close(object? result) { }
    }

    private static LoadedIngredient Ing(string id, int w, int h) => new()
    {
        Manifest = new IngredientManifest(id, id.ToUpperInvariant(), LayerKind.Custom, null,
            new[] { new Variant("v", "V", 1) }),
        VariantImages = new Dictionary<string, Image<Rgba32>> { ["v"] = new(w, h) },
    };

    /// <summary>An 8x8 book holding one 8x8 recipe "cat" with art.</summary>
    private static (string Path, CookBookSession Session) OnDisk()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, "book.cbk");
        var recipe = new LoadedRecipe
        {
            Manifest = new RecipeManifest("cat", "Cat", new[] { "bg" }, Array.Empty<IncompatibilityRule>()),
            Ingredients = new[] { Ing("bg", 8, 8) },
        };
        var manifest = new CookBookManifest("cb", "Book", new Dimensions(8, 8),
            new Collection("Book", "", "B"), new Dictionary<string, double> { ["cat"] = 100 });
        CookBookArchive.Write(path, manifest, new[] { recipe });
        recipe.Dispose();
        var session = new CookBookSession();
        session.Open(CookBookArchive.Read(path), path);
        return (path, session);
    }

    private static ExplorerViewModel Explorer(CookBookSession session, IDialogService dialogs,
        IStatusService status, IFilePickerService? picker = null)
    {
        var nav = new FakeNav();
        return new ExplorerViewModel(session.Current!, nav, dialogs, new ImageBridge(),
            ExplorerViewModelTests.EditorFactory(nav, session, dialogs),
            ExplorerViewModelTests.CookFactory(dialogs), session, picker ?? new FilePickerService(),
            ExplorerViewModelTests.LooseEditorFactory(nav, session, dialogs), status);
    }

    private static void Cleanup(CookBookSession session, string path)
    {
        session.Dispose();
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    // ---- New Recipe wizard ---------------------------------------------------------------

    [Fact]
    public void The_wizard_starts_at_the_book_default_and_writes_no_size_there()
    {
        var w = new NewRecipeViewModel(new FakeDialogs(), Array.Empty<(string, double)>(), new Dimensions(32, 32));
        Assert.True(w.HasBookCanvas);
        Assert.Equal(32, w.CanvasWidth);
        Assert.Equal(32, w.CanvasHeight);
        Assert.Null(w.Canvas);   // at the default the recipe follows the book
        Assert.Equal("Book default 32 × 32", w.CanvasNote);
    }

    [Fact]
    public void A_size_other_than_the_default_is_the_recipe_own()
    {
        var w = new NewRecipeViewModel(new FakeDialogs(), Array.Empty<(string, double)>(), new Dimensions(32, 32))
        {
            CanvasLinked = false,
        };
        w.CanvasHeight = 48;
        Assert.Equal(new Dimensions(32, 48), w.Canvas);
        Assert.Contains("32 × 48", w.CanvasNote);
    }

    [Fact]
    public void The_linked_field_keeps_the_default_ratio()
    {
        var w = new NewRecipeViewModel(new FakeDialogs(), Array.Empty<(string, double)>(), new Dimensions(32, 16));
        w.CanvasWidth = 64;
        Assert.Equal(32, w.CanvasHeight);
    }

    [Fact]
    public void A_wizard_with_no_book_asks_no_size_and_a_kitchen_recipe_writes_none()
    {
        var loose = new NewRecipeViewModel(new FakeDialogs());
        Assert.False(loose.HasBookCanvas);
        Assert.Null(loose.Canvas);

        var w = new NewRecipeViewModel(new FakeDialogs(), Array.Empty<(string, double)>(), new Dimensions(32, 32))
        {
            CanvasLinked = false,
        };
        w.CanvasWidth = 16;
        w.Destination = RecipeDestination.LooseKitchen;
        Assert.False(w.CanvasEnabled);
        Assert.Null(w.Canvas);
    }

    [AvaloniaFact]
    public async Task A_recipe_added_at_its_own_size_reaches_the_archive()
    {
        var (path, session) = OnDisk();
        try
        {
            var dialogs = new ScriptedDialogs
            {
                OnNewRecipe = w => { w.Name = "Bird"; w.CanvasLinked = false; w.CanvasWidth = 16; w.CanvasHeight = 24; },
            };
            using var vm = Explorer(session, dialogs, new StatusService());
            vm.ToggleLockCommand.Execute(null);
            vm.SelectNodeCommand.Execute(vm.Root);
            await vm.AddCommand.ExecuteAsync(null);

            Assert.Null(dialogs.ErrorTitle);
            using var reread = CookBookArchive.Read(path);
            var bird = reread.Recipes.Single(r => r.Manifest.Id == "bird");
            Assert.Equal(new Dimensions(16, 24), bird.Manifest.Canvas);
            Assert.Null(reread.Recipes.Single(r => r.Manifest.Id == "cat").Manifest.Canvas);
        }
        finally { Cleanup(session, path); }
    }

    // ---- Recipe pane ---------------------------------------------------------------------

    [AvaloniaFact]
    public void The_pane_chip_names_the_size_and_whether_it_is_the_default()
    {
        var (path, session) = OnDisk();
        try
        {
            using var vm = Explorer(session, new FakeDialogs(), new StatusService());
            vm.SelectNodeCommand.Execute(vm.Root.Children[0]);
            var pane = Assert.IsType<RecipeDetailViewModel>(vm.CurrentDetail);
            Assert.Equal("8 × 8", pane.CanvasSizeText);
            Assert.True(pane.CanvasIsDefault);
            Assert.Equal("default canvas", pane.CanvasWord);
        }
        finally { Cleanup(session, path); }
    }

    [AvaloniaFact]
    public void Change_size_is_refused_on_a_recipe_with_art_and_says_why()
    {
        var (path, session) = OnDisk();
        try
        {
            using var vm = Explorer(session, new FakeDialogs(), new StatusService());
            vm.ToggleLockCommand.Execute(null);
            vm.SelectNodeCommand.Execute(vm.Root.Children[0]);
            var pane = Assert.IsType<RecipeDetailViewModel>(vm.CurrentDetail);
            Assert.True(pane.HasArt);
            Assert.False(pane.ChangeSizeCommand.CanExecute(null));
            Assert.Contains("never resizes art", pane.ChangeSizeTip);
        }
        finally { Cleanup(session, path); }
    }

    /// <summary>The journey: add an empty recipe, change its size from the pane, reopen the file.</summary>
    [AvaloniaFact]
    public async Task Change_size_on_an_empty_recipe_reaches_the_reopened_archive()
    {
        var (path, session) = OnDisk();
        try
        {
            var status = new StatusService();
            var dialogs = new ScriptedDialogs
            {
                OnNewRecipe = w => w.Name = "Bird",
                OnCanvas = c => { c.CanvasLinked = false; c.CanvasWidth = 16; c.CanvasHeight = 24; },
            };
            using var vm = Explorer(session, dialogs, status);
            vm.ToggleLockCommand.Execute(null);
            vm.SelectNodeCommand.Execute(vm.Root);
            await vm.AddCommand.ExecuteAsync(null);

            var pane = Assert.IsType<RecipeDetailViewModel>(vm.CurrentDetail);
            Assert.False(pane.HasArt);
            Assert.True(pane.ChangeSizeCommand.CanExecute(null));
            await pane.ChangeSizeCommand.ExecuteAsync(null);

            Assert.Null(dialogs.ErrorTitle);
            using (var reread = CookBookArchive.Read(path))
                Assert.Equal(new Dimensions(16, 24), reread.Recipes.Single(r => r.Manifest.Id == "bird").Manifest.Canvas);
            Assert.Contains("16 × 24", status.Last);
            var rebuilt = Assert.IsType<RecipeDetailViewModel>(vm.CurrentDetail);
            Assert.Equal("16 × 24", rebuilt.CanvasSizeText);
            Assert.False(rebuilt.CanvasIsDefault);

            // Back to the default: the recipe states no size again.
            dialogs.OnCanvas = c => c.UseBookDefaultCommand.Execute(null);
            await rebuilt.ChangeSizeCommand.ExecuteAsync(null);
            using (var reread = CookBookArchive.Read(path))
                Assert.Null(reread.Recipes.Single(r => r.Manifest.Id == "bird").Manifest.Canvas);

            // Locking again closes the card's door rather than letting it open onto a refusal.
            var pane2 = Assert.IsType<RecipeDetailViewModel>(vm.CurrentDetail);
            Assert.True(pane2.ChangeSizeCommand.CanExecute(null));
            vm.ToggleLockCommand.Execute(null);
            Assert.False(pane2.ChangeSizeCommand.CanExecute(null));
            Assert.Contains("locked", pane2.ChangeSizeTip);
        }
        finally { Cleanup(session, path); }
    }

    [AvaloniaFact]
    public async Task Change_size_is_refused_while_the_book_is_locked_and_writes_nothing()
    {
        var (path, session) = OnDisk();
        try
        {
            using var vm = Explorer(session, new FakeDialogs(), new StatusService());
            var before = File.GetLastWriteTimeUtc(path);
            Assert.Null(await vm.SetRecipeCanvasAsync("cat", new Dimensions(4, 4)));   // locked
            Assert.Equal(before, File.GetLastWriteTimeUtc(path));
        }
        finally { Cleanup(session, path); }
    }

    [AvaloniaFact]
    public async Task Core_refusing_a_size_the_art_lacks_shows_the_error_card()
    {
        var (path, session) = OnDisk();
        try
        {
            var dialogs = new ScriptedDialogs();
            using var vm = Explorer(session, dialogs, new StatusService());
            vm.ToggleLockCommand.Execute(null);
            Assert.Null(await vm.SetRecipeCanvasAsync("cat", new Dimensions(4, 4)));
            Assert.Equal("Could not change the size", dialogs.ErrorTitle);
            using var reread = CookBookArchive.Read(path);
            Assert.Null(reread.Recipes[0].Manifest.Canvas);
        }
        finally { Cleanup(session, path); }
    }

    [Fact]
    public void The_canvas_card_applies_only_a_change_and_falls_back_to_the_default()
    {
        var card = new RecipeCanvasDialogViewModel(new FakeDialogs(), "Bird", null, new Dimensions(32, 32));
        Assert.True(card.IsBookDefault);
        Assert.False(card.ApplyCommand.CanExecute(null));   // nothing to change
        Assert.False(card.UseBookDefaultCommand.CanExecute(null));
        card.CanvasWidth = 64;   // linked: 64 x 64
        Assert.Equal(new Dimensions(64, 64), card.Canvas);
        Assert.True(card.ApplyCommand.CanExecute(null));
        card.UseBookDefaultCommand.Execute(null);
        Assert.Null(card.Canvas);

        var own = new RecipeCanvasDialogViewModel(new FakeDialogs(), "Bird", new Dimensions(16, 24), new Dimensions(32, 32));
        Assert.Equal(16, own.CanvasWidth);
        Assert.Equal(24, own.CanvasHeight);
        own.UseBookDefaultCommand.Execute(null);
        Assert.Equal(32, own.CanvasHeight);
        Assert.True(own.ApplyCommand.CanExecute(null));   // follow the book = a change
    }

    // ---- Import adopts a loose recipe's size ----------------------------------------------

    private sealed class FakePicker(string? answer) : IFilePickerService
    {
        public Task<string?> OpenFileAsync(string title, params string[] extensions) => Task.FromResult(answer);
        public Task<string?> SaveFileAsync(string title, string defaultExtension) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
    }

    [AvaloniaFact]
    public async Task An_imported_recipe_of_another_size_keeps_it_and_the_status_says_so()
    {
        var (path, session) = OnDisk();
        try
        {
            string loose = Path.Combine(Path.GetDirectoryName(path)!, "fox.rcp");
            using (var ing = Ing("fur", 16, 24))
                RecipeArchive.Write(loose, new RecipeManifest("fox", "Fox", new[] { "fur" },
                    Array.Empty<IncompatibilityRule>()), new[] { ing });

            var status = new StatusService();
            using var vm = Explorer(session, new FakeDialogs(), status, new FakePicker(loose));
            vm.ToggleLockCommand.Execute(null);
            await vm.ImportCommand.ExecuteAsync(null);

            using var reread = CookBookArchive.Read(path);
            Assert.Equal(new Dimensions(16, 24), reread.Recipes.Single(r => r.Manifest.Id == "fox").Manifest.Canvas);
            Assert.Contains("16 × 24", status.Last);
        }
        finally { Cleanup(session, path); }
    }

    // ---- How a book's sizes are worded ----------------------------------------------------

    [Fact]
    public void Canvas_words_say_one_size_or_how_many()
    {
        Assert.Equal("32 × 48", CanvasWords.Of(new Dimensions(32, 48)));
        Assert.Equal("32 × 32", CanvasWords.Card(new[] { new Dimensions(32, 32) }));
        Assert.Equal("2 sizes", CanvasWords.Card(new[] { new Dimensions(32, 32), new Dimensions(16, 16) }));
        Assert.Equal("32×32", CanvasWords.Subtitle(new[] { new Dimensions(32, 32) }));
        Assert.Equal("mixed sizes", CanvasWords.Subtitle(new[] { new Dimensions(32, 32), new Dimensions(16, 16) }));
    }

    [AvaloniaFact]
    public void The_cookbook_card_counts_sizes_and_lists_each_recipe_on_its_tooltip()
    {
        using var book = new LoadedCookBook
        {
            Manifest = new CookBookManifest("cb", "Book", new Dimensions(8, 8),
                new Collection("Book", "", "B"), new Dictionary<string, double> { ["cat"] = 1, ["dog"] = 1 }),
            Recipes = new[]
            {
                new LoadedRecipe
                {
                    Manifest = new RecipeManifest("cat", "Cat", new[] { "a" }, Array.Empty<IncompatibilityRule>()),
                    Ingredients = new[] { Ing("a", 8, 8) },
                },
                new LoadedRecipe
                {
                    Manifest = new RecipeManifest("dog", "Dog", new[] { "b" }, Array.Empty<IncompatibilityRule>(),
                        Canvas: new Dimensions(16, 24)),
                    Ingredients = new[] { Ing("b", 16, 24) },
                },
            },
        };
        var card = new CookBookDetailViewModel(book, () => { });
        Assert.Equal("2 sizes", card.CanvasText);
        Assert.Contains("Cat  8 × 8 (default)", card.CanvasTip);
        Assert.Contains("Dog  16 × 24", card.CanvasTip);
    }

    // ---- Set browser tiles ----------------------------------------------------------------

    [Theory]
    [InlineData(64, 64, 64, 120.0)]    // the largest fills the tile
    [InlineData(32, 32, 64, 60.0)]     // half the size draws half the size
    [InlineData(32, 48, 0, 80.0)]      // scale not known yet: fits its own asset
    [InlineData(0, 0, 64, 120.0)]      // size not known yet: the whole tile (image is null anyway)
    public void A_tile_draws_each_asset_at_the_grid_scale(int side, int other, int max, double expected)
    {
        Assert.Equal(expected, TileFrame.Scaled(side, other, max, 120));
    }

    [Fact]
    public void A_png_header_gives_both_sides()
    {
        using var ms = new MemoryStream();
        using (var img = new Image<Rgba32>(16, 24)) img.SaveAsPng(ms);
        ms.Position = 0;
        Assert.Equal((16, 24), SetItemRow.PngSize(ms));
        ms.Position = 0;
        Assert.Equal(16, SetItemRow.PngWidth(ms));
        Assert.Null(SetItemRow.PngSize(new MemoryStream(new byte[30])));
    }
}
