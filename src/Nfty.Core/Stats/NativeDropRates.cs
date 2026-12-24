using System.Text.Json.Serialization;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Items;

namespace Nfty.Core.Stats;

/// <summary>Reproducible policy to store alongside the source book identity. Colors, uniqueness
/// rejections and retry exhaustion are not events priced by this algorithm.</summary>
/// <param name="AlgorithmVersion">Pinned version of the native price calculation.</param>
/// <param name="EnumerationBudget">Maximum rule combinations for the whole native normalizer.</param>
/// <param name="UniqueDna">Whether uniqueness was enabled, not an adjustment to the baseline.</param>
/// <param name="ForcedRecipeId">Pinned recipe ID, or null for weighted recipe selection.</param>
public sealed record GenerationRatePolicy(int AlgorithmVersion, long EnumerationBudget, bool UniqueDna,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ForcedRecipeId)
{
    /// <summary>Whether recipe weights were drawn from the book or overridden.</summary>
    public string RecipeMode => ForcedRecipeId is null ? "weightedBook" : "forcedRecipe";
}

/// <summary>Generation probability per legal draw. Exactly one numeric field or an unknown reason is present.</summary>
/// <param name="RecipeMode">Weighted book draw or a forced recipe override.</param>
/// <param name="UniqueDna">Whether uniqueness was enabled, not an adjustment to the baseline.</param>
/// <param name="Certainty">Exact, lower-bound (atLeast), or unknown; never a marketplace rank.</param>
/// <param name="Probability">Finite fraction for an exact result only; zero is a real supplied rate.</param>
/// <param name="LowerBound">Finite lower bound for an atLeast result, otherwise absent.</param>
/// <param name="Reason">Explicit reason for unavailability, or the supplied basis for a state-dependent game rate.</param>
public sealed record NativeGenerationRate(string RecipeMode, bool UniqueDna, string Certainty,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Probability,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? LowerBound,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason)
{
    /// <summary>Event whose price does not include exact color rolls.</summary>
    public string Event => "recipeVariantsAndOmissions";

    /// <summary>The chance is never the odds of the next distinct DNA in a partially filled Set.</summary>
    public string Scope => "legalDrawBeforeUniqueness";
}

/// <summary>Private rate snapshot. Store under native dropRates, never in public attributes or public packages.</summary>
/// <param name="Format">Private contract version; version 1 is supported.</param>
/// <param name="Generation">Computed chance of this legal ID event before uniqueness.</param>
/// <param name="Observed">Actual count and complete source Set denominator for that same event.</param>
/// <param name="Game">Only supplied rows matching this exact pinned definition.</param>
/// <param name="GameUnavailableReason">Reason no game rate applies, omitted when there are matching rows.</param>
public sealed record NativeDropRates(int Format, NativeGenerationRate Generation, ObservedRate Observed,
    IReadOnlyList<GameDropRate> Game,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GameUnavailableReason)
{
    /// <summary>Independent immutable copy of the supplied matching rows.</summary>
    public IReadOnlyList<GameDropRate> Game { get; } = Array.AsReadOnly(Game.ToArray());
}

/// <summary>Per-cook calculator; computes book normalization once and never consumes the generator RNG.</summary>
public sealed class NativeRateCalculator
{
    private readonly BookOdds _odds;

    /// <summary>Prepare once per effective book and roll mode. A missing forced recipe is an input error.</summary>
    /// <param name="book">The effective book manifests, without pixel data.</param>
    /// <param name="uniqueDna">Whether the cook rejects duplicate DNA after the legal draw.</param>
    /// <param name="forcedRecipeId">Pinned recipe ID, or null for a roll under the book weights.</param>
    /// <param name="enumerationBudget">Deterministic combination budget for computing the book's legal mass.</param>
    /// <param name="cancellationToken">Cancels preparation or scoring without advancing the generator.</param>
    public NativeRateCalculator(PeekedCookBook book, bool uniqueDna, string? forcedRecipeId = null,
        long enumerationBudget = UniqueSpace.DefaultEnumerationBudget, CancellationToken cancellationToken = default)
    {
        _odds = SelectionOdds.Prepare(book, forcedRecipeId, enumerationBudget, cancellationToken);
        Policy = new(1, enumerationBudget, uniqueDna, forcedRecipeId);
    }

    /// <summary>Snapshot this under the source context of the native record or cook.</summary>
    public GenerationRatePolicy Policy { get; }

    /// <summary>Price an actual stable-ID event. Unknown is not serialized as zero.</summary>
    /// <param name="recipeId">The accepted recipe's stable ID, never its display label.</param>
    /// <param name="layers">Complete ingredient IDs and selected variant IDs; null marks an explicit omission.</param>
    /// <param name="cancellationToken">Cancels preparation or scoring without advancing the generator.</param>
    /// <returns>The labeled legal-draw probability, floor, or unavailable reason.</returns>
    public NativeGenerationRate Generation(string recipeId, IReadOnlyList<ExactLayerSelection> layers,
        CancellationToken cancellationToken = default)
    {
        var p = _odds.OfIds(recipeId, layers, out var unpricedReason, cancellationToken);
        return p.Certainty switch
        {
            SpaceCertainty.Exact => new(Policy.RecipeMode, Policy.UniqueDna, "exact", p.Probability, null, null),
            SpaceCertainty.AtLeast => new(Policy.RecipeMode, Policy.UniqueDna, "atLeast", null, p.Probability, null),
            _ => new(Policy.RecipeMode, Policy.UniqueDna, "unknown", null, null, unpricedReason),
        };
    }

    /// <summary>Create the immutable per-item snapshot after observing the Set. Game rows are
    /// copied only from an explicitly bound, validated manifest; absent matches are not inferred.</summary>
    /// <param name="recipeId">The accepted recipe's stable ID, never its display label.</param>
    /// <param name="layers">Complete ingredient IDs and selected variant IDs; null marks an explicit omission.</param>
    /// <param name="observed">Prepared counts for the complete source Set, including previous items on extend.</param>
    /// <param name="key">Pinned family, revision and digest; null for art with no game binding.</param>
    /// <param name="gameRates">Optional validated game-supplied table, private to this snapshot.</param>
    /// <param name="cancellationToken">Cancels preparation or scoring without advancing the generator.</param>
    /// <returns>The three separated domains for this one observed native item.</returns>
    public NativeDropRates Snapshot(string recipeId, IReadOnlyList<ExactLayerSelection> layers,
        ObservedSelections observed, DefinitionKey? key = null, BoundGameRates? gameRates = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observed);
        var count = observed.Of(recipeId, layers);
        if (count.Count == 0) throw new InvalidDataException("The item was not observed in its source Set.");
        var game = gameRates?.For(key) ?? [];
        return new(1, Generation(recipeId, layers, cancellationToken), count, game,
            game.Count > 0 ? null : key is null ? "noDefinitionKey" :
            gameRates is null ? "noGameRateManifest" : "noMatchingGameRate");
    }
}
