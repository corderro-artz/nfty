using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nfty.Core.Model;

namespace Nfty.Core.Formats;

/// <summary>Native JSON scalars, lists and objects. Reads never pass through double or a DOM.</summary>
internal sealed class MetadataValueConverter : JsonConverter<MetadataValue>
{
    public override bool HandleNull => true;

    public override MetadataValue Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        int nodes = 0;
        return ReadAt(ref reader, 1, ref nodes);
    }

    private static MetadataValue ReadAt(ref Utf8JsonReader r, int depth, ref int nodes)
    {
        if (depth > 12 || ++nodes > 1024) throw new JsonException("Component value exceeds nesting/node budget.");
        switch (r.TokenType)
        {
            case JsonTokenType.True: return new MetadataValue.Boolean(true);
            case JsonTokenType.False: return new MetadataValue.Boolean(false);
            case JsonTokenType.String: return new MetadataValue.Text(ReadString(ref r));
            case JsonTokenType.Number:
                string token = NumberToken(ref r);
                if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                    return new MetadataValue.Integer(n);
                return new MetadataValue.Number(ParseDecimal(token));
            case JsonTokenType.StartArray:
                var list = new List<MetadataValue>();
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    if (list.Count >= 256) throw new JsonException("Component list exceeds 256 entries.");
                    list.Add(ReadAt(ref r, depth + 1, ref nodes));
                }
                if (r.TokenType != JsonTokenType.EndArray) throw new JsonException("Incomplete list.");
                return new MetadataValue.Sequence(list);
            case JsonTokenType.StartObject:
                var fields = new Dictionary<string,MetadataValue>(StringComparer.Ordinal);
                while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                {
                    if (r.TokenType != JsonTokenType.PropertyName) throw new JsonException("Expected field name.");
                    var name = ReadString(ref r);
                    if (!r.Read() || fields.ContainsKey(name)) throw new JsonException("Missing or duplicate component field.");
                    fields.Add(name, ReadAt(ref r, depth + 1, ref nodes));
                }
                if (r.TokenType != JsonTokenType.EndObject) throw new JsonException("Incomplete object.");
                return new MetadataValue.Object(fields);
            default: throw new JsonException("Expected a non-null component value.");
        }
    }

    internal static string NumberToken(ref Utf8JsonReader r)
    {
        if (r.TokenType != JsonTokenType.Number || RawLength(ref r) > 128)
            throw new JsonException("Expected a bounded exact number.");
        return r.HasValueSequence ? Encoding.UTF8.GetString(r.ValueSequence.ToArray()) : Encoding.UTF8.GetString(r.ValueSpan);
    }

    internal static decimal ParseDecimal(string token) =>
        decimal.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && ExactDecimal(token, d)
            ? d : throw new JsonException("Numeric value is outside exact decimal precision or range.");

    internal static void WriteDecimal(Utf8JsonWriter w, decimal d)
    {
        var text = d.ToString("0.############################", CultureInfo.InvariantCulture);
        if (!ExactDecimal(text, d)) throw new JsonException("Decimal exceeds format precision.");
        w.WriteRawValue(text);
    }

    private static long RawLength(ref Utf8JsonReader r) => r.HasValueSequence ? r.ValueSequence.Length : r.ValueSpan.Length;
    private static string ReadString(ref Utf8JsonReader r)
    {
        if (RawLength(ref r) > 24576) throw new JsonException("Component string exceeds 4096 UTF-8 bytes.");
        var s = r.GetString()!;
        if (Encoding.UTF8.GetByteCount(s) > 4096) throw new JsonException("Component string exceeds 4096 UTF-8 bytes.");
        return s;
    }

    // Decimal.TryParse can round. Compare normalized coefficient and exponent to the original token.
    private static bool ExactDecimal(string token, decimal d)
    {
        static (string Digits, long Exp) Norm(string input)
        {
            bool neg = input.StartsWith('-');
            if (neg) input = input[1..];
            int at = input.IndexOfAny(['e','E']);
            long exp = 0;
            if (at >= 0)
            {
                if (!int.TryParse(input[(at + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                    return ("invalid", 0);
                exp = parsed;
                input = input[..at];
            }
            int dot = input.IndexOf('.');
            if (dot >= 0) { exp -= input.Length - dot - 1; input = input.Remove(dot, 1); }
            input = input.TrimStart('0');
            if (input.Length == 0) return ("0", 0);
            var digits = input.TrimEnd('0');
            exp += input.Length - digits.Length;
            if (digits.Length > 28 || exp < -28) return ("invalid", 0);
            return ((neg ? "-" : "") + digits, exp);
        }
        var expected = Norm(token);
        return expected.Digits != "invalid" && expected == Norm(d.ToString(CultureInfo.InvariantCulture));
    }

    public override void Write(Utf8JsonWriter w, MetadataValue value, JsonSerializerOptions options)
    {
        int nodes = 0;
        WriteAt(w, value, 1, ref nodes);
    }

    private static void WriteAt(Utf8JsonWriter w, MetadataValue value, int depth, ref int nodes)
    {
        if (depth > 12 || ++nodes > 1024) throw new JsonException("Component value exceeds nesting/node budget.");
        static string Checked(string text) => text is not null && Encoding.UTF8.GetByteCount(text) <= 4096
            ? text : throw new JsonException("Component string exceeds 4096 UTF-8 bytes.");
        switch (value)
        {
            case MetadataValue.Boolean b: w.WriteBooleanValue(b.Value); break;
            case MetadataValue.Integer n: w.WriteNumberValue(n.Value); break;
            case MetadataValue.Number d: WriteDecimal(w, d.Value); break;
            case MetadataValue.Text s: w.WriteStringValue(Checked(s.Value)); break;
            case MetadataValue.Sequence seq:
                if (seq.Items.Count > 256) throw new JsonException("Component list exceeds 256 entries.");
                w.WriteStartArray();
                foreach (var item in seq.Items) WriteAt(w,item,depth + 1,ref nodes);
                w.WriteEndArray(); break;
            case MetadataValue.Object obj:
                w.WriteStartObject();
                foreach (var p in obj.Fields.OrderBy(x => x.Key,StringComparer.Ordinal))
                { w.WritePropertyName(Checked(p.Key)); WriteAt(w,p.Value,depth + 1,ref nodes); }
                w.WriteEndObject(); break;
            default: throw new JsonException("Expected component value.");
        }
    }
}

internal sealed class MetadataBoundConverter : JsonConverter<decimal?>
{
    public override decimal? Read(ref Utf8JsonReader r, Type type, JsonSerializerOptions options) =>
        r.TokenType == JsonTokenType.Null ? null : MetadataValueConverter.ParseDecimal(MetadataValueConverter.NumberToken(ref r));

    public override void Write(Utf8JsonWriter w, decimal? value, JsonSerializerOptions options)
    {
        if (value is decimal d) MetadataValueConverter.WriteDecimal(w, d);
        else w.WriteNullValue();
    }
}
