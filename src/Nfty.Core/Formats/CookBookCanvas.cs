using Nfty.Core.Model;

namespace Nfty.Core.Formats;

/// <summary>
/// The one rule for how big an asset is: <c>recipe.Canvas ?? book.Canvas</c>.
///
/// <para>The CookBook's canvas is the DEFAULT — the size a new recipe starts at and the size of
/// every recipe that states none. A recipe may state its own, so one book can hold recipes of
/// different sizes and cook one Set of mixed-size assets. Every asset of one recipe still has one
/// size. No call site works the rule out inline: a read of <see cref="CookBookManifest.Canvas"/>
/// that means "the size of this asset" goes through here; one that means "the size a NEW recipe
/// starts at" keeps reading the book.</para>
///
/// <para>"Mixed" is derived (<see cref="IsMixed(LoadedCookBook)"/>), never stored: it is a property
/// of the recipes' canvases, so a flag beside them could only ever disagree.</para>
/// </summary>
public static class CookBookCanvas
{
    /// <summary>A recipe's effective canvas, from manifests alone.</summary>
    /// <param name="book">The book holding the default canvas.</param>
    /// <param name="recipe">The recipe, which may state its own canvas.</param>
    /// <returns>The recipe's canvas when it states one, else the book's.</returns>
    public static Dimensions Of(CookBookManifest book, RecipeManifest recipe)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(recipe);
        return recipe.Canvas ?? book.Canvas;
    }

    /// <summary>The effective canvas of one recipe of a loaded book.</summary>
    /// <param name="book">The book.</param>
    /// <param name="recipeId">The recipe's id. Must name a recipe of the book.</param>
    /// <returns>The size every asset of that recipe is rendered at.</returns>
    /// <exception cref="ArgumentException">No recipe of the book has that id.</exception>
    public static Dimensions Of(LoadedCookBook book, string recipeId)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(recipeId);
        foreach (var r in book.Recipes)
            if (string.Equals(r.Manifest.Id, recipeId, StringComparison.Ordinal))
                return Of(book.Manifest, r.Manifest);
        throw new ArgumentException($"The CookBook has no recipe '{recipeId}'.", nameof(recipeId));
    }

    /// <summary>The effective canvas of one recipe of a peeked (manifest-only) book.</summary>
    /// <param name="book">The book.</param>
    /// <param name="recipeId">The recipe's id. Must name a recipe of the book.</param>
    /// <returns>The size every asset of that recipe is rendered at.</returns>
    /// <exception cref="ArgumentException">No recipe of the book has that id.</exception>
    public static Dimensions Of(PeekedCookBook book, string recipeId)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(recipeId);
        foreach (var r in book.Recipes)
            if (string.Equals(r.Manifest.Id, recipeId, StringComparison.Ordinal))
                return Of(book.Manifest, r.Manifest);
        throw new ArgumentException($"The CookBook has no recipe '{recipeId}'.", nameof(recipeId));
    }

    /// <summary>Every distinct effective canvas of a book's recipes, sorted by width then height.</summary>
    /// <param name="book">The book holding the default canvas.</param>
    /// <param name="recipes">Its recipes.</param>
    /// <returns>Never empty: a book with no recipes reports its default canvas alone.</returns>
    public static IReadOnlyList<Dimensions> Distinct(CookBookManifest book, IEnumerable<RecipeManifest> recipes)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(recipes);
        var sizes = recipes.Select(r => Of(book, r))
            .Distinct()
            .OrderBy(d => d.Width)
            .ThenBy(d => d.Height)
            .ToList();
        if (sizes.Count == 0) sizes.Add(book.Canvas);
        return sizes;
    }

    /// <inheritdoc cref="Distinct(CookBookManifest, IEnumerable{RecipeManifest})"/>
    public static IReadOnlyList<Dimensions> Distinct(LoadedCookBook book)
    {
        ArgumentNullException.ThrowIfNull(book);
        return Distinct(book.Manifest, book.Recipes.Select(r => r.Manifest));
    }

    /// <inheritdoc cref="Distinct(CookBookManifest, IEnumerable{RecipeManifest})"/>
    public static IReadOnlyList<Dimensions> Distinct(PeekedCookBook book)
    {
        ArgumentNullException.ThrowIfNull(book);
        return Distinct(book.Manifest, book.Recipes.Select(r => r.Manifest));
    }

    /// <summary>Whether the book's recipes come in more than one size. Derived, never stored.</summary>
    /// <param name="book">The book.</param>
    /// <returns>True when two recipes' effective canvases differ.</returns>
    public static bool IsMixed(LoadedCookBook book) => Distinct(book).Count > 1;

    /// <inheritdoc cref="IsMixed(LoadedCookBook)"/>
    public static bool IsMixed(PeekedCookBook book) => Distinct(book).Count > 1;
}
