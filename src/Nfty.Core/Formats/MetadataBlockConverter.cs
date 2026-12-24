using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core.Model;

namespace Nfty.Core.Formats;

// Inspect token sizes and aggregate node counts before binding a block to authoring records.
// The archive reader owns the additional stream/ZIP-wide bounds (including nested archives).
internal sealed class MetadataBlockConverter : JsonConverter<ItemMetadataBlock>
{
    private const int OwnerBytes = 64 * 1024;
    private const int SchemaBytes = 1024 * 1024;
    private const int MaxBytes = OwnerBytes + SchemaBytes;
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Inner = new();

    private static JsonSerializerOptions WithoutSelf(JsonSerializerOptions options) => Inner.GetValue(options, o =>
    {
        var inner = new JsonSerializerOptions(o);
        for (int i = inner.Converters.Count - 1; i >= 0; i--)
            if (inner.Converters[i] is MetadataBlockConverter) inner.Converters.RemoveAt(i);
        return inner;
    });

    public override ItemMetadataBlock Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var scan = reader;
        Check(ref scan);
        return JsonSerializer.Deserialize<ItemMetadataBlock>(ref reader, WithoutSelf(options))
            ?? throw new JsonException("Expected an item metadata block.");
    }

    public override void Write(Utf8JsonWriter writer, ItemMetadataBlock block, JsonSerializerOptions options)
    {
        // A bounded staging buffer ensures an over-budget block is not partly written.
        using var stream = new BoundedStream(MaxBytes);
        JsonSerializer.Serialize(stream, block, WithoutSelf(options));
        var bytes = stream.GetBuffer().AsSpan(0, checked((int)stream.Length));
        var scan = new Utf8JsonReader(bytes);
        if (!scan.Read()) throw new JsonException("Expected an item metadata block.");
        Check(ref scan);
        writer.WriteRawValue(bytes);
    }

    private static void Check(ref Utf8JsonReader r)
    {
        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected an item metadata block.");
        long start = r.TokenStartIndex, registryBytes = 0;
        int count = 1;
        while (r.Read() && r.TokenType != JsonTokenType.EndObject)
        {
            if (r.TokenType != JsonTokenType.PropertyName) throw new JsonException("Expected an item metadata property.");
            bool schemas = r.ValueTextEquals("schemas"u8);
            if (!r.Read()) throw new JsonException("Missing item metadata property value.");
            long before = r.TokenStartIndex;
            if (schemas)
            {
                int registryNodes = 0;
                Inspect(ref r, 1, ref registryNodes, registry: true);
                registryBytes += r.BytesConsumed - before;
                if (registryBytes > SchemaBytes) throw new JsonException("Item registry exceeds 1 MiB.");
            }
            else Inspect(ref r, 1, ref count, registry: false);
            if (r.BytesConsumed - start - registryBytes > OwnerBytes) throw new JsonException("Item metadata block exceeds 64 KiB.");
        }
        if (r.TokenType != JsonTokenType.EndObject || r.BytesConsumed - start - registryBytes > OwnerBytes)
            throw new JsonException("Malformed or oversized item metadata block.");
    }

    private static void Inspect(ref Utf8JsonReader r, int depth, ref int nodes, bool registry)
    {
        if (depth > (registry ? 32 : 12) || ++nodes > (registry ? SchemaBytes : 1024))
            throw new JsonException("Item metadata exceeds depth or node budget.");
        if (r.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
        {
            long raw = r.HasValueSequence ? r.ValueSequence.Length : r.ValueSpan.Length;
            if (raw > 24576 || Encoding.UTF8.GetByteCount(r.GetString()!) > 4096)
                throw new JsonException("Item metadata string exceeds 4096 UTF-8 bytes.");
        }
        else if (r.TokenType == JsonTokenType.StartArray)
        {
            int length = 0;
            while (r.Read() && r.TokenType != JsonTokenType.EndArray)
            {
                if (++length > 256) throw new JsonException("Item metadata list exceeds 256 entries.");
                Inspect(ref r, depth + 1, ref nodes, registry);
            }
            if (r.TokenType != JsonTokenType.EndArray) throw new JsonException("Incomplete list.");
        }
        else if (r.TokenType == JsonTokenType.StartObject)
        {
            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
            {
                if (r.TokenType != JsonTokenType.PropertyName) throw new JsonException("Expected an item metadata field.");
                // Property names use the same size rule, but are not additional value nodes.
                int ignored = 0;
                Inspect(ref r, depth, ref ignored, registry);
                if (!r.Read()) throw new JsonException("Incomplete item metadata value.");
                Inspect(ref r, depth + 1, ref nodes, registry);
            }
            if (r.TokenType != JsonTokenType.EndObject) throw new JsonException("Incomplete object.");
        }
    }

    private sealed class BoundedStream(int max) : MemoryStream
    {
        private void CheckSize(int size)
        {
            if (size > max - Position) throw new JsonException("Item metadata exceeds byte budget.");
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            CheckSize(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            CheckSize(buffer.Length);
            base.Write(buffer);
        }
    }
}
