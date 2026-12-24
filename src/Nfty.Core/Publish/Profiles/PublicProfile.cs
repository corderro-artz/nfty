using System.Collections.Frozen;
using System.Globalization;
using Nfty.Core.Output;

namespace Nfty.Core.Publish.Profiles;

/// <summary>Positive public metadata target, independent of archive style and transport.</summary>
public enum PublicTarget
{
    /// <summary>OpenSea display fields and approved traits.</summary>
    OpenSea,
    /// <summary>Strict minimal ERC-721 metadata.</summary>
    Erc721,
    /// <summary>ERC-721 metadata with explicitly selected OpenSea extensions.</summary>
    Erc721OpenSea,
    /// <summary>ERC-1155 metadata; optional decimals and approved display properties.</summary>
    Erc1155,
}

/// <summary>One token's planned local files and public metadata URI. The id was derived once from the logical number.</summary>
/// <param name="TokenId">The exported token id after applying the configured start.</param>
/// <param name="Stem">The media filename without an extension.</param>
/// <param name="ImageEntry">The expected package-relative PNG path.</param>
/// <param name="MetadataEntry">The expected package-relative metadata filename.</param>
/// <param name="TokenUri">The planned public or preview URI, or null while awaiting a metadata directory pin.</param>
public sealed record PublicTokenAddress(int TokenId, string Stem, string ImageEntry, string MetadataEntry, string? TokenUri)
{
    /// <summary>Optional fully resolved website URL for extension profiles, checked after appending the token id.</summary>
    public string? ExternalUrl { get; init; }
}

/// <summary>Explicit public profile settings. Local preview accepts package-relative media; release requires public addresses.</summary>
/// <param name="Target">The public wire shape to produce, independent of the transport.</param>
public sealed record PublicProfile(PublicTarget Target)
{
    /// <summary>Logical number to token id/filename mapping for media and normal token metadata.</summary>
    public SetFiles Files { get; init; } = SetFiles.Default;
    /// <summary>Require absolute configured media and token URIs; still performs no publication.</summary>
    public bool ForRelease { get; init; }
    /// <summary>Base of the uploaded images directory.</summary>
    public string? ImageBaseUri { get; init; }
    /// <summary>Base of the uploaded models directory.</summary>
    public string? ModelBaseUri { get; init; }
    /// <summary>Base of the uploaded token metadata directory.</summary>
    public string? TokenBaseUri { get; init; }
    /// <summary>During a staged metadata-directory pin, its CID cannot be known before the token bytes are sent.
    /// Keep TokenUri null until the returned base address is verified; never invent a provisional public URI.</summary>
    public bool AwaitingTokenDirectoryPin { get; init; }
    /// <summary>Optional explicit public website for OpenSea tokens, followed by the decimal token id.</summary>
    public string? ExternalUrlBase { get; init; }
    /// <summary>Optional ERC-1155 metadata filename template. Supported forms are {id} and {id}.json; default {id}.json.</summary>
    public string? Erc1155FileTemplate { get; init; }
    /// <summary>ERC-1155 token amount decimal places; independent of numeric trait precision.</summary>
    public int? Erc1155Decimals { get; init; }
    /// <summary>Include an ERC-1155 properties object sourced only from the approved rows.</summary>
    public bool Erc1155Properties { get; init; }
    /// <summary>Optional narrowing list for visible trait names; no additional values can be supplied here.</summary>
    public IReadOnlySet<string>? IncludeTraits { get; init => field = value?.ToFrozenSet(StringComparer.Ordinal); }
    /// <summary>Explicitly replace numeric traits with invariant strings, adding the source field's unit when defined.</summary>
    public bool FormatNumbersWithUnits { get; init; }

