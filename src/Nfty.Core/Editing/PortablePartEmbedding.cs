using Nfty.Core.Items;
using Nfty.Core.Model;

namespace Nfty.Core.Editing;

/// <summary>Places an already verified standalone part under an explicitly supplied parent registry.
/// The original part is unchanged. Validate the completed parent graph before persisting it.</summary>
internal static class PortablePartEmbedding
{
    internal static IngredientManifest ForParent(IngredientManifest part, ItemMetadataBlock? parent) =>
        part with { ItemMetadata = Embed(part.ItemMetadata, parent) };

    internal static RecipeManifest ForParent(RecipeManifest part, ItemMetadataBlock? parent) =>
        part with { ItemMetadata = Embed(part.ItemMetadata, parent) };

    private static ItemMetadataBlock? Embed(ItemMetadataBlock? child, ItemMetadataBlock? parent)
    {
        if (child is null) return null;
        if (child.Format != 1 || parent?.Format != 1)
            throw new InvalidDataException("Supply the parent metadata format and schema declarations before embedding a portable part.");
        MetadataEdits.Check(ItemSchemaValidator.ValidateImport(child.Schemas ?? ItemSchemaValidator.EmptySchemas,
            parent.Schemas ?? ItemSchemaValidator.EmptySchemas, "/"));
        return PortableAssetEdits.Inherit(child);
    }
}
