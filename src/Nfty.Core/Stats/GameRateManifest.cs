using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core.Formats;
using Nfty.Core.Items;

namespace Nfty.Core.Stats;

/// <summary>The complete conditions for one server-supplied game event; never pool unlike conditions.</summary>
/// <param name="PoolId">Game-owned pool identifier; do not combine distinct pools.</param>
/// <param name="PoolRevision">Positive revision of the game balance table.</param>
/// <param name="Eligibility">Server-declared conditions under which the figure applies.</param>
/// <param name="Draws">Number of draws the supplied figure describes; no extrapolation.</param>
/// <param name="Replacement">Whether draws return outcomes to this pool.</param>
/// <param name="Pity">Game-declared pity state or none; not a client-side policy.</param>
public record GameRateContext(string PoolId, int PoolRevision, string Eligibility, int Draws,
    bool Replacement, string Pity);

/// <summary>One private supplied estimate for the pinned definition, not a probability inferred from artwork.</summary>
/// <param name="PoolId">Game-owned pool identifier; do not combine distinct pools.</param>
/// <param name="PoolRevision">Positive revision of the game balance table.</param>
/// <param name="Eligibility">Server-declared conditions under which the figure applies.</param>
/// <param name="Draws">Number of draws the supplied figure describes; no extrapolation.</param>
/// <param name="Replacement">Whether draws return outcomes to this pool.</param>
/// <param name="Pity">Game-declared pity state or none; not a client-side policy.</param>
/// <param name="Event">The literal pinnedDefinition event, not the chance of a cosmetic family.</param>
/// <param name="Certainty">Exact, lower-bound (atLeast), or unknown; never a marketplace rank.</param>
/// <param name="Probability">Finite fraction for an exact result only; zero is a real supplied rate.</param>
/// <param name="LowerBound">Finite lower bound for an atLeast result, otherwise absent.</param>
/// <param name="Reason">Explicit reason for unavailability, or the supplied basis for a state-dependent game rate.</param>
public sealed record GameDropRate(string PoolId, int PoolRevision, string Eligibility, int Draws,
    bool Replacement, string Pity, string Event, string Certainty,
    [property: JsonConverter(typeof(MetadataBoundConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? Probability = null,
    [property: JsonConverter(typeof(MetadataBoundConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? LowerBound = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null)
    : GameRateContext(PoolId, PoolRevision, Eligibility, Draws, Replacement, Pity)
{
    internal GameRateContext Context => new(PoolId, PoolRevision, Eligibility, Draws, Replacement, Pity);
}

/// <summary>Binds one private game rate to one reviewed family, revision and resolved component digest.</summary>
/// <param name="Target">The exact game definition key to which this row applies.</param>
/// <param name="Rate">Private game-authored context and probability or reason.</param>
public sealed record GameRateRow(DefinitionKey Target, GameDropRate Rate);

/// <summary>Local private, versioned rate input. Targets are declarations, not observations or weights.</summary>
/// <param name="Format">Private contract version; version 1 is supported.</param>
/// <param name="Units">The literal fraction: all figures use the interval [0,1], not percentages.</param>
/// <param name="Targets">Explicit declarations of the pinned definitions covered by this manifest.</param>
/// <param name="Rows">Private, scoped input rows; arbitrary subsets are not normalized.</param>
/// <param name="ExhaustiveExclusiveContexts">Only these explicitly mutually exclusive, exhaustive partitions must total one.</param>
public sealed record GameRateManifest(int Format, string Units, IReadOnlyList<DefinitionKey> Targets,
    IReadOnlyList<GameRateRow> Rows, IReadOnlyList<GameRateContext> ExhaustiveExclusiveContexts)
{
    private const int MaxRows = 65_536;
    internal const int MaxBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions StrictOptions = new(Json.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32,
    };

    /// <summary>Detached ordered declarations of available targets.</summary>
    public IReadOnlyList<DefinitionKey> Targets { get; } = Freeze(Targets);
    /// <summary>Detached list of authored rows.</summary>
    public IReadOnlyList<GameRateRow> Rows { get; } = Freeze(Rows);
    /// <summary>Only these explicitly complete partitions are checked for a total of one.</summary>
    public IReadOnlyList<GameRateContext> ExhaustiveExclusiveContexts { get; } = Freeze(ExhaustiveExclusiveContexts);

    private static IReadOnlyList<T> Freeze<T>(IReadOnlyList<T> list)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (list.Count > MaxRows) throw new InvalidDataException("Game rate manifest exceeds its row limit.");
        return Array.AsReadOnly(list.ToArray());
    }

    /// <summary>Blank editable manifest; duplicate appearances of the same definition produce one target.</summary>
    /// <param name="definitions">Resolved keys; cosmetic appearances may repeat keys.</param>
    /// <returns>A blank v1 manifest with deterministic targets and no invented odds.</returns>
    public static GameRateManifest Template(IEnumerable<DefinitionKey> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var keys = new HashSet<DefinitionKey>();
        foreach (var key in definitions)
        {
            ValidateKey(key);
            keys.Add(key);
            if (keys.Count > MaxRows) throw new InvalidDataException("Game rate template exceeds its target limit.");
        }
        var template = new GameRateManifest(1, "fraction", keys.OrderBy(x => x.Family, StringComparer.Ordinal)
            .ThenBy(x => x.Revision).ThenBy(x => x.ComponentDigest, StringComparer.Ordinal).ToArray(), [], []);
        template.CheckWireBudget();
        return template;
    }

    /// <summary>Parse bounded UTF-8 input in the common wire format, then bind to real resolved definitions.</summary>
    /// <param name="utf8">Bounded UTF-8 manifest, never a public token or live service response.</param>
    /// <param name="resolvedTargets">Keys actually produced by the resolved definitions in scope.</param>
    /// <returns>Validated matching rows, indexed by pinned definition.</returns>
    public static BoundGameRates Read(ReadOnlySpan<byte> utf8, IEnumerable<DefinitionKey> resolvedTargets)
    {
        if (utf8.Length > MaxBytes) throw new InvalidDataException("Game rate manifest exceeds its byte limit.");
        var manifest = JsonSerializer.Deserialize<GameRateManifest>(utf8, StrictOptions)
            ?? throw new InvalidDataException("Missing game rate manifest.");
        return manifest.Bind(resolvedTargets);
    }

    /// <summary>Validate unit, references, context and certainty; emit ordinally ordered immutable rows.
    /// Arbitrary subsets are never normalized. Unknown and a true probability of zero remain distinct.</summary>
    /// <param name="resolvedTargets">Keys actually produced by the resolved definitions in scope.</param>
    /// <returns>An immutable private table safe to snapshot across the Set.</returns>
    public BoundGameRates Bind(IEnumerable<DefinitionKey> resolvedTargets)
    {
        if (Format != 1 || Units != "fraction") throw new InvalidDataException("Unsupported game rate format or units.");
        ArgumentNullException.ThrowIfNull(resolvedTargets);
        var declared = new HashSet<DefinitionKey>();
        foreach (var target in Targets)
        {
            ValidateKey(target);
            if (!declared.Add(target)) throw new InvalidDataException("Duplicate game rate target declaration.");
        }
        // The caller can stream a whole Set, which may refer to the same definition many times.
        var missing = declared.ToHashSet();
        foreach (var target in resolvedTargets) missing.Remove(target);
        if (missing.Count != 0) throw new InvalidDataException("Game rate target does not match a resolved definition.");

        var exhaustive = new Dictionary<GameRateContext, decimal>();
        foreach (var context in ExhaustiveExclusiveContexts)
        {
            ValidateContext(context);
            var key = new GameRateContext(context.PoolId, context.PoolRevision, context.Eligibility, context.Draws,
                context.Replacement, context.Pity);
            if (!exhaustive.TryAdd(key, 0)) throw new InvalidDataException("Duplicate exhaustive game rate context.");
        }

        var identity = new HashSet<(DefinitionKey, GameRateContext)>();
        var grouped = new Dictionary<DefinitionKey, List<GameDropRate>>();
        foreach (var row in Rows)
        {
            if (row?.Target is null || !declared.Contains(row.Target) || row.Rate is null)
                throw new InvalidDataException("Undeclared game rate target or missing rate.");
            var rate = row.Rate;
            ValidateContext(rate);
            if (rate.Event != "pinnedDefinition" || !identity.Add((row.Target, rate.Context)))
                throw new InvalidDataException("Unknown game event or duplicate rate for a target and context.");
            bool valid = rate.Certainty switch
            {
                "exact" => rate.Probability is >= 0 and <= 1 && rate.LowerBound is null,
                "atLeast" => rate.LowerBound is >= 0 and <= 1 && rate.Probability is null,
                "unknown" => rate.Probability is null && rate.LowerBound is null && HasText(rate.Reason),
                _ => false,
            };
            if (!valid || (rate.Reason is not null && !HasText(rate.Reason)))
                throw new InvalidDataException("Game rate must have the value or reason appropriate to its certainty.");
            if ((rate.Draws > 1 || !rate.Replacement || rate.Pity != "none") && !HasText(rate.Reason))
                throw new InvalidDataException("State-dependent or multiple-draw game rates require a supplied basis.");
            // Programmatically authored rows must have the same exact numeric contract as parsed rows.
            if (rate.Probability is { } p) MetadataValueConverter.ParseDecimal(p.ToString(CultureInfo.InvariantCulture));
            if (rate.LowerBound is { } b) MetadataValueConverter.ParseDecimal(b.ToString(CultureInfo.InvariantCulture));
            if (exhaustive.TryGetValue(rate.Context, out var sum))
            {
                if (rate.Certainty != "exact") throw new InvalidDataException("An exhaustive partition requires exact rows.");
                exhaustive[rate.Context] = sum + rate.Probability!.Value;
            }
            if (!grouped.TryGetValue(row.Target, out var list)) grouped[row.Target] = list = [];
            list.Add(rate);
        }
        if (exhaustive.Values.Any(v => v != 1)) throw new InvalidDataException("Exhaustive game rate partition must total one.");
        // Sorting permutes arrays, not their wire size. Measure AND hash the complete normalized
        // v1 manifest in one bounded serializer pass (including keys that have no matching row).
        var keys = declared.OrderBy(k => k.Family, StringComparer.Ordinal).ThenBy(k => k.Revision)
            .ThenBy(k => k.ComponentDigest, StringComparer.Ordinal).ToArray();
        var lookup = grouped.ToDictionary(g => g.Key,
            g => (IReadOnlyList<GameDropRate>)Array.AsReadOnly(OrderContexts(g.Value).ToArray()));
        var ordered = new GameRateManifest(Format, Units, keys,
            keys.Where(lookup.ContainsKey).SelectMany(k => lookup[k].Select(r => new GameRateRow(k, r))).ToArray(),
            OrderContexts(exhaustive.Keys).ToArray());
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ordered.CheckWireBudget(hash);
        return new BoundGameRates(lookup, Convert.ToHexStringLower(hash.GetHashAndReset()), ordered.Targets);
    }

    /// <summary>Write the validated private manifest using exactly the same bytes and ceiling as
    /// the canonical template. Input and size errors leave the supplied stream untouched.</summary>
    /// <param name="destination">Writable stream owned by the caller.</param>
    /// <param name="resolvedTargets">Actual resolved definition keys against which to validate.</param>
    public void Write(Stream destination, IEnumerable<DefinitionKey> resolvedTargets)
    {
        ArgumentNullException.ThrowIfNull(destination);
        Bind(resolvedTargets);
        JsonSerializer.Serialize(destination, this, Json.Options);
    }

    // Exact UTF-8, escaping, field ordering, and indentation are measured by the actual wire
    // writer. Discard the chunks as they arrive rather than allocating a whole oversize payload.
    private void CheckWireBudget(IncrementalHash? hash = null)
    {
        using var counter = new WireByteCounter(hash);
        JsonSerializer.Serialize(counter, this, Json.Options);
    }

    private sealed class WireByteCounter(IncrementalHash? hash) : Stream
    {
        private int _written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > MaxBytes - _written)
                throw new InvalidDataException("Game rate manifest exceeds its byte limit.");
            _written += buffer.Length;
            hash?.AppendData(buffer);
        }
    }

    internal static IOrderedEnumerable<T> OrderContexts<T>(IEnumerable<T> rows) where T : GameRateContext =>
        rows.OrderBy(r => r.PoolId, StringComparer.Ordinal).ThenBy(r => r.PoolRevision)
            .ThenBy(r => r.Eligibility, StringComparer.Ordinal).ThenBy(r => r.Draws)
            .ThenBy(r => r.Replacement).ThenBy(r => r.Pity, StringComparer.Ordinal);

    private static bool HasText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096) return false;
        // JSON replaces unpaired UTF-16 surrogates. Never let that change private text
        // or collapse two distinct game scopes into one when the manifest is reopened.
        for (int i = 0; i < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune) || Rune.IsControl(rune)) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    private static void ValidateContext(GameRateContext? c)
    {
        if (c is null || !HasText(c.PoolId) || !HasText(c.Eligibility) || !HasText(c.Pity) ||
            c.PoolRevision <= 0 || c.Draws <= 0)
            throw new InvalidDataException("Invalid game rate pool, revision, draw count or eligibility context.");
    }

    private static void ValidateKey(DefinitionKey? k)
    {
        if (k is null || !HasText(k.Family) || k.Revision <= 0 || k.ComponentDigest?.Length != 64 ||
            k.ComponentDigest.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new InvalidDataException("Invalid game rate definition key.");
    }
}

/// <summary>Validated lookup, prepared once from a private local manifest.</summary>
public sealed class BoundGameRates
{
    private readonly Dictionary<DefinitionKey, IReadOnlyList<GameDropRate>> _rows;

    // Private source lineage only. No manifest is represented by no BoundGameRates instance,
    // distinct from an explicitly empty bound table with its own reproducible digest.
    internal string SnapshotDigest { get; }

    // Keep even declarations with no rows. An export without the book has to prove
    // every declared target against the verified native Set.
    internal IReadOnlyList<DefinitionKey> Targets { get; }
    internal string? BookDigest { get; }
    internal BoundGameRates ForBook(string? digest) => new(_rows, SnapshotDigest, Targets, digest);

    internal BoundGameRates(Dictionary<DefinitionKey, IReadOnlyList<GameDropRate>> lookup, string snapshotDigest,
        IReadOnlyList<DefinitionKey> targets, string? bookDigest = null)
    {
        _rows = lookup;
        SnapshotDigest = snapshotDigest;
        Targets = targets;
        BookDigest = bookDigest;
    }

    /// <summary>Exact-key lookup. No match means unavailable; no synthetic rate is returned.</summary>
    /// <param name="key">Pinned family, revision and digest; null for art with no game binding.</param>
    /// <returns>Ordinally ordered matching rows, or an empty list.</returns>
    public IReadOnlyList<GameDropRate> For(DefinitionKey? key) =>
        key is not null && _rows.TryGetValue(key, out var rows) ? rows : [];
}