    /// <summary>Calculates file/URI names from the native logical set number, never from a prior export name.</summary>
    /// <param name="logicalNumber">The original one-based number in the native Set.</param>
    /// <returns>Resolved package filenames and metadata URI for that item.</returns>
    public PublicTokenAddress Address(int logicalNumber)
    {
        if (!Enum.IsDefined(Target)) throw new InvalidDataException("Unsupported public profile.");
        if (logicalNumber < 1 || Files is null || !Files.IsKnown || Files.Start is not (0 or 1))
            throw new InvalidDataException("Expected a positive logical number and a supported token mapping.");
        if (Target != PublicTarget.Erc1155 && (Erc1155FileTemplate is not null || Erc1155Decimals is not null || Erc1155Properties))
            throw new InvalidDataException("ERC-1155 options require the ERC-1155 profile.");
        if (Erc1155Decimals < 0) throw new InvalidDataException("Token decimals must be nonnegative.");
        if (ExternalUrlBase is not null && !AllowsExtensions)
            throw new InvalidDataException("The selected strict profile does not admit external_url.");
        if (Target == PublicTarget.Erc1155 && Erc1155FileTemplate is not (null or "{id}" or "{id}.json"))
            throw new InvalidDataException("ERC-1155 token naming must match its {id} URI template.");
        ValidateBase(ImageBaseUri); ValidateBase(ModelBaseUri); ValidateBase(TokenBaseUri);
        if (AwaitingTokenDirectoryPin && (!ForRelease || TokenBaseUri is not null))
            throw new InvalidDataException("A pending pin is only meaningful for a release with no token directory URI yet.");
        if (ForRelease && (ImageBaseUri is null || TokenBaseUri is null && !AwaitingTokenDirectoryPin))
            throw new InvalidDataException("Release projection requires public media and token base URIs, or an explicit pending metadata pin.");
        if (IncludeTraits?.Any(string.IsNullOrWhiteSpace) == true)
            throw new InvalidDataException("Trait filter contains an empty name.");

        // Start is 0 or 1, and the logical number is a positive Int32; the mapping cannot overflow.
        var id = Files.Id(logicalNumber);
        var stem = Files.Stem(logicalNumber);
        var metadata = Target == PublicTarget.Erc1155
            ? (Erc1155FileTemplate ?? "{id}.json").Replace("{id}", id.ToString("x64", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            : Files.MetadataFile(logicalNumber);
        return new(id, stem, SetLayout.ImagesDir + "/" + Files.ImageFile(logicalNumber), SetLayout.MetadataDir + "/" + metadata,
            AwaitingTokenDirectoryPin ? null : (TokenBaseUri ?? SetLayout.MetadataDir + "/") + metadata)
            { ExternalUrl = ResolveExternalUrl(id) };
    }

    internal bool AllowsExtensions => Target is PublicTarget.OpenSea or PublicTarget.Erc721OpenSea;

    // MarketplaceRules provides the common scheme policy. Reject URI components that make appending a
    // filename ambiguous or could leak credentials. Never include the supplied URI in an error/log.
    private string? ResolveExternalUrl(int id)
    {
        if (ExternalUrlBase is not { } prefix) return null;
        string result = prefix + id.ToString(CultureInfo.InvariantCulture);
        if (!SafeAbsolute(prefix) || MarketplaceRules.WebUrlProblem(prefix, "Website") is not null ||
            !SafeAbsolute(result) || MarketplaceRules.WebUrlProblem(result, "Website") is not null ||
            !string.Equals(new Uri(prefix).Authority, new Uri(result).Authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid public website prefix or completed token URL.");
        return result;
    }

    private static void ValidateBase(string? value)
    {
        if (value is null) return;
        if (value.Length == 0 || MarketplaceRules.BaseUriProblem(value) is not null ||
            !SafeAbsolute(value))
            throw new InvalidDataException("Invalid public base URI. Supply an absolute approved directory URI without credentials, traversal, query or fragment.");
    }

    internal static bool SafeAbsolute(string value)
    {
        if (MarketplaceRules.ImageUriProblem(value) is not null || string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() || uri.UserInfo.Length != 0 ||
            value.Any(c => char.IsControl(c) || c is '\\' or '?' or '#' or '{' or '}')) return false;
        // Do not permit disguised path separators or dot segments in hand-supplied directory addresses.
        foreach (string raw in value.Split('/'))
        {
            string decoded = Uri.UnescapeDataString(raw);
            if (decoded is "." or ".." || decoded.Any(c => char.IsControl(c) || c is '/' or '\\' or '%')) return false;
        }
        return true;
    }
}
