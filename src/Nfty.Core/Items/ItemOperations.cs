using Nfty.Core.Model;

namespace Nfty.Core.Items;

/// <summary>Stable wire version for structured item editing, selection preview and diagnostics.</summary>
public static class ItemOperations
{
    /// <summary>The only accepted request and response format.</summary>
    public const int Format = 1;
}

/// <summary>A complete owner block replacement; null removes the override block.</summary>
/// <param name="Owner">Structured owner pointer relative to the supplied archive.</param>
/// <param name="Block">Replacement authoring declarations or null to clear.</param>
public sealed record ItemBlockEdit(string Owner, ItemMetadataBlock? Block);

/// <summary>One atomic batch on one supplied archive. Duplicate owner pointers must be rejected.</summary>
/// <param name="Format">Explicit request version.</param>
/// <param name="Edits">Edits to validate together before changing anything.</param>
public sealed record ItemEditRequest(int Format, IReadOnlyList<ItemBlockEdit> Edits)
{
    /// <summary>Immutable ordered snapshot.</summary>
    public IReadOnlyList<ItemBlockEdit> Edits { get; } = Array.AsReadOnly(Edits.ToArray());
}

/// <summary>One explicit, nonrandom preview of a pinned recipe; not a generated drop.</summary>
/// <param name="Format">Explicit request version.</param>
/// <param name="BookDigest">Exact pinned source archive digest.</param>
/// <param name="RecipeId">Stable recipe ID.</param>
/// <param name="Layers">Complete ordered list including explicit omissions.</param>
public sealed record ItemSelectionRequest(int Format, string BookDigest, string RecipeId,
    IReadOnlyList<ExactLayerSelection> Layers)
{
    /// <summary>Immutable ordered snapshot.</summary>
    public IReadOnlyList<ExactLayerSelection> Layers { get; } = Array.AsReadOnly(Layers.ToArray());
}

/// <summary>Stable machine diagnostics, with no raw private field values.</summary>
/// <param name="Code">Stable error or warning code.</param>
/// <param name="Owner">Structured owner pointer.</param>
/// <param name="Path">Schema or value pointer relative to the owner.</param>
/// <param name="Message">User-readable redacted explanation.</param>
public sealed record ItemDiagnostic(string Code, string Owner, string Path, string Message);

/// <summary>One versioned response. A failed request must not return a pretend successful result.</summary>
/// <typeparam name="T">Operation-specific reference payload.</typeparam>
/// <param name="Format">Response version.</param>
/// <param name="Result">Result payload on success.</param>
/// <param name="Diagnostics">Structured errors or warnings.</param>
public sealed record ItemOperationResponse<T>(int Format, T? Result, IReadOnlyList<ItemDiagnostic> Diagnostics) where T : class
{
    /// <summary>Immutable ordered snapshot.</summary>
    public IReadOnlyList<ItemDiagnostic> Diagnostics { get; } = Array.AsReadOnly(Diagnostics.ToArray());
}
