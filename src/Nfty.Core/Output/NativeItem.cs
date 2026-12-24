using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Stats;

namespace Nfty.Core.Output;

/// <summary>Read-only access to a validated private item. A record alone establishes neither
/// ownership nor the presence of the media it describes.</summary>
public sealed class NativeItem
{
    private readonly NftyMetadata _row;
    internal NftyMetadata VerifiedRow => _row;

    internal NativeItem(NftyMetadata row)
    {
        _row = row;
        ResourceHashes = row.Resources!.ToDictionary(r => r.Path, r => r.Sha256, StringComparer.Ordinal).AsReadOnly();
    }

    /// <summary>Read a single native record without its book, Set manifest, or marketplace files.</summary>
    /// <param name="path">Local path to the private item JSON.</param>
    /// <returns>The decoded selection, typed components, media references and rate snapshot.</returns>
    /// <exception cref="InvalidDataException">The item is malformed or unsupported.</exception>
    public static NativeItem Read(string path) => new(SetReader.ReadNativeItem(path));

    /// <summary>Native item format version.</summary>
    public int Format => _row.Format!.Value;
    /// <summary>Identity of the original generated collection.</summary>
    public string SetId => _row.SetId!;
    /// <summary>One-based number within that Set.</summary>
    public int SetNumber => _row.SetNumber;
    /// <summary>Stable recipe identifier.</summary>
    public string RecipeId => _row.Recipe;
    /// <summary>SHA-256 of the exact source archive.</summary>
    public string BookDigest => _row.BookDigest!;
    /// <summary>Visual selection identity, independent of game data.</summary>
    public string Dna => _row.Dna;
    /// <summary>Effective recipe canvas in pixels.</summary>
    public Dimensions Canvas => _row.Canvas!;
    /// <summary>Layer IDs, omissions and exact color selections in paint order.</summary>
    public IReadOnlyList<ExactLayerSelection> Selection => _row.Selection!;
    /// <summary>Typed facts, their schema declarations and optional game definition key.</summary>
    public ResolvedItemComponents Item => _row.Item!;
    /// <summary>Generation, observed and supplied game rates at export time.</summary>
    public NativeDropRates DropRates => _row.DropRates!;
    /// <summary>Set-relative media names and their declared SHA-256 values.</summary>
    public IReadOnlyDictionary<string, string> ResourceHashes { get; }
}
