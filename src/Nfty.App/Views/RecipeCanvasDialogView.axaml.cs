using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Nfty.App.Views;

/// <summary>The Recipe pane's Change size card. Everything is bound.</summary>
public partial class RecipeCanvasDialogView : UserControl
{
    /// <summary>Loads the view.</summary>
    public RecipeCanvasDialogView()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
