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
        var src = Variants.FirstOrDefault(v => v.Id == sourceId)
            ?? throw new InvalidOperationException($"No variant '{sourceId}' in ingredient '{Id}'.");
        if (Variants.Any(v => v.Id == newId))
            throw new InvalidOperationException($"Variant id '{newId}' already exists in ingredient '{Id}'.");
        var copy = new VariantDraft(newId, newName, src.Weight, src.Map.Clone(), src.Color?.Clone());
        Variants.Add(copy);
        return copy;
    }

    /// <summary>Removes a variant by id. Throws if it is absent (the caller enforces any minimum count).</summary>
    /// <param name="id">Id of the variant to remove.</param>
    /// <exception cref="InvalidOperationException">The ingredient has no variant with that id.</exception>
    public void RemoveVariant(string id)
    {
        var v = Variants.FirstOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException($"No variant '{id}' in ingredient '{Id}'.");
        Variants.Remove(v);
    }
}
