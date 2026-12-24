using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nfty.Core.Model;
using Nfty.Core.Items;
using Nfty.Ticket;

namespace Nfty.Core.Formats;

/// <summary>The one <see cref="JsonSerializerOptions"/> every manifest is read and written with.
/// Serializing with default options silently breaks round-trips, so new manifest code reuses this
/// rather than constructing its own.</summary>
public static class Json
{
    /// <summary>camelCase properties, camelCase enum strings, and the nullability rules that make a
    /// truncated manifest fail at the boundary instead of downstream.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // The platform default is CRLF on Windows and LF elsewhere. Output bytes (including
        // metadata lengths in the Set index) must be identical across platforms.
        NewLine = "\n",
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase), new MetadataValueConverter(), new MetadataBlockConverter() },
        AllowDuplicateProperties = false,

        // A manifest record declares which of its members may be absent, in the type: `Colorization?`
        // and `int? TargetSupply` are optional, `string Id` is not. Without this the declaration was
        // decorative — a manifest of `{"schemaVersion":1}` deserialized happily into a record with
        // every non-nullable member null, the archive reader returned it, and the first thing to
        // touch it threw NullReferenceException. Validator was usually that thing, which is the
        // worst place for it: answering "what is wrong with this book?" is the one job it exists
        // for, and it crashed instead of answering.
        //
        // Turning this on moves the failure to the boundary, where the exception can name the
        // property that is missing. It costs nothing in format compatibility, because the rule
        // CLAUDE.md already sets for schema evolution — every field added after the floor schema
        // (v2, as of the Rise purge of v1) is optional and defaults to absent — is expressed
        // precisely by declaring those fields nullable.
        RespectNullableAnnotations = true,

        // The companion rule, and the one that actually catches a truncated manifest: nullable
        // annotations only reject a member explicitly set to null, while a member that is simply
        // ABSENT leaves the record's constructor parameter at its default. Every optional member
        // already carries a real default in its declaration (`int SchemaVersion = Schema.Current`,
        // `int? TargetSupply = null`), so "has a default" is exactly the line between optional and
        // required here — which is the same line CLAUDE.md draws for schema evolution.
        RespectRequiredConstructorParameters = true,

        // A recipe's `canvas` (schema 3) is written only when the recipe states one, so a book
        // with no overrides writes exactly what schema 2 wrote apart from `schemaVersion`. The
        // record lives in Nfty.Ticket, which references no System.Text.Json and so cannot carry
        // a [JsonIgnore] attribute; the condition is stated here, on the one options instance.
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ConfigureManifestContracts } },
    };

    private static void ConfigureManifestContracts(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object) return;
        if (info.Type == typeof(ItemEditRequest) || info.Type == typeof(ItemBlockEdit) ||
            info.Type == typeof(ItemSelectionRequest) || info.Type == typeof(ExactLayerSelection) ||
            info.Type == typeof(ItemDiagnostic) || (info.Type.IsGenericType &&
            info.Type.GetGenericTypeDefinition() == typeof(ItemOperationResponse<>)))
            info.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        if (info.Type == typeof(ComponentField))
            foreach (var p in info.Properties)
                if (p.Name is "min" or "max") p.CustomConverter = new MetadataBoundConverter();
        if (info.Type == typeof(ItemMetadataBlock) || info.Type == typeof(ComponentSchema) || info.Type == typeof(ComponentField) || info.Type == typeof(TraitBinding))
        {
            info.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            foreach (var p in info.Properties) p.ShouldSerialize = static (_, v) => v is not null;
        }
        foreach (var property in info.Properties)
        {
            if (property.Name == "schemaVersion" && (info.Type == typeof(CookBookManifest)
                || info.Type == typeof(RecipeManifest) || info.Type == typeof(IngredientManifest)))
                property.IsRequired = true;
            if ((property.Name == "canvas" && (info.Type == typeof(RecipeManifest) || info.Type == typeof(MenuRecipe))) || property.Name == "itemMetadata")
                property.ShouldSerialize = static (_, value) => value is not null;
        }
    }
}
