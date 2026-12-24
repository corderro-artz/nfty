using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Nfty.App.Rise;
using Nfty.App.Services;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>
/// Painted depth is the SESSION's unsaved work, not the current roll's: a reroll into a roll that cannot rise
/// (partial alpha on a layer, or a book that cannot cook) must not turn the page read-only over it — Save stays
/// inked and Back still asks.
/// </summary>
public class RiseUnsavedAcrossRerollTests
{
    private sealed class Rig
    {
        public required RiseViewModel Vm { get; init; }
        public required RecipeRiseSource Src { get; init; }
        public required CookBookSession Session { get; init; }
        public required FakeNav Nav { get; init; }
        public required FakeDialogs Dialogs { get; init; }
        public required LoadedIngredient Body { get; init; }
        public required string PaintedIngredient { get; init; }
        public required string PaintedVariant { get; init; }
        public required byte[] DepthBefore { get; init; }
        public required System.Func<bool> Unlocked { get; init; }
        public required System.Action<bool> SetUnlocked { get; init; }
    }

    private static Rig PaintedLock()
    {
        var (s, _) = RisePages.DemoSession();
        var book = s.Current!;
        var recipe = book.Recipes.Single(r => r.Manifest.Id == "chest");
        bool unlocked = true;
        var src = new RecipeRiseSource(book, recipe, 1, new ImageBridge(), s, () => unlocked);
        var nav = new FakeNav();
        var dialogs = new FakeDialogs();
        var vm = new RiseViewModel(src, new ImageBridge(), nav, dialogs, new FilePickerService(), new StatusService());
        RisePages.TargetLayer(vm, 4);                        // Lock: a layer the next roll will still hold
        RisePages.PaintSolidPixel(vm);
        var t = src.Target!;
        var map = recipe.Ingredients.Single(i => i.Manifest.Id == t.IngredientId).Depths.GetValueOrDefault(t.VariantId);
        Assert.Equal(1, vm.DirtyCount);
        return new Rig
        {
            Vm = vm, Src = src, Session = s, Nav = nav, Dialogs = dialogs,
            Body = recipe.Ingredients.Single(i => i.Manifest.Id == "chestbody"),
            PaintedIngredient = t.IngredientId, PaintedVariant = t.VariantId,
            DepthBefore = map?.ToBytes() ?? System.Array.Empty<byte>(),
            Unlocked = () => unlocked, SetUnlocked = v => unlocked = v,
        };
    }

    private static void MakeEveryBodyPartial(Rig r)
    {
        foreach (var image in r.Body.VariantImages.Values) image[0, 0] = new Rgba32(10, 10, 10, 128);
    }

    private static void MakeBookUncookable(Rig r)
    {
        // Keep the opened archive's image lookup read-only. A real wrong-size variant makes
        // the generator reject this recipe without replacing or orphaning its owned image.
        var image = r.Body.VariantImages.Values.First();
        image.Mutate(context => context.Resize(image.Width + 1, image.Height));
        Assert.Contains(Validator.Validate(r.Session.Current!), problem => problem.Contains("has dimensions", System.StringComparison.Ordinal));
    }

    private static void AssertStillUnsavedWork(Rig r)
    {
        Assert.False(r.Src.IsEditable);                      // the roll cannot be painted ...
        Assert.Equal(1, r.Vm.DirtyCount);                    // ... but the work painted before it is still there
        Assert.True(r.Vm.ShowSave);
        Assert.True(r.Vm.SaveCommand.CanExecute(null));
        Assert.Equal("unsaved depth on 1 variant", r.Vm.FooterText);
    }

    [AvaloniaFact]
    public async Task Rerolling_into_a_partial_alpha_roll_keeps_Save_and_makes_Back_ask()
    {
        var r = PaintedLock();
        MakeEveryBodyPartial(r);
        r.Vm.RerollCommand.Execute(null);
        AssertStillUnsavedWork(r);

        await r.Vm.BackCommand.ExecuteAsync(null);
        Assert.IsType<LeaveDialogViewModel>(r.Dialogs.Active);
        Assert.Equal(0, r.Nav.BackCount);
    }

    [AvaloniaFact]
    public async Task Rerolling_into_a_roll_that_cannot_cook_keeps_Save_and_makes_Back_ask()
    {
        var r = PaintedLock();
        MakeBookUncookable(r);
        r.Vm.RerollCommand.Execute(null);
        Assert.NotNull(r.Src.Problem);
        AssertStillUnsavedWork(r);

        await r.Vm.BackCommand.ExecuteAsync(null);
        Assert.IsType<LeaveDialogViewModel>(r.Dialogs.Active);
        Assert.Equal(0, r.Nav.BackCount);
    }

    [AvaloniaFact]
    public async Task Save_after_such_a_reroll_still_writes_the_painted_variant()
    {
        var r = PaintedLock();
        MakeEveryBodyPartial(r);
        r.Vm.RerollCommand.Execute(null);

        await r.Vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(0, r.Vm.DirtyCount);
        var live = r.Session.Current!.Recipes.Single(x => x.Manifest.Id == "chest")
            .Ingredients.Single(i => i.Manifest.Id == r.PaintedIngredient);
        Assert.NotEqual(r.DepthBefore, live.Depths[r.PaintedVariant].ToBytes());
    }

    [AvaloniaFact]
    public async Task A_locked_book_still_refuses_that_save()
    {
        // The SAME painted page, locked after the reroll: dirty work is there, so only the lock can refuse.
        var r = PaintedLock();
        MakeEveryBodyPartial(r);
        r.Vm.RerollCommand.Execute(null);
        var before = r.Session.Current;
        r.SetUnlocked(false);

        Assert.Equal(1, r.Vm.DirtyCount);
        Assert.False(r.Src.CanSave);
        await r.Src.SaveAsync();                              // a disabled button is a label: the source refuses too

        Assert.Same(before, r.Session.Current);
        Assert.Equal(1, r.Vm.DirtyCount);
    }
}
