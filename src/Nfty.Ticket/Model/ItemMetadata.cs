using System.Collections.ObjectModel;

namespace Nfty.Core.Model;

internal static class ItemSnapshot
{
    internal static IReadOnlyDictionary<string,T> Map<T>(IEnumerable<KeyValuePair<string,T>> source) =>
        new ReadOnlyDictionary<string,T>(source.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal));
    internal static IReadOnlyList<T> List<T>(IEnumerable<T> source) => Array.AsReadOnly(source.ToArray());
}

/// <summary>One local, versioned item component schema. Fields are ordinal and private unless explicitly public.</summary>
/// <param name="Version">Positive schema revision.</param>
/// <param name="Fields">Fields understood at this revision.</param>
public sealed record ComponentSchema(int Version, IReadOnlyDictionary<string, ComponentField> Fields)
{
    /// <summary>Ordinal snapshot of the local field descriptors.</summary>
    public IReadOnlyDictionary<string, ComponentField> Fields { get; } = ItemSnapshot.Map(Fields);
}

/// <summary>A nonrecursive schema descriptor; object and list descriptors nest inline. Units are labels, never conversions.</summary>
/// <param name="Type">bool, int, decimal, string, list, object, or ref.</param>
public sealed record ComponentField(string Type)
{
    /// <summary>Inclusive lower numeric bound.</summary>
    public decimal? Min { get; init; }
    /// <summary>Inclusive upper numeric bound.</summary>
    public decimal? Max { get; init; }
    /// <summary>Declared unit; never inferred from pixels.</summary>
    public string? Unit { get; init; }
    /// <summary>Whether the leaf must exist in every present instance of this component.</summary>
    public bool Required { get; init; }
    /// <summary>Whether a binding may expose this field. Every ancestor must also opt in.</summary>
    public bool Public { get; init; }
    /// <summary>Fields of an object.</summary>
    public IReadOnlyDictionary<string, ComponentField>? Fields { get; init => field = value is null ? null : ItemSnapshot.Map(value); }
    /// <summary>Element descriptor of a list.</summary>
    public ComponentField? Items { get; init; }
}

/// <summary>An ordered publication request; authorization of imported content remains external to the file.</summary>
/// <param name="Name">Public attribute name.</param>
/// <param name="Path">JSON pointer relative to unwrapped component values.</param>
/// <param name="Required">Refuse instead of omitting an absent target.</param>
public sealed record TraitBinding(string Name, string Path, bool Required = false);

/// <summary>Versioned authoring declarations for a book, recipe, ingredient, or variant. The enclosing owner determines which declarations are legal.</summary>
public sealed record ItemMetadataBlock
{
    /// <summary>Wire grammar version at a book or standalone asset root.</summary>
    public int? Format { get; init; }
    /// <summary>Declarative registry or portable standalone slice.</summary>
    public IReadOnlyDictionary<string, ComponentSchema>? Schemas { get; init => field = value is null ? null : ItemSnapshot.Map(value); }
    /// <summary>Pinning family assigned by the game author.</summary>
    public string? Family { get; init; }
    /// <summary>Positive revision, paired with Family.</summary>
    public int? Revision { get; init; }
    /// <summary>Component types that have to be present on the accepted item.</summary>
    public IReadOnlyList<string>? Requires { get; init => field = value is null ? null : ItemSnapshot.List(value); }
    /// <summary>Contributions by component id; object values carry the leaf assignments.</summary>
    public IReadOnlyDictionary<string, MetadataValue>? Values { get; init => field = value is null ? null : ItemSnapshot.Map(value); }
    /// <summary>Exact inherited leaf pointers this owner may overwrite.</summary>
    public IReadOnlyList<string>? Overrides { get; init => field = value is null ? null : ItemSnapshot.List(value); }
    /// <summary>Ordered scalar projections requested by this book or recipe.</summary>
    public IReadOnlyList<TraitBinding>? Traits { get; init => field = value is null ? null : ItemSnapshot.List(value); }
}

/// <summary>A JSON-compatible, image-free component value. Null and floating-point approximations are not values.</summary>
public abstract record MetadataValue
{
    private MetadataValue() { }
    /// <summary>A Boolean component value.</summary>
    /// <param name="Value">True or false.</param>
    public sealed record Boolean(bool Value) : MetadataValue;
    /// <summary>A signed 64-bit integer.</summary>
    /// <param name="Value">The exact integer.</param>
    public sealed record Integer(long Value) : MetadataValue;
    /// <summary>A base ten decimal.</summary>
    /// <param name="Value">Exact decimal without binary floating-point conversion.</param>
    public sealed record Number(decimal Value) : MetadataValue;
    /// <summary>An uninterpreted string; the field descriptor distinguishes an opaque reference.</summary>
    /// <param name="Value">The exact text.</param>
    public sealed record Text(string Value) : MetadataValue;
    /// <summary>An ordered list, replaced as a unit during composition.</summary>
    public sealed record Sequence : MetadataValue
    {
        /// <summary>Immutable snapshot of list elements.</summary>
        public IReadOnlyList<MetadataValue> Items { get; }
        /// <summary>Copies the supplied elements in order.</summary>
        /// <param name="items">List to snapshot.</param>
        public Sequence(IEnumerable<MetadataValue> items) => Items = Array.AsReadOnly(items.ToArray());
    }
    /// <summary>A field map merged by ordinal field name.</summary>
    public sealed record Object : MetadataValue
    {
        /// <summary>Immutable snapshot of name to value.</summary>
        public IReadOnlyDictionary<string, MetadataValue> Fields { get; }
        /// <summary>Copies a map, refusing duplicate keys.</summary>
        /// <param name="fields">Fields to snapshot.</param>
        public Object(IEnumerable<KeyValuePair<string, MetadataValue>> fields) =>
            Fields = new System.Collections.ObjectModel.ReadOnlyDictionary<string, MetadataValue>(
                fields.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal));
    }
}
