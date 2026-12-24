using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Nfty.App.Views;

/// <summary>Private item editor, exact selection inspector and native export review.</summary>
public partial class ItemMetadataDialogView : UserControl
{
    /// <summary>Load the modal card.</summary>
    public ItemMetadataDialogView() => AvaloniaXamlLoader.Load(this);
}
