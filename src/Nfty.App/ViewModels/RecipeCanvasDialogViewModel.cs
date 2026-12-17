using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nfty.App.Services;
using Nfty.Core.Model;

namespace Nfty.App.ViewModels;

/// <summary>
/// The Recipe pane's "Change size…" card: one canvas field and the book default to fall back to.
/// Apply closes the card with itself; the caller reads <see cref="Canvas"/> and persists it through
/// <c>CookBookEdits.SetRecipeCanvas</c>.
/// </summary>
/// <remarks>
/// The pane offers this only on a recipe with no art, because nfty never resizes a picture; Core
/// refuses the edit on its own too, so the card is a convenience, never the guard.
/// </remarks>
public partial class RecipeCanvasDialogViewModel : WizardViewModelBase
{
    private readonly Dimensions _bookCanvas;
    private readonly Dimensions? _current;
    private readonly AspectLink _link = new();

    /// <summary>The recipe's name, so the card is about a thing.</summary>
    public string RecipeName { get; }

    /// <summary>Width in pixels.</summary>
    [ObservableProperty] private int _canvasWidth;
    /// <summary>Height in pixels.</summary>
    [ObservableProperty] private int _canvasHeight;
    /// <summary>Whether the two sides keep their ratio.</summary>
    [ObservableProperty] private bool _canvasLinked = true;

    /// <summary>Opens the card on the recipe's current size.</summary>
    /// <param name="dialogs">The dialog layer.</param>
    /// <param name="recipeName">The recipe's display name.</param>
    /// <param name="current">The canvas the recipe states, or null when it follows the book.</param>
    /// <param name="bookCanvas">The book's default canvas.</param>
    public RecipeCanvasDialogViewModel(IDialogService dialogs, string recipeName, Dimensions? current, Dimensions bookCanvas)
        : base(dialogs)
    {
        RecipeName = recipeName;
        _current = current;
        _bookCanvas = bookCanvas;
        var start = current ?? bookCanvas;
        _canvasWidth = start.Width;
        _canvasHeight = start.Height;
        _link.Capture(start.Width, start.Height);
    }

    partial void OnCanvasLinkedChanged(bool value)
    {
        if (value) _link.Capture(CanvasWidth, CanvasHeight);
    }

    partial void OnCanvasWidthChanged(int value)
    {
        if (_link.WidthChanged(CanvasLinked, value, CanvasHeight) is { } h) _link.Follow(() => CanvasHeight = h);
        Notify();
    }

    partial void OnCanvasHeightChanged(int value)
    {
        if (_link.HeightChanged(CanvasLinked, CanvasWidth, value) is { } w) _link.Follow(() => CanvasWidth = w);
        Notify();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(Canvas));
        OnPropertyChanged(nameof(IsBookDefault));
        OnPropertyChanged(nameof(DefaultNote));
        ApplyCommand.NotifyCanExecuteChanged();
        UseBookDefaultCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Whether the field stands at the book default, which the recipe then follows.</summary>
    public bool IsBookDefault => CanvasWidth == _bookCanvas.Width && CanvasHeight == _bookCanvas.Height;

    /// <summary>The muted line under the field: the default, and whether the recipe will follow it.</summary>
    public string DefaultNote => IsBookDefault
        ? $"Book default {CanvasWords.Of(_bookCanvas)} · the recipe follows the book"
        : $"Book default {CanvasWords.Of(_bookCanvas)}";

    /// <summary>The canvas to write: null at the book default (the recipe states none), else the size.</summary>
    public Dimensions? Canvas => IsBookDefault ? null : new Dimensions(CanvasWidth, CanvasHeight);

    private bool Valid => CanvasWidth > 0 && CanvasHeight > 0 && (long)CanvasWidth * CanvasHeight <= Dimensions.MaxPixels;

    /// <summary>Whether Apply would change anything.</summary>
    private bool CanApply() => Valid && Canvas != _current;

    /// <summary>Puts the field back on the book default.</summary>
    [RelayCommand(CanExecute = nameof(CanUseBookDefault))]
    private void UseBookDefault()
    {
        bool linked = CanvasLinked;
        CanvasLinked = false;   // set both sides as given, not through the ratio
        CanvasWidth = _bookCanvas.Width;
        CanvasHeight = _bookCanvas.Height;
        CanvasLinked = linked;
    }

    private bool CanUseBookDefault() => !IsBookDefault;

    /// <summary>Closes the card with itself; the caller persists <see cref="Canvas"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanApply))]
    private void Apply() => Dialogs.Close(this, this);
}
