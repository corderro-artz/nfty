using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core.Formats;

namespace Nfty.Core.Publish.Profiles;

/// <summary>Exactly one public JSON scalar. A string containing digits stays a string.</summary>
[JsonConverter(typeof(PublicScalarConverter))]
public sealed record PublicScalar
{
    /// <summary>String content, or null for numbers.</summary>
    public string? Text { get; }
    /// <summary>Exact base-ten numeric content, or null for strings.</summary>
    public decimal? Number { get; }

    private PublicScalar(string text)
    {
        PublicTokenLint.TextBytes(text);
        Text = text;
    }
    private PublicScalar(decimal number) => Number = number;

    /// <summary>Creates a public string without numeric inference.</summary>
    /// <param name="value">The approved Unicode text, kept as a JSON string even when it looks numeric.</param>
    /// <returns>A scalar retaining the original text.</returns>
    public static PublicScalar FromText(string value) => new(value ?? throw new ArgumentNullException(nameof(value)));

    /// <summary>Creates a JSON number only if a conventional binary64 client can round-trip its decimal spelling.</summary>
    /// <param name="value">Exact decimal value from the bound field.</param>
    /// <returns>A numeric JSON scalar that survives the target precision checks.</returns>
    public static PublicScalar FromNumber(decimal value)
    {
        // Even exactly representable larger even integers lie outside the contiguous safe-integer interval.
        const decimal safe = 9_007_199_254_740_991m;
        if (value < -safe || value > safe ||
            MetadataValueConverter.ParseDecimal(((double)value).ToString("R", CultureInfo.InvariantCulture)) != value)
            throw new JsonException("Public numeric trait exceeds the target client's exact decimal round-trip range.");
        return new(value);
    }
}

internal sealed class PublicScalarConverter : JsonConverter<PublicScalar>
{
    public override bool HandleNull => true;
    public override PublicScalar Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => PublicScalar.FromText(reader.GetString()!),
            JsonTokenType.Number => PublicScalar.FromNumber(MetadataValueConverter.ParseDecimal(MetadataValueConverter.NumberToken(ref reader))),
            _ => throw new JsonException("Expected a non-null public string or number."),
        };

    public override void Write(Utf8JsonWriter writer, PublicScalar value, JsonSerializerOptions options)
    {
        if (value?.Number is decimal n) MetadataValueConverter.WriteDecimal(writer, n);
        else if (value?.Text is string s) writer.WriteStringValue(s);
        else throw new JsonException("Expected a non-null public string or number.");
    }
}

/// <summary>One ordered marketplace trait, separate from nfty's string-only visual snapshot.</summary>
/// <param name="Name">The visible trait category in publication order.</param>
/// <param name="Value">Its approved string or numeric value.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PublicTrait([property: JsonPropertyName("trait_type")] string Name, PublicScalar Value);

/// <summary>A positive public shape. No native record, schema, binding, or rate is serialized by this type.</summary>
/// <param name="Name">The published token display name.</param>
/// <param name="Description">The approved human-readable description.</param>
/// <param name="Image">The planned URI of the published image.</param>
public abstract record PublicToken(
    [property: JsonPropertyOrder(-3)] string Name,
    [property: JsonPropertyOrder(-2)] string Description,
    [property: JsonPropertyOrder(-1)] string Image)
{
    /// <summary>Ordered public traits if present. Minimal ERC-721 has none.</summary>
    /// <returns>Ordered display rows; empty when not supported or not supplied.</returns>
    public IReadOnlyList<PublicTrait> GetTraits() => this switch
    {
        OpenSeaToken t => t.Attributes,
        Erc1155Token { Properties: { } p } => p.Select(x => new PublicTrait(x.Key, x.Value)).ToArray(),
        _ => [],
    };

    /// <summary>Serializes one of the library's closed concrete target shapes through the shared wire options.</summary>
    /// <returns>Deterministic UTF-8 bytes containing only the selected public fields.</returns>
    public byte[] ToUtf8()
    {
        if (this is not (OpenSeaToken or Erc721Token or Erc1155Token))
            throw new InvalidDataException("Unknown public token shape.");
        PublicTokenLint.CheckShape(this);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, GetType(), Json.Options);
        if (bytes.Length > MaxBytes) throw new JsonException("Token exceeds the public metadata budget.");
        return bytes;
    }

    internal const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>Reads only the selected public shape, never a native record. This does not authorize publishing it.</summary>
    /// <param name="utf8">Bounded UTF-8 JSON bytes of the public artifact.</param>
    /// <param name="target">Expected wire profile; no shape is inferred from untrusted data.</param>
    /// <returns>The validated view-only token. It contains no native game facts.</returns>
    public static PublicToken Read(ReadOnlySpan<byte> utf8, PublicTarget target)
    {
        if (utf8.Length > MaxBytes) throw new JsonException("Token exceeds the public metadata budget.");
        // In every current target null is not a valid value anywhere. Optional means omitted,
        // not explicitly null. Reject the latter before nullable constructor parameters collapse
        // the two wire forms. Stream through the bounded input without building a second DOM.
        var wire = new Utf8JsonReader(utf8);
        while (wire.Read())
            if (wire.TokenType == JsonTokenType.Null) throw new JsonException("A public token cannot contain JSON null.");
        PublicToken? token = target switch
        {
            PublicTarget.OpenSea or PublicTarget.Erc721OpenSea => JsonSerializer.Deserialize<OpenSeaToken>(utf8, Json.Options),
            PublicTarget.Erc721 => JsonSerializer.Deserialize<Erc721Token>(utf8, Json.Options),
            PublicTarget.Erc1155 => JsonSerializer.Deserialize<Erc1155Token>(utf8, Json.Options),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        if (token is null) throw new JsonException("Expected a public token.");
        PublicTokenLint.CheckShape(token);
        return token;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record OpenSeaToken(string Name, string Description, string Image, IReadOnlyList<PublicTrait> Attributes,
    [property: JsonPropertyName("animation_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AnimationUrl = null,
    [property: JsonPropertyName("external_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExternalUrl = null) : PublicToken(Name, Description, Image)
{
    [JsonPropertyOrder(1)]
    public IReadOnlyList<PublicTrait> Attributes { get; } = Array.AsReadOnly(Attributes.ToArray());
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Erc721Token(string Name, string Description, string Image) : PublicToken(Name, Description, Image);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Erc1155Token(string Name, string Description, string Image,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Decimals = null,
    IReadOnlyDictionary<string, PublicScalar>? Properties = null)
    : PublicToken(Name, Description, Image)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, PublicScalar>? Properties { get; } = Properties?.ToDictionary(StringComparer.Ordinal).AsReadOnly();
}
