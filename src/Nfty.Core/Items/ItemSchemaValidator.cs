using System.Globalization;
using System.Text;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Model;
using Nfty.Core.Publish.Profiles;

namespace Nfty.Core.Items;

/// <summary>Owner of a typed authoring block.</summary>
public enum ItemOwnerKind
{
    /// <summary>CookBook registry and shared defaults.</summary>
    Book,
    /// <summary>Recipe specialization and optional definition binding.</summary>
    Recipe,
    /// <summary>Present layer contribution.</summary>
    Ingredient,
    /// <summary>Selected variant contribution.</summary>
    Variant
}

/// <summary>Validates typed declarations and their semantics independently of art, rolling, or transport.</summary>
public static class ItemSchemaValidator
{
    internal static readonly IReadOnlyDictionary<string, ComponentSchema> EmptySchemas =
        new Dictionary<string, ComponentSchema>(StringComparer.Ordinal).AsReadOnly();
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string Segment(string id) => id.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    internal static string RecipeOwner(string id) => "/recipes/" + Segment(id);
    internal static string LayerOwner(string recipe, string id) => recipe + "/ingredients/" + Segment(id);
    internal static void Require(bool condition, string code, string owner, string path, string message)
    {
        if (!condition) throw new ItemFault(code, owner, path, message);
    }
    private static bool ValidLabel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) return false;
        try { return Utf8.GetByteCount(name) <= 4096; }
        catch (EncoderFallbackException) { return false; }
    }

    internal static string TraitName(string? name, string owner)
    {
        Require(ValidLabel(name) && name == name!.Trim(), "trait.name", owner, "/traits",
            "Public trait names must be well-formed Unicode labels without outer whitespace.");
        // NFC is only a comparison key. Some scalar sequences accepted by strict UTF-8 (e.g.
        // U+FFFE) are rejected by the platform normalizer; do not expose its exception or input.
        try { return name!.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { throw new ItemFault("trait.name", owner, "/traits", "Public trait name cannot be normalized."); }
    }

    private static bool Word(string? s) => !string.IsNullOrEmpty(s) && s[0] is >= 'a' and <= 'z'
        && s.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');
    internal static bool Qualified(string? s, bool reserve = true) =>
        s?.Split(':') is [var ns, var name] && Word(ns) && Word(name) && (!reserve || ns != "nfty");
    private static bool FieldName(string? s) => !string.IsNullOrEmpty(s) && char.IsAsciiLetter(s[0]) &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    internal static string[] Pointer(string? path, string owner)
    {
        var p = path?.Split('/') ?? [];
        Require(p.Length is >= 3 and <= 34 && p[0] == "" && Qualified(p[1]) && p.Skip(2).All(FieldName),
            "path.invalid", owner, "", "Expected an exact field pointer beginning with a namespaced component; array indices are not fields.");
        return p[1..];
    }
    internal static ComponentSchema Schema(IReadOnlyDictionary<string, ComponentSchema> schemas, string id, string owner)
    {
        Require(Qualified(id), "schema.id", owner, "", "Component IDs must be lowercase namespaced identifiers outside the reserved namespace.");
        if (!schemas.TryGetValue(id, out var result))
            throw new ItemFault("schema.unresolved", owner, "/" + id, "The referenced schema is not declared in this registry.");
        return result;
    }
    internal static ComponentField FindField(IReadOnlyDictionary<string, ComponentSchema> schemas, string path, string owner, bool publish = false)
    {
        var parts = Pointer(path, owner);
        var fields = Schema(schemas, parts[0], owner).Fields;
        ComponentField? last = null;
        foreach (var name in parts.Skip(1))
        {
            if (fields is null || !fields.TryGetValue(name, out last) || last is null)
                throw new ItemFault("field.unknown", owner, path, "Pointer references an undeclared field or enters a non-object.");
            Require(!publish || last.Public, "trait.private", owner, path, "The target and all enclosing fields must explicitly allow publication.");
            fields = last.Type == "object" ? last.Fields : null;
        }
        return last!;
    }

    /// <summary>Validate one embedded or standalone block against its enclosing schema registry. Unresolved context is an error, never a guessed type.</summary>
    /// <param name="block">The owner block; null means no custom declarations.</param>
    /// <param name="kind">Authoring role of the block.</param>
    /// <param name="owner">Structured owner path used in diagnostics.</param>
    /// <param name="registry">Schemas inherited from the surrounding book, if any.</param>
    /// <param name="standalone">True only for a portable ingredient or recipe root.</param>
    /// <returns>An empty list for valid input, otherwise a redacted diagnostic.</returns>
    public static IReadOnlyList<ItemDiagnostic> ValidateOwner(ItemMetadataBlock? block, ItemOwnerKind kind, string owner,
        IReadOnlyDictionary<string, ComponentSchema>? registry = null, bool standalone = false) =>
        Check(() => ValidateBlock(block, kind, owner, registry ?? block?.Schemas ?? EmptySchemas, standalone));

    internal static IReadOnlyList<ItemDiagnostic> Check(Action action)
    {
        try { action(); return []; }
        catch (ItemFault problem) { return [problem.Diagnostic]; }
    }

    internal static void ValidateBlock(ItemMetadataBlock? block, ItemOwnerKind kind, string owner,
        IReadOnlyDictionary<string, ComponentSchema> schemas, bool standalone = false)
    {
        if (block is null) return;
        Require(Enum.IsDefined(kind) && (!standalone || kind is ItemOwnerKind.Recipe or ItemOwnerKind.Ingredient), "block.role", owner, "", "Unsupported standalone owner role.");
        bool root = kind == ItemOwnerKind.Book || standalone;
        Require(root ? block.Format == 1 : block.Format is null, "block.format", owner, "/format", "Declare format 1 at the asset root only.");
        Require(root || block.Schemas is null, "block.registry", owner, "/schemas", "Embedded declarations inherit the root registry.");
        Require(kind == ItemOwnerKind.Recipe || block.Family is null && block.Revision is null && block.Requires is null,
            "block.role", owner, "", "Only recipes may declare a family/revision or required components.");
        Require(kind is ItemOwnerKind.Book or ItemOwnerKind.Recipe || block.Traits is null, "block.role", owner, "/traits", "Only books and recipes may bind public traits.");
        Require(kind is ItemOwnerKind.Ingredient or ItemOwnerKind.Variant || block.Overrides is null, "block.role", owner, "/overrides", "Only a contributing ingredient or variant may declare leaf overrides.");
        Require(block.Family is null && block.Revision is null || Qualified(block.Family) && block.Revision is > 0,
            "definition.binding", owner, "/family", "Definition bindings require a namespaced family and positive revision together.");
        // Programmatic owners receive exactly the same bounds as JSON inputs.
        try { JsonSerializer.SerializeToUtf8Bytes(block, Json.Options); }
        catch (Exception ex) when (ex is JsonException or EncoderFallbackException or ArgumentException)
        { throw new ItemFault("block.budget", owner, "", "The block exceeds wire limits or contains invalid text or numbers."); }

        if (block.Schemas is { } local)
            foreach (var (id, definition) in local)
            {
                Require(Qualified(id) && definition is { Version: > 0 }, "schema.definition", owner, "", "Schema requires an allowed component ID and positive version.");
                ValidateFields(definition!.Fields, owner, "/" + id, 1);
            }
        if (block.Requires is { } req)
        {
            Require(req.Count == req.Distinct(StringComparer.Ordinal).Count(), "component.duplicate", owner, "/requires", "A required component is repeated.");
            foreach (var id in req) Schema(schemas, id, owner);
        }
        if (block.Values is { } values)
            foreach (var (id, v) in values)
                ValidateObject(v, Schema(schemas, id, owner).Fields, owner, "/" + id, false);
        if (block.Overrides is { } overrides)
        {
            Require(overrides.Distinct(StringComparer.Ordinal).Count() == overrides.Count, "override.duplicate", owner, "/overrides", "An override pointer is repeated.");
            foreach (var p in overrides)
            {
                var f = FindField(schemas, p, owner);
                Require(f.Type != "object" && ItemResolver.At(block.Values, p) is not null, "override.unused", owner, p, "An override must name an exact leaf written by this owner.");
            }
        }
        if (block.Traits is { } bindings)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in bindings)
            {
                Require(b is not null && names.Add(TraitName(b.Name, owner)),
                    "trait.name", owner, "/traits", "Public trait names must be nonempty, unambiguous and unique.");
                var f = FindField(schemas, b!.Path, owner, publish: true);
                // Validate the structural name and pointer first; the projector independently applies
                // the same disclosure policy to snapshots arriving from other native sources.
                Require(!PublicTokenLint.IsReservedRateAlias(b.Name) && !PublicTokenLint.IsReservedRateAlias(b.Path),
                    "trait.rateAlias", owner, "/traits", "A statistical alias cannot be used as a public trait binding.");
                Require(f.Type is "int" or "decimal" or "string", "trait.type", owner, b.Path, "Only explicitly eligible strings or numbers may be published.");
            }
        }
    }

    private static void ValidateFields(IReadOnlyDictionary<string, ComponentField> fields, string owner, string path, int depth)
    {
        foreach (var (name, field) in fields)
        {
            Require(FieldName(name), "schema.fieldName", owner, path, "Field names must begin with an ASCII letter and contain only letters, digits or underscore.");
            ValidateDescriptor(field, owner, path + "/" + name, depth);
        }
    }

    private static void ValidateDescriptor(ComponentField f, string owner, string path, int depth)
    {
        Require(f is not null && depth <= 32, "schema.depth", owner, path, "Invalid or overly deep descriptor.");
        bool numeric = f!.Type is "int" or "decimal";
        Require(numeric || f.Type is "bool" or "string" or "ref" or "list" or "object", "schema.type", owner, path, "Unrecognized field type.");
        Require((f.Type == "object") == (f.Fields is not null) && (f.Type == "list") == (f.Items is not null),
            "schema.children", owner, path, "Only object descriptors have fields; only list descriptors have an element descriptor.");
        Require(numeric || f.Min is null && f.Max is null && f.Unit is null, "schema.bounds", owner, path, "Bounds and units require a numeric field.");
        Require(f.Min is null || f.Max is null || f.Min <= f.Max, "schema.bounds", owner, path, "Minimum exceeds maximum.");
        Require(f.Unit is null || ValidLabel(f.Unit), "schema.unit", owner, path, "Expected a nonempty unit label.");
        if (f.Type == "int")
            foreach (var bound in new[] { f.Min, f.Max }.OfType<decimal>())
                Require(bound == decimal.Truncate(bound) && bound is >= long.MinValue and <= long.MaxValue,
                    "schema.bounds", owner, path, "Integer bounds must be signed 64-bit integers.");
        if (f.Fields is not null) ValidateFields(f.Fields, owner, path, depth + 1);
        if (f.Items is not null) ValidateDescriptor(f.Items, owner, path, depth + 1);
    }

    internal static void ValidateObject(MetadataValue? v, IReadOnlyDictionary<string, ComponentField> fields, string owner, string path, bool complete)
    {
        if (v is not MetadataValue.Object obj)
            throw new ItemFault("value.type", owner, path, "Expected an object.");
        foreach (var (key, child) in obj.Fields)
        {
            if (!fields.TryGetValue(key, out var f)) throw new ItemFault("field.unknown", owner, path, "Value contains an undeclared field.");
            ValidateValue(child, f, owner, path + "/" + key, complete);
        }
        if (complete)
            foreach (var (name, f) in fields)
                Require(!f.Required || obj.Fields.ContainsKey(name), "field.required", owner, path + "/" + name, "Required field is missing from a present component.");
    }

    private static void ValidateValue(MetadataValue v, ComponentField f, string owner, string path, bool complete)
    {
        bool right = f.Type switch
        {
            "bool" => v is MetadataValue.Boolean, "int" => v is MetadataValue.Integer,
            "decimal" => v is MetadataValue.Number or MetadataValue.Integer,
            "string" or "ref" => v is MetadataValue.Text, "object" => v is MetadataValue.Object, "list" => v is MetadataValue.Sequence, _ => false
        };
        Require(right, "value.type", owner, path, "Expected " + f.Type + ".");
        if (v is MetadataValue.Integer or MetadataValue.Number)
        {
            decimal n = v is MetadataValue.Integer i ? i.Value : ((MetadataValue.Number)v).Value;
            Require((f.Min is null || n >= f.Min) && (f.Max is null || n <= f.Max), "value.bounds", owner, path, "Number is outside its declared inclusive bounds.");
        }
        if (v is MetadataValue.Text t)
        {
            try { Require(t.Value is not null && Utf8.GetByteCount(t.Value) <= 4096, "value.string", owner, path, "Invalid or oversized string."); }
            catch (EncoderFallbackException) { throw new ItemFault("value.string", owner, path, "Invalid Unicode scalar sequence."); }
            if (f.Type == "ref")
            {
                // Opaque, namespaced ids, optionally followed by colon-separated local identity parts.
                var parts = t.Value!.Split(':');
                Require(parts.Length >= 2 && Word(parts[0]) && parts.Skip(1).All(p => p.Length > 0 &&
                    p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')),
                    "value.reference", owner, path, "Expected an opaque namespaced definition reference, not a URI or path.");
            }
        }
        if (v is MetadataValue.Object) ValidateObject(v, f.Fields!, owner, path, complete);
        if (v is MetadataValue.Sequence seq)
            foreach (var child in seq.Items) ValidateValue(child, f.Items!, owner, path, true); // list entries are never partially merged
    }

    // Decimal fields accept integer JSON tokens without changing their declared semantic type.
    internal static MetadataValue TypedObject(MetadataValue.Object obj, IReadOnlyDictionary<string, ComponentField> fields) =>
        new MetadataValue.Object(obj.Fields.Select(p => KeyValuePair.Create(p.Key, Typed(p.Value, fields[p.Key]))));

    private static MetadataValue Typed(MetadataValue value, ComponentField field) => (value, field.Type) switch
    {
        (MetadataValue.Integer n, "decimal") => new MetadataValue.Number(n.Value),
        (MetadataValue.Object obj, "object") => TypedObject(obj, field.Fields!),
        (MetadataValue.Sequence seq, "list") => new MetadataValue.Sequence(seq.Items.Select(v => Typed(v, field.Items!))),
        _ => value
    };

    /// <summary>Check portable declarations against the destination without inserting or replacing any schema.</summary>
    /// <param name="portable">Referenced schemas carried by a standalone asset.</param>
    /// <param name="destination">The target book registry before editing.</param>
    /// <param name="owner">Owner path for a conflict or unresolved dependency.</param>
    /// <returns>An empty list on full agreement or a diagnostic; no implicit import.</returns>
    public static IReadOnlyList<ItemDiagnostic> ValidateImport(IReadOnlyDictionary<string, ComponentSchema> portable,
        IReadOnlyDictionary<string, ComponentSchema> destination, string owner) => Check(() =>
    {
        foreach (var (id, schema) in portable)
        {
            var other = Schema(destination, id, owner);
            Require(schema.Version == other.Version && EqualFields(schema.Fields, other.Fields), "schema.conflict", owner, "/" + id,
                "A portable declaration differs from the destination schema; it cannot be silently replaced.");
        }
    });

    private static bool EqualFields(IReadOnlyDictionary<string, ComponentField> a, IReadOnlyDictionary<string, ComponentField> b) =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var other) && EqualField(p.Value, other));

    private static bool EqualField(ComponentField a, ComponentField b) =>
        a.Type == b.Type && a.Unit == b.Unit && a.Required == b.Required && a.Public == b.Public && a.Min == b.Min && a.Max == b.Max &&
        (a.Fields is null ? b.Fields is null : b.Fields is not null && EqualFields(a.Fields, b.Fields)) &&
        (a.Items is null ? b.Items is null : b.Items is not null && EqualField(a.Items, b.Items));

    /// <summary>Validate the schema closure of a reusable recipe and every nested variant without a book or art.</summary>
    /// <param name="recipe">Standalone recipe graph with its portable registry.</param>
    /// <returns>Local schema and ownership diagnostics.</returns>
    public static IReadOnlyList<ItemDiagnostic> ValidateStandalone(PeekedRecipe recipe)
    {
        var diagnostics = new List<ItemDiagnostic>();
        try
        {
            var block = recipe.Manifest.ItemMetadata;
            var schemas = block?.Schemas ?? EmptySchemas;
            string owner = RecipeOwner(recipe.Manifest.Id);
            ValidateBlock(block, ItemOwnerKind.Recipe, owner, schemas, standalone: true);
            foreach (var i in recipe.Ingredients) ValidateIngredient(i, LayerOwner(owner, i.Id), schemas);
            Closure(block, recipe.Ingredients.SelectMany(Blocks).Prepend(block), owner);
            int visits = 8192;
            if (block is not null) ItemResolver.ValidateRecipe(null, recipe, diagnostics, ref visits, default);
        }
        catch (ItemFault problem) { diagnostics.Add(problem.Diagnostic); }
        return diagnostics.AsReadOnly();
    }

    /// <summary>Validate a portable ingredient, including metadata contributed only by a variant.</summary>
    /// <param name="ingredient">Standalone ingredient plus variant contributions.</param>
    /// <returns>Local schema and ownership diagnostics.</returns>
    public static IReadOnlyList<ItemDiagnostic> ValidateStandalone(IngredientManifest ingredient) => Check(() =>
    {
        ValidateIngredient(ingredient, "/ingredient", ingredient.ItemMetadata?.Schemas ?? EmptySchemas, standalone: true);
        Closure(ingredient.ItemMetadata, Blocks(ingredient), "/ingredient");
    });

    private static IEnumerable<ItemMetadataBlock?> Blocks(IngredientManifest i) => i.Variants.Select(v => v.ItemMetadata).Prepend(i.ItemMetadata);

    private static void Closure(ItemMetadataBlock? root, IEnumerable<ItemMetadataBlock?> blocks, string owner)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in blocks.OfType<ItemMetadataBlock>())
        {
            Require(root?.Format == 1, "block.format", owner, "/format", "Portable content requires an explicit format at its root.");
            foreach (var id in b.Values?.Keys ?? []) referenced.Add(id);
            foreach (var id in b.Requires ?? []) referenced.Add(id);
            foreach (var p in b.Overrides ?? []) referenced.Add(Pointer(p, owner)[0]);
            foreach (var t in b.Traits ?? []) referenced.Add(Pointer(t.Path, owner)[0]);
        }
        Require(referenced.SetEquals(root?.Schemas?.Keys ?? []), "schema.closure", owner, "/schemas", "Portable registry must contain exactly the referenced declarations.");
    }

    internal static void ValidateIngredient(IngredientManifest i, string owner, IReadOnlyDictionary<string, ComponentSchema> schemas, bool standalone = false)
    {
        ValidateBlock(i.ItemMetadata, ItemOwnerKind.Ingredient, owner, schemas, standalone);
        foreach (var variant in i.Variants)
            ValidateBlock(variant.ItemMetadata, ItemOwnerKind.Variant, owner + "/variants/" + Segment(variant.Id), schemas);
    }

    /// <summary>Validate owner roles, schemas, inheritance and all bounded legal combinations without decoding or rolling artwork.</summary>
    /// <param name="book">The complete manifest-only authoring graph.</param>
    /// <param name="cancellation">Stops validation without changing input.</param>
    /// <returns>Errors and bounded-coverage warnings; errors block cooking.</returns>
    public static IReadOnlyList<ItemDiagnostic> ValidateBook(PeekedCookBook book, CancellationToken cancellation = default)
    {
        var warnings = new List<ItemDiagnostic>();
        int remainingVisits = 16384; // Bound aggregate cross-product work across an entire book.
        try
        {
            var registry = book.Manifest.ItemMetadata?.Schemas ?? EmptySchemas;
            ValidateBlock(book.Manifest.ItemMetadata, ItemOwnerKind.Book, "/", registry);
            foreach (var r in book.Recipes)
            {
                cancellation.ThrowIfCancellationRequested();
                if (book.Manifest.ItemMetadata is null && r.Manifest.ItemMetadata is null && r.Ingredients.All(i => Blocks(i).All(b => b is null))) continue;
                Require(book.Manifest.ItemMetadata?.Format == 1, "block.format", "/", "/format", "Rich children require the versioned book root.");
                string owner = RecipeOwner(r.Manifest.Id);
                ValidateBlock(r.Manifest.ItemMetadata, ItemOwnerKind.Recipe, owner, registry);
                foreach (var i in r.Ingredients) ValidateIngredient(i, LayerOwner(owner, i.Id), registry);
                ItemResolver.ValidateRecipe(book.Manifest.ItemMetadata!, r, warnings, ref remainingVisits, cancellation);
            }
            return warnings.AsReadOnly();
        }
        catch (ItemFault problem) { warnings.Add(problem.Diagnostic); return warnings.AsReadOnly(); }
    }
}
