using Nfty.Core.Model;

namespace Nfty.Core.Items;

/// <summary>A stable game definition identity. Cosmetic appearances need not be unique per key.</summary>
/// <param name="Family">Game-owned namespaced family.</param>
/// <param name="Revision">Reviewed positive definition revision.</param>
/// <param name="ComponentDigest">SHA-256 of versioned canonical component bytes.</param>
public sealed record DefinitionKey(string Family, int Revision, string ComponentDigest);

/// <summary>One resolved component, detached from mutable authoring manifests.</summary>
/// <param name="Version">Pinned schema revision.</param>
/// <param name="Value">Resolved object; represented as a value to share the wire converter.</param>
public sealed record ResolvedComponent(int Version, MetadataValue Value);

/// <summary>A present or omitted ingredient in paint order; null VariantId is an explicit omission.</summary>
/// <param name="IngredientId">Stable layer id.</param>
/// <param name="VariantId">Stable selected id or null when omitted.</param>
public sealed record ExactLayerSelection(string IngredientId, string? VariantId)
{
    /// <summary>Exact hue, when a colorized appearance is supplied for rendering.</summary>
    public double? ExactH { get; init; }
    /// <summary>Exact saturation, paired with ExactH.</summary>
    public double? ExactS { get; init; }
}

/// <summary>A native, self-describing snapshot of an accepted selection's typed facts. Public attributes are derived, never independently stored.</summary>
/// <param name="Components">Resolved facts, keyed by component id.</param>
/// <param name="Schemas">Referenced portable schema declarations.</param>
/// <param name="Traits">Ordered custom publication mappings.</param>
/// <param name="Key">Game definition key if the recipe requested one.</param>
public sealed record ResolvedItemComponents(IReadOnlyDictionary<string,ResolvedComponent> Components,
    IReadOnlyDictionary<string,ComponentSchema> Schemas, IReadOnlyList<TraitBinding> Traits, DefinitionKey? Key)
{
    /// <summary>Immutable snapshot keyed by ordinal component ID.</summary>
    public IReadOnlyDictionary<string,ResolvedComponent> Components { get; } = Components.ToDictionary(StringComparer.Ordinal).AsReadOnly();
    /// <summary>Immutable snapshot of referenced schemas and their immutable field descriptors.</summary>
    public IReadOnlyDictionary<string,ComponentSchema> Schemas { get; } = Schemas.ToDictionary(StringComparer.Ordinal).AsReadOnly();
    /// <summary>Immutable snapshot in authored publication order.</summary>
    public IReadOnlyList<TraitBinding> Traits { get; } = Array.AsReadOnly(Traits.ToArray());
}
