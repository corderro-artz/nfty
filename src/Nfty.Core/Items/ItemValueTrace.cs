using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core.Model;

namespace Nfty.Core.Items;

/// <summary>One resolution decision. Values are populated only for explicitly requested, trusted local inspection.</summary>
/// <param name="Owner">Authoring owner ID path.</param>
/// <param name="Path">Component pointer.</param>
/// <param name="Reason">Stable decision label.</param>
/// <param name="Previous">Previous value, if local inspection was requested.</param>
/// <param name="Current">New value, if local inspection was requested.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ItemValueTrace(string Owner, string Path, string Reason,
    [property: JsonConverter(typeof(NullableTraceValueConverter))] MetadataValue? Previous = null,
    [property: JsonConverter(typeof(NullableTraceValueConverter))] MetadataValue? Current = null);

// A missing trace observation is not a component value. Delegate every non-null token to the
// strict native component grammar; never enable null for contributed fields or nested values.
internal sealed class NullableTraceValueConverter : JsonConverter<MetadataValue>
{
    public override bool HandleNull => true;
    public override MetadataValue? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? null : JsonSerializer.Deserialize<MetadataValue>(ref reader, options);
    public override void Write(Utf8JsonWriter writer, MetadataValue value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else JsonSerializer.Serialize<MetadataValue>(writer, value, options);
    }
}

/// <summary>Resolved immutable data accompanied by its ordered diagnostic trace.</summary>
/// <param name="Item">Detached facts, schema closure and binding declarations.</param>
/// <param name="Trace">Authoring decisions; never included in public projections.</param>
public sealed record ItemResolution(ResolvedItemComponents Item, IReadOnlyList<ItemValueTrace> Trace)
{
    /// <summary>Immutable snapshot of resolution decisions.</summary>
    public IReadOnlyList<ItemValueTrace> Trace { get; } = Array.AsReadOnly(Trace.ToArray());
}

internal sealed class ItemFault(string code, string owner, string path, string message) : Exception(message)
{
    internal ItemDiagnostic Diagnostic { get; } = new(code, owner, path, message);
}
