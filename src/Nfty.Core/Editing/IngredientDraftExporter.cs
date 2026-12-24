using Nfty.Core.Formats;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Editing;

/// <summary>
/// Turns an <see cref="IngredientDraft"/> into the pair the existing
/// <see cref="Formats.IngredientArchive"/> writes: a manifest plus one live image per variant id.
/// Callers own the returned images.
/// </summary>
/// <remarks>
/// <see cref="IngredientDraft.Kind"/> alone decides which raster a variant exports — its
/// <see cref="VariantDraft.Color"/> for Custom, its <see cref="VariantDraft.Map"/> for Dynamic and
/// Static. A variant painted in color still holds both, so reading "whichever is non-null" would
/// quietly export color art from a value-map layer and destroy the layer's color space.
/// </remarks>
public static class IngredientDraftExporter
{
    /// <summary>Materialize a complete ingredient including painted depth; caller owns the new images.</summary>
    /// <param name="draft">Editable layer graph.</param>
    /// <returns>Owned ingredient with all surviving variant metadata and depth payloads.</returns>
    public static LoadedIngredient ExportLoaded(IngredientDraft draft)
    {
        var (manifest, images) = Export(draft); // validates every ID before building either dictionary
        try
        {
            var depths = draft.Variants.Where(v => v.Depth is not null).ToDictionary(v => v.Id, v => v.Depth!, StringComparer.Ordinal);
            return new LoadedIngredient { Manifest = manifest, VariantImages = images, Depths = depths };
        }
        catch
        {
            foreach (var image in images.Values) image.Dispose();
            throw;
        }
    }

    /// <summary>Turns a draft into the manifest and images an <c>.igt</c> is written from.</summary>
    /// <param name="draft">The draft to export.</param>
    /// <returns>The manifest and one image per variant; the caller owns the images.</returns>
    /// <exception cref="InvalidOperationException">Two variants share an id, or a Custom variant has
    /// no color raster to write.</exception>
    public static (IngredientManifest Manifest, IReadOnlyDictionary<string, Image<Rgba32>> Images) Export(
        IngredientDraft draft)
    {
        IngredientDraft.RequireLayerId(draft.Id);
        bool custom = draft.Kind == LayerKind.Custom;

        if (draft.ItemMetadata?.Format is not (null or 1))
            throw new InvalidDataException("Unsupported metadata format for draft export.");
        // Validate every variant BEFORE materialising a single image: rendering as we go would leak
        // each image already built when a later variant turned out to be unexportable.
        var ids = new HashSet<string>(ArchiveInputBudget.MemberComparer);
        foreach (var v in draft.Variants)
        {
            if (v.ItemMetadata?.Format is not null)
                throw new InvalidDataException("Unsupported metadata format for draft export.");
            if (v.Map.Width != draft.Canvas.Width || v.Map.Height != draft.Canvas.Height ||
                v.Color is { } c && (c.Width != draft.Canvas.Width || c.Height != draft.Canvas.Height) ||
                v.Depth is { } d && (d.Width != draft.Canvas.Width || d.Height != draft.Canvas.Height))
                throw new InvalidDataException("A draft raster or depth map does not match the canvas.");
            if (!AuthoringContract.IsMemberId(v.Id, "variant"))
                throw new InvalidDataException("The variant ID cannot be used as an archive member name.");
            if (!ids.Add(v.Id))
                throw new InvalidOperationException($"Duplicate variant id '{v.Id}' in ingredient '{draft.Id}'.");
            if (custom && v.Color is null)
                throw new InvalidOperationException(
                    $"Variant '{v.Name}' in custom ingredient '{draft.Id}' has no image.");
        }

        var variants = draft.Variants.Select(v => new Variant(v.Id, v.Name, v.Weight) { ItemMetadata = v.ItemMetadata }).ToList();
        var manifest = new IngredientManifest(draft.Id, draft.Name, draft.Kind, draft.Colorization, variants) { ItemMetadata = draft.ItemMetadata };
        var images = new Dictionary<string, Image<Rgba32>>(StringComparer.Ordinal);
        try
        {
            foreach (var v in draft.Variants)
                images.Add(v.Id, custom ? v.Color!.ToImage() : v.Map.ToImage());
            return (manifest with { PartialAlpha = Imaging.Opacity.HasPartialAlpha(images.Values) }, images);
        }
        catch
        {
            foreach (var image in images.Values) image.Dispose();
            throw;
        }
    }
}
