using System.Globalization;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Output;

namespace Nfty.Core.Publish.Profiles;

/// <summary>A diagnostic diff for an explicitly requested number-to-string conversion. Never stored on the token.</summary>
/// <param name="Trait">The name of the affected public trait.</param>
/// <param name="NumericValue">The original invariant number spelling.</param>
/// <param name="PublishedText">The explicit replacement string, including the unit if supplied.</param>
public sealed record PublicTraitConversion(string Trait, string NumericValue, string PublishedText);

/// <summary>Preview of the exact public document and package entries. Does not itself constitute authorization to upload.</summary>
/// <param name="Token">The projected positive-list document.</param>
/// <param name="Address">The corresponding token and image filenames and URIs.</param>
/// <param name="ModelEntry">The approved model file when an animation URI was emitted; otherwise null.</param>
/// <param name="Conversions">The number-to-string conversions requested by this profile.</param>
public sealed record PublicProjectionResult(PublicToken Token, PublicTokenAddress Address, string? ModelEntry,
    IReadOnlyList<PublicTraitConversion> Conversions);

/// <summary>Pure projection from one verified native record and independent publication settings. Does no I/O.</summary>
public static class PublicProjection
{
    /// <summary>
    /// Builds a new target DTO. Supply the approved collection display prefix, description, ordered visual snapshot
    /// (already including Type), resolved native components, and the final planned package entries of the approved
    /// PNG and optional GLB/glTF. A null model means none is included, even if the source item has one.
    /// Media content, resolved dependencies and independent approval of imported bytes belong to the transport plan.
    /// </summary>
    /// <param name="profile">The target and externally chosen disclosure settings.</param>
    /// <param name="logicalNumber">Original one-based number from the native record.</param>
    /// <param name="displayPrefix">The approved display prefix before the token number.</param>
    /// <param name="description">The exact collection or item text approved for this token.</param>
    /// <param name="visual">Ordered string traits from the immutable visual snapshot, including Type.</param>
    /// <param name="item">Resolved native facts, schema slice and ordered publication bindings.</param>
    /// <param name="imageEntry">The actual approved image entry in the final package plan.</param>
    /// <param name="modelEntry">The approved model entry when included, or null.</param>
    /// <returns>A detached public token, planned filenames and an explicit formatting diff.</returns>
    public static PublicProjectionResult Create(PublicProfile profile, int logicalNumber, string displayPrefix, string description,
        IReadOnlyList<MetadataAttribute> visual, ResolvedItemComponents item, string imageEntry, string? modelEntry = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(visual);
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(displayPrefix) || description is null)
            throw new InvalidDataException("Missing public display text.");
        var a = profile.Address(logicalNumber);
        if (!string.Equals(a.ImageEntry, imageEntry, StringComparison.Ordinal))
            throw new InvalidDataException("Approved image does not match the planned token filename.");
        string? animation = null;
        if (modelEntry is not null)
        {
            var prefix = SetLayout.ModelsDir + "/" + a.Stem;
            if (modelEntry != prefix + ".glb" && modelEntry != prefix + ".gltf")
                throw new InvalidDataException("Approved model does not match a supported planned token filename.");
            if (profile.AllowsExtensions)
            {
                if (profile.ForRelease && profile.ModelBaseUri is null)
                    throw new InvalidDataException("An included public model requires a model base URI for release.");
                animation = profile.ModelBaseUri is null ? modelEntry : profile.ModelBaseUri + Path.GetFileName(modelEntry);
            }
        }

        if (visual.Count > PublicTokenLint.MaxRows || item.Traits.Count > PublicTokenLint.MaxRows - visual.Count)
            throw new InvalidDataException("Too many public trait candidates.");
        var rows = new List<PublicTrait>();
        var conversions = new List<PublicTraitConversion>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool emitsRows = profile.AllowsExtensions || profile.Erc1155Properties;
        bool Include(string name) => emitsRows && (profile.IncludeTraits?.Contains(name) ?? true);
        foreach (var row in visual)
        {
            if (row is null || row.Value is null) throw new InvalidDataException("Missing visual trait data.");
            Reserve(row.Trait_type, names);
            if (Include(row.Trait_type)) rows.Add(new(row.Trait_type, PublicScalar.FromText(row.Value)));
        }
        foreach (var binding in item.Traits)
        {
            if (binding is null) throw new InvalidDataException("Missing public binding.");
            Reserve(binding.Name, names);
            if (PublicTokenLint.IsReservedRateAlias(binding.Name) || PublicTokenLint.IsReservedRateAlias(binding.Path))
                throw new InvalidDataException("A private statistical alias cannot be used as a public binding.");
            var (value, field) = Select(item, binding);
            if (value is null || !Include(binding.Name)) continue;
            PublicScalar scalar;
            if (value is MetadataValue.Text s) scalar = PublicScalar.FromText(s.Value);
            else
            {
                decimal n = value switch
                {
                    MetadataValue.Integer i => i.Value,
                    MetadataValue.Number d => d.Value,
                    _ => throw new InvalidDataException("Unsupported public scalar."),
                };
                if (field.Min is decimal min && n < min || field.Max is decimal max && n > max)
                    throw new InvalidDataException("Bound value exceeds the declared range.");
                if (profile.FormatNumbersWithUnits)
                {
                    var number = n.ToString("0.############################", CultureInfo.InvariantCulture);
                    var formatted = string.IsNullOrEmpty(field.Unit) ? number : number + " " + field.Unit;
                    conversions.Add(new(binding.Name, number, formatted));
                    scalar = PublicScalar.FromText(formatted);
                }
                else scalar = PublicScalar.FromNumber(n);
            }
            rows.Add(new(binding.Name, scalar));
        }

