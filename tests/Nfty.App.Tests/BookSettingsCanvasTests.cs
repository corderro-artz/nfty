using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nfty.App.ViewModels;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using Xunit;

namespace Nfty.App.Tests;

/// <summary>The book settings card shows the book's default canvas and each recipe's size.</summary>
public class BookSettingsCanvasTests
{
    private static BookSettingsDialogViewModel Card(LoadedCookBook book) =>
        new(new FakeDialogs(), book, null, () => true,
            _ => Task.FromResult(new BookSettingsOutcome(true, [])));

    [Fact]
    public void The_default_text_and_each_rows_size_come_from_the_book()
    {
        using var book = VisualCapture.MixedSizeBook();
        var vm = Card(book);
        Assert.Equal("default 8 × 8", vm.DefaultCanvasText);
        var cat = vm.Weights.Single(w => w.Id == "cat");
        var dog = vm.Weights.Single(w => w.Id == "dog");
        Assert.Equal("8 × 8", cat.SizeText);
        Assert.True(cat.IsDefaultSize);
        Assert.Equal("default canvas", cat.SizeTip);
        Assert.Equal("16 × 16", dog.SizeText);
        Assert.False(dog.IsDefaultSize);
        Assert.Equal("own canvas", dog.SizeTip);
    }

    private static (Window window, Views.BookSettingsDialogView view) Show(LoadedCookBook book)
    {
        var view = new Views.BookSettingsDialogView { DataContext = Card(book) };
        var window = new Window
        {
            Content = view,
            Width = (ShellViewModel.MinWindowWidth - 24) / ShellViewModel.BaseScale,
            Height = (ShellViewModel.MinWindowHeight - ShellViewModel.ChromeReserve) / ShellViewModel.BaseScale,
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, view);
    }

    [AvaloniaFact]
    public void The_card_still_fits_the_smallest_modal_area_with_a_widest_size_and_columns_line_up()
    {
        using var book = VisualCapture.MixedSizeBook();
        var (window, view) = Show(book);
        try
        {
            double areaH = (ShellViewModel.MinWindowHeight - ShellViewModel.ChromeReserve) / ShellViewModel.BaseScale;
            view.Measure(Size.Infinity);
            Assert.True(view.DesiredSize.Height <= areaH + 0.5,
                $"card wants {view.DesiredSize.Height:0.#} of {areaH:0.#}");

            var th = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("th") && t.Text == "SIZE");
            var cells = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("csize")).ToArray();
            Assert.Equal(2, cells.Length);
            double headX = th.TranslatePoint(default, view)!.Value.X;
            Assert.All(cells, c => Assert.Equal(headX, c.TranslatePoint(default, view)!.Value.X, 0.5));

            var ft = new FormattedText("1000 × 1000", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(cells[0].FontFamily, cells[0].FontStyle, cells[0].FontWeight),
                cells[0].FontSize, Brushes.Black);
            Assert.True(ft.Width <= cells[0].Bounds.Width, $"ink {ft.Width:0.#} vs cell {cells[0].Bounds.Width:0.#}");
            Assert.Equal(80, cells[0].Bounds.Width, 0.5);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Default_size_is_muted_and_own_size_is_full_ink()
    {
        using var book = VisualCapture.MixedSizeBook();
        var (window, view) = Show(book);
        try
        {
            var cells = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("csize")).ToArray();
            var muted = cells.Single(c => c.Text == "8 × 8");
            var full = cells.Single(c => c.Text == "16 × 16");
            Assert.DoesNotContain("own", muted.Classes);
            Assert.Contains("own", full.Classes);
            Assert.NotEqual(((ISolidColorBrush)muted.Foreground!).Color, ((ISolidColorBrush)full.Foreground!).Color);
            Assert.Equal(muted.Bounds.Size, full.Bounds.Size);
        }
        finally { window.Close(); }
    }
}
