using System.Text;

namespace Nfty.Core.Publish.Profiles;

/// <summary>Independent target checks. Marketplace validity is distinct from eligibility for a rarity ranking.</summary>
public static class PublicTokenLint
{
    internal const int MaxRows = 16_384;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] PercentSuffixes = ["percentage", "percent", "pct"];

    internal static int TextBytes(string value)
    {
        try { return StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException) { throw new InvalidDataException("Public text contains an unpaired UTF-16 surrogate."); }
    }

    /// <summary>True for a reserved statistics alias in a binding label or any segment of a component pointer.
    /// This guards known statistical fields; it does not infer secrets in explicitly approved arbitrary text.</summary>
    /// <param name="nameOrPath">A proposed trait name or component pointer.</param>
    /// <returns>True when it uses a reserved statistical alias; false otherwise.</returns>
    public static bool IsReservedRateAlias(string? nameOrPath)
    {
        if (nameOrPath is null) return false;
        TextBytes(nameOrPath);
        foreach (var part in nameOrPath.Split(['/', ':'], StringSplitOptions.RemoveEmptyEntries))
        {
            string normalized = part.Normalize(NormalizationForm.FormKC);
            string n = string.Concat(normalized.Where(char.IsLetterOrDigit)).ToLowerInvariant();
            if (normalized.Contains('%') && n is ("rarity" or "drop")) return true;
            // Percent spellings describe the same statistical quantity. Normalize the suffix once
            // rather than keeping an incomplete Cartesian product of name and suffix aliases.
            foreach (var suffix in PercentSuffixes)
            {
                if (!n.EndsWith(suffix, StringComparison.Ordinal)) continue;
                n = n[..^suffix.Length];
                if (n is "rarity" or "drop") return true;
                break;
            }
            if (n is "drawcount" or "numberofdraws" or "calculatedrarity" or "computedrarity" or "rarityscore"
                or "droprate" or "droprates" or "rates" or "odds" or "chance" or "dropfrequency"
                or "probability" or "relativefrequency" or "frequency" or "rank" or "calculatedrank" or "rarityrank"
                or "marketplacerank" or "raritypct" or "raritypercentage" or "numerator" or "denominator"
                or "count" or "weight" or "weights" or "setsize" or "poolweight" or "distribution" or "distributiontable"
                or "report" or "reports" or "reporturi" or "reporturl" or "reportlink" or "reportpath" or "reportref"
                or "lowerbound" or "observedcount" or "selectioncount" or "recipeweight" or "variantweight"
                or "droppercentage" or "droppct" or "poolid" or "poolrevision" or "pity" or "draws"
                || n.EndsWith("droprate", StringComparison.Ordinal) || n.EndsWith("droprates", StringComparison.Ordinal)
                || n.EndsWith("dropchance", StringComparison.Ordinal) || n.EndsWith("probability", StringComparison.Ordinal)
                || n.EndsWith("dropodds", StringComparison.Ordinal) || n is "generationodds" or "selectionodds"
                or "observedfrequency" or "generationrate" or "gamerate" or "gamedroprates")
                return true;
        }
        return false;
    }

    /// <summary>
    /// Reports token-local issues with OpenSea's automatic OpenRarity ranking criteria, not errors in OpenSea JSON.
    /// ERC-721 status must come from the caller; a token file cannot establish it. The collection-wide traits,
    /// reveal state and remaining policy still need review.
    /// </summary>
    /// <param name="token">The projected token to check without changing its traits.</param>
    /// <param name="erc721Collection">Whether the caller independently identified an ERC-721 collection.</param>
    /// <returns>Advisory messages about ranking eligibility, not token validity.</returns>
    public static IReadOnlyList<string> OpenRarity(PublicToken token, bool erc721Collection)
    {
        ArgumentNullException.ThrowIfNull(token);
        var warnings = new List<string>();
        if (!erc721Collection) warnings.Add("Automatic OpenRarity rankings require an ERC-721 collection.");
        var traits = token.GetTraits();
        if (traits.Count == 0) warnings.Add("Automatic OpenRarity rankings require trait information.");
        if (traits.Any(t => t.Value.Number is not null))
            warnings.Add("Numeric traits are valid metadata, but automatic OpenRarity rankings require string traits.");
        return warnings.AsReadOnly();
    }

    internal static void CheckShape(PublicToken token)
    {
        if (string.IsNullOrWhiteSpace(token.Name) || token.Description is null)
            throw new InvalidDataException("Invalid public token display text.");
        ValidateMediaReference(token.Image, "images/", ".png");
        if (token is OpenSeaToken op)
        {
            if (op.AnimationUrl is not null) ValidateMediaReference(op.AnimationUrl, "models/", ".glb", ".gltf");
            if (op.ExternalUrl is not null && (!PublicProfile.SafeAbsolute(op.ExternalUrl) ||
                MarketplaceRules.WebUrlProblem(op.ExternalUrl, "Website") is not null))
                throw new InvalidDataException("Invalid external token URL.");
        }
        if (token is Erc1155Token { Decimals: < 0 })
            throw new InvalidDataException("Token decimals must be nonnegative.");
        var traits = token.GetTraits();
        if (traits.Count > MaxRows) throw new InvalidDataException("Too many public traits.");
        long size = TextBytes(token.Name) + (long)TextBytes(token.Description) + TextBytes(token.Image);
        if (token is OpenSeaToken o) size += (long)(o.AnimationUrl is string a ? TextBytes(a) : 0)
            + (o.ExternalUrl is string e ? TextBytes(e) : 0);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in traits)
        {
            if (t?.Value is null) throw new InvalidDataException("A public trait has no scalar value.");
            PublicProjection.Reserve(t.Name, names);
            // Already-visible visual names are not statistical bindings (e.g. a character with military Rank).
            size += TextBytes(t.Name) + (long)(t.Value.Text is string s ? TextBytes(s) : 1);
        }
        if (size > PublicToken.MaxBytes) throw new InvalidDataException("Token exceeds the public metadata budget.");
    }

    private static void ValidateMediaReference(string value, string dir, params string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(value) || !extensions.Any(e => value.EndsWith(e, StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid token media reference.");
        if (PublicProfile.SafeAbsolute(value)) return;
        if (!value.StartsWith(dir, StringComparison.Ordinal)) throw new InvalidDataException("Invalid local token media location.");
        string file = value[dir.Length..];
        int dot = file.IndexOf('.');
        if (dot < 1 || file[..dot].Any(c => !char.IsAsciiDigit(c)) || !extensions.Contains(file[dot..], StringComparer.Ordinal))
            throw new InvalidDataException("Local token media reference must be a planned NFTY filename.");
    }
}