        string id = a.TokenId.ToString(CultureInfo.InvariantCulture);
        string name = displayPrefix + " #" + id;
        string image = profile.ImageBaseUri is null ? a.ImageEntry : profile.ImageBaseUri + Path.GetFileName(a.ImageEntry);
        PublicToken token = profile.Target switch
        {
            PublicTarget.OpenSea or PublicTarget.Erc721OpenSea => new OpenSeaToken(name, description, image, rows,
                animation, a.ExternalUrl),
            PublicTarget.Erc721 => new Erc721Token(name, description, image),
            PublicTarget.Erc1155 => new Erc1155Token(name, description, image, profile.Erc1155Decimals,
                profile.Erc1155Properties ? rows.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal) : null),
            _ => throw new ArgumentOutOfRangeException(nameof(profile)),
        };
        PublicTokenLint.CheckShape(token);
        return new(token, a, animation is null ? null : modelEntry, conversions.AsReadOnly());
    }

    internal static void Reserve(string name, HashSet<string> names)
    {
        if (name is not null) PublicTokenLint.TextBytes(name);
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || !names.Add(name.Normalize()))
            throw new InvalidDataException("Missing, ambiguous or duplicate public trait name.");
    }

    // Resolve only exact explicitly declared object-field bindings. Check the declaration even for an absent
    // optional selection, and every enclosing field (a public leaf under a private object stays private).
    private static (MetadataValue? Value, ComponentField Field) Select(ResolvedItemComponents item, TraitBinding binding)
    {
        if (binding.Path is null || binding.Path.Length > 4096 || !binding.Path.StartsWith('/'))
            throw new InvalidDataException("Invalid public binding pointer.");
        var path = binding.Path[1..].Split('/');
        if (path.Length is < 2 or > 13 || path.Any(string.IsNullOrEmpty) ||
            !item.Schemas.TryGetValue(path[0], out var schema) || schema.Version <= 0)
            throw new InvalidDataException("Public binding has no known schema path.");
        var fields = schema.Fields;
        MetadataValue? current = null;
        if (item.Components.TryGetValue(path[0], out var component))
        {
            if (component.Version != schema.Version || component.Value is not MetadataValue.Object)
                throw new InvalidDataException("Resolved component disagrees with its schema.");
            current = component.Value;
        }
        ComponentField? field = null;
        for (int i = 1; i < path.Length; i++)
        {
            var key = path[i];
            if (!char.IsAsciiLetter(key[0]) || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                !fields.TryGetValue(key, out field) || !field.Public)
                throw new InvalidDataException("Public binding must target an explicitly eligible declared field.");
            if (current is MetadataValue.Object obj) obj.Fields.TryGetValue(key, out current);
            else if (current is not null) throw new InvalidDataException("Public binding crosses a non-object value.");
            if (i < path.Length - 1)
            {
                if (field.Type != "object" || field.Fields is null)
                    throw new InvalidDataException("Public binding crosses a non-object descriptor.");
                fields = field.Fields;
            }
        }
        if (field!.Type is not ("string" or "int" or "decimal"))
            throw new InvalidDataException("Public bindings support only string and numeric fields, never references or containers.");
        if (current is null && binding.Required)
            throw new InvalidDataException("Required public binding has no selected value.");
        if (current is not null && !(field.Type switch
            {
                "string" => current is MetadataValue.Text,
                "int" => current is MetadataValue.Integer,
                "decimal" => current is MetadataValue.Integer or MetadataValue.Number,
                _ => false,
            })) throw new InvalidDataException("Resolved public scalar does not match its declaration.");
        return (current, field);
    }
}
