using Nfty.Core.Formats;
using Nfty.Core.Model;

namespace Nfty.Core.Editing;

/// <summary>
/// The whole ingredient being edited: identity, layer kind, colorization, the fixed canvas size, and
/// its variants. Every variant's raster is created at <see cref="Canvas"/> — the recipe's canvas, the
/// single source of truth for the ingredient's size.
/// </summary>
public sealed class IngredientDraft
{
    /// <summary>Stable identifier for the ingredient being built.</summary>
    public string Id { get; set; }
    /// <summary>Display name.</summary>
    public string Name { get; set; }
    /// <summary>Which kind of layer this will be.</summary>
    public LayerKind Kind { get; set; }
    /// <summary>How it is colored; null for a Custom layer.</summary>
    public Colorization? Colorization { get; set; }
    /// <summary>The recipe's canvas, which every variant must match.</summary>
    public Dimensions Canvas { get; }
    /// <summary>The variants being edited.</summary>
    public List<VariantDraft> Variants { get; }

    /// <summary>Authored layer block, including portable declarations for a standalone asset.</summary>
    public ItemMetadataBlock? ItemMetadata { get; set; }

    /// <summary>Build an editable layer without rebuilding its metadata from display values. Pixel buffers are
    /// independent copies; depth and component records are immutable.</summary>
    /// <param name="layer">Source ingredient; remains caller-owned.</param>
    /// <param name="canvas">Effective recipe canvas.</param>
    /// <returns>Lossless draft for a supported source.</returns>
    public static IngredientDraft FromLoaded(LoadedIngredient layer, Dimensions canvas)
    {
        UnsupportedSchemaVersionException.Require(layer.Manifest);
        if (layer.Manifest.ItemMetadata?.Format is not (null or 1) || layer.Manifest.Variants.Any(v => v.ItemMetadata?.Format is not null))
            throw new InvalidDataException("Unsupported metadata format for an ingredient draft.");
        RequireLayerId(layer.Manifest.Id);
        IngredientArchive.EnsureUniqueVariantIds(layer.Manifest);
        var ids = layer.Manifest.Variants.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != layer.Manifest.Variants.Count || !ids.SetEquals(layer.VariantImages.Keys) || !ids.IsSupersetOf(layer.Depths.Keys))
            throw new InvalidDataException("Variant IDs do not match artwork/depth keys.");
        var m = layer.Manifest;
        return new(m.Id, m.Name, m.Kind, m.Colorization, canvas, m.Variants.Select(v =>
        {
            var img = layer.VariantImages[v.Id];
            if (img.Frames.Count != 1)
                throw new InvalidDataException("An ingredient draft cannot represent multiple image frames.");
            var depth = layer.Depths.GetValueOrDefault(v.Id);
            if (img.Width != canvas.Width || img.Height != canvas.Height ||
                depth is not null && (depth.Width != canvas.Width || depth.Height != canvas.Height))
                throw new InvalidDataException("Artwork or depth does not match the draft canvas.");
            // A ValueMap can store one intensity and alpha, not three independent RGB channels.
            // Refuse the lossy conversion even for transparent pixels. Custom layers retain exact RGBA.
            if (m.Kind != LayerKind.Custom)
                img.ProcessPixelRows(rows =>
                {
                    for (int y = 0; y < rows.Height; y++)
                        foreach (var pixel in rows.GetRowSpan(y))
                            if (!Imaging.Palette.IsGray(new(pixel.R, pixel.G, pixel.B)))
                                throw new InvalidDataException("Cannot edit a non-grayscale image as a value map without changing its pixels.");
                });
            return new VariantDraft(v.Id, v.Name, v.Weight, ValueMap.FromImage(img),
                m.Kind == LayerKind.Custom ? ColorMap.FromImage(img) : null) { ItemMetadata = v.ItemMetadata, Depth = depth };
        })) { ItemMetadata = m.ItemMetadata };
    }

    /// <summary>Creates a draft ingredient.</summary>
    /// <param name="id">Stable identifier.</param>
    /// <param name="name">Display name.</param>
    /// <param name="kind">Layer kind.</param>
    /// <param name="colorization">Color configuration, or null for Custom.</param>
    /// <param name="canvas">The recipe's canvas (<c>CookBookCanvas.Of</c>), which every variant must match.</param>
    /// <param name="variants">Initial variants.</param>
    public IngredientDraft(string id, string name, LayerKind kind, Colorization? colorization,
        Dimensions canvas, IEnumerable<VariantDraft> variants)
    {
        Id = id;
        Name = name;
        Kind = kind;
        Colorization = colorization;
        Canvas = canvas;
        Variants = variants.ToList();
    }

    /// <summary>Adds a blank variant sized to the canvas. A Custom ingredient's variants are
    /// authored in color, so one gets a blank <see cref="ColorMap"/> as well — without it a
    /// freshly added Custom variant would have nothing to export.</summary>
    /// <param name="id">Stable identifier.</param>
    /// <param name="name">Display name.</param>
    /// <param name="weight">Roll weight.</param>
    /// <returns>The new variant, already added.</returns>
    public VariantDraft AddVariant(string id, string name, double weight)
    {
        RequireEditableGrammar();
        RequireNewId(id);
        var v = new VariantDraft(id, name, weight, ValueMap.ForCanvas(Canvas),
            Kind == LayerKind.Custom ? ColorMap.ForCanvas(Canvas) : null);
        Variants.Add(v);
        return v;
    }

    /// <summary>Appends a copy of an existing variant (same weight, cloned pixels) under a new
    /// id/name. Both rasters are cloned when both exist — copying only the value-map would give a
    /// Custom variant a gray ghost for artwork and silently block its save.</summary>
    /// <param name="sourceId">The variant to copy.</param>
    /// <param name="newId">The copy's identifier.</param>
    /// <param name="newName">The copy's display name.</param>
    /// <returns>The copy, already added.</returns>
    /// <exception cref="InvalidOperationException">The source is absent, or the new id is taken.</exception>
    public VariantDraft DuplicateVariant(string sourceId, string newId, string newName)
    {
        RequireEditableGrammar();
        var src = Variants.FirstOrDefault(v => v.Id == sourceId)
            ?? throw new InvalidOperationException($"No variant '{sourceId}' in ingredient '{Id}'.");
        RequireNewId(newId);
        var copy = new VariantDraft(newId, newName, src.Weight, src.Map.Clone(), src.Color?.Clone())
            { ItemMetadata = src.ItemMetadata, Depth = src.Depth };
        Variants.Add(copy);
        return copy;
    }

    /// <summary>Removes a variant by id. Throws if it is absent (the caller enforces any minimum count).</summary>
    /// <param name="id">Id of the variant to remove.</param>
    /// <exception cref="InvalidOperationException">The ingredient has no variant with that id.</exception>
    public void RemoveVariant(string id)
    {
        RequireEditableGrammar();
        var v = Variants.FirstOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException($"No variant '{id}' in ingredient '{Id}'.");
        Variants.Remove(v);
    }

    internal static void RequireLayerId(string id)
    {
        if (!AuthoringContract.IsMemberId(id, "ingredient"))
            throw new InvalidDataException("The ingredient ID cannot be used as an archive member name.");
    }

    private void RequireNewId(string id)
    {
        RequireLayerId(Id);
        if (!AuthoringContract.IsMemberId(id, "variant"))
            throw new InvalidDataException("The variant ID cannot be used as an archive member name.");
        if (Variants.Any(v => ArchiveInputBudget.MemberComparer.Equals(v.Id, id)))
            throw new InvalidOperationException("The variant ID collides with an existing archive member.");
    }

    private void RequireEditableGrammar()
    {
        if (ItemMetadata?.Format is not (null or 1) || Variants.Any(v => v.ItemMetadata?.Format is not null))
            throw new InvalidDataException("Cannot modify variants with an unsupported metadata grammar.");
    }
}
