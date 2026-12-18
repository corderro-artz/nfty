using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nfty.Core.Formats;
using Nfty.Core.Model;

namespace Nfty.App.ViewModels;

/// <summary>
/// How every screen words a canvas size, and a book's set of them.
/// </summary>
/// <remarks>
/// A book's recipes may each state their own canvas (<see cref="CookBookCanvas"/>), so "the
/// book's size" is one size or several. Every card, row and fact that prints it goes through here,
/// so a book is never "32 × 32" on one screen and "mixed" on the next. Invariant culture: these
/// strings are screenshotted into the manual and compared across machines.
/// </remarks>
public static class CanvasWords
{
    /// <summary>One size, spaced, with a real multiplication sign: <c>32 × 48</c>.</summary>
    /// <param name="size">The size.</param>
    /// <returns>Its words.</returns>
    public static string Of(Dimensions size) =>
        string.Create(CultureInfo.InvariantCulture, $"{size.Width} × {size.Height}");

    /// <summary>One size, closed up for a dense subtitle: <c>32×48</c>.</summary>
    /// <param name="size">The size.</param>
    /// <returns>Its words.</returns>
    public static string Tight(Dimensions size) =>
        string.Create(CultureInfo.InvariantCulture, $"{size.Width}×{size.Height}");

    /// <summary>A book's sizes for a card: <c>32 × 32</c>, or <c>3 sizes</c> when its recipes differ.</summary>
    /// <param name="sizes">Its distinct effective canvases (<see cref="CookBookCanvas.Distinct(LoadedCookBook)"/>).</param>
    /// <returns>Its words.</returns>
    public static string Card(IReadOnlyList<Dimensions> sizes) =>
        sizes.Count == 1 ? Of(sizes[0]) : string.Create(CultureInfo.InvariantCulture, $"{sizes.Count} sizes");

    /// <summary>A book's sizes for a subtitle: <c>32×32</c>, or <c>mixed sizes</c>.</summary>
    /// <param name="sizes">Its distinct effective canvases.</param>
    /// <returns>Its words.</returns>
    public static string Subtitle(IReadOnlyList<Dimensions> sizes) =>
        sizes.Count == 1 ? Tight(sizes[0]) : "mixed sizes";

    /// <summary>Each recipe's size, one per line, for a tooltip: <c>Cat  32 × 32 (default)</c>.</summary>
    /// <param name="book">The book holding the default canvas.</param>
    /// <param name="recipes">Its recipes, in the order to list them.</param>
    /// <returns>The lines, joined; empty for a book with no recipes.</returns>
    public static string PerRecipe(CookBookManifest book, IEnumerable<RecipeManifest> recipes) =>
        string.Join("\n", recipes.Select(r =>
            $"{r.Name}  {Of(CookBookCanvas.Of(book, r))}{(r.Canvas is null ? " (default)" : "")}"));
}
