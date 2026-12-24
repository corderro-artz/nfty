using Nfty.Core.Formats;
using Nfty.Core.Items;

namespace Nfty.Core.Editing;

/// <summary>Local, private inspection of metadata owners, including owners with no block.
/// Owner paths are relative to the archive root and use the same escaping as edits.</summary>
internal static class MetadataOwners
{
    internal static ItemEditRequest Inspect(LoadedCookBook book)
    {
        List<ItemBlockEdit> entries = [new("/", book.Manifest.ItemMetadata)];
        foreach (var recipe in book.Recipes)
            AddRecipe(entries, recipe, ItemSchemaValidator.RecipeOwner(recipe.Manifest.Id));
        return new(ItemOperations.Format, entries);
    }

    internal static ItemEditRequest Inspect(LoadedRecipe recipe)
    {
        List<ItemBlockEdit> entries = [];
        AddRecipe(entries, recipe, "/");
        return new(ItemOperations.Format, entries);
    }

    internal static ItemEditRequest Inspect(LoadedIngredient ingredient)
    {
        List<ItemBlockEdit> entries = [];
        AddIngredient(entries, ingredient, "/");
        return new(ItemOperations.Format, entries);
    }

    private static void AddRecipe(List<ItemBlockEdit> entries, LoadedRecipe recipe, string owner)
    {
        entries.Add(new(owner, recipe.Manifest.ItemMetadata));
        foreach (var layer in recipe.Ingredients)
            AddIngredient(entries, layer, ItemSchemaValidator.LayerOwner(owner == "/" ? "" : owner, layer.Manifest.Id));
    }

    private static void AddIngredient(List<ItemBlockEdit> entries, LoadedIngredient layer, string owner)
    {
        entries.Add(new(owner, layer.Manifest.ItemMetadata));
        foreach (var variant in layer.Manifest.Variants)
            entries.Add(new(VariantOwner(owner, variant.Id), variant.ItemMetadata));
    }

    internal static string VariantOwner(string owner, string id) =>
        (owner == "/" ? "" : owner) + "/variants/" + ItemSchemaValidator.Segment(id);
}
