using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Nfty.Core.Model;

namespace Nfty.Core.Items;

/// <summary>Version 1 canonical bytes for a resolved component definition, independent of display, art, and game instance state.</summary>
public static class ComponentCanonicalizer
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal const int MaximumBytes = 1_048_576;

    /// <summary>Encode with ordinal object keys, exact numbers and literal Unicode. The merged component limit includes the envelope.</summary>
    /// <param name="components">Resolved component IDs, versions and values.</param>
    /// <returns>The versioned UTF-8 representation without BOM or trailing newline.</returns>
    public static byte[] Encode(IReadOnlyDictionary<string, ResolvedComponent> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        using var stream = new MemoryStream();
        void Put(string text)
        {
            int size = StrictUtf8.GetByteCount(text);
            if (size > MaximumBytes - stream.Length) throw new InvalidDataException("Merged components exceed the canonical byte limit.");
            stream.Write(StrictUtf8.GetBytes(text));
        }
        void String(string s)
        {
            if (s is null || StrictUtf8.GetByteCount(s) > 4096) throw new InvalidDataException("Invalid component string length.");
            Put("\"");
            int start = 0;
            for (int i = 0; i < s.Length; i++)
            {
                string? escaped = s[i] switch
                {
                    '"' => "\\\"", '\\' => "\\\\", '\b' => "\\b", '\f' => "\\f", '\n' => "\\n",
                    '\r' => "\\r", '\t' => "\\t", < ' ' => "\\u" + ((int)s[i]).ToString("x4", CultureInfo.InvariantCulture), _ => null
                };
                if (escaped is null) continue;
                if (i > start) Put(s[start..i]);
                Put(escaped); start = i + 1;
            }
            if (s.Length > start) Put(s[start..]);
            Put("\"");
        }
        void Map<T>(IReadOnlyDictionary<string, T> map, Action<T> write)
        {
            Put("{"); bool first = true;
            foreach (var (key, value) in map.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!first) Put(",");
                first = false; String(key); Put(":"); write(value);
            }
            Put("}");
        }
        void Value(MetadataValue v, int depth)
        {
            if (depth > 32) throw new InvalidDataException("Merged component nesting exceeds its limit.");
            switch (v)
            {
                case MetadataValue.Boolean b: Put(b.Value ? "true" : "false"); break;
                case MetadataValue.Integer n: Put(n.Value.ToString(CultureInfo.InvariantCulture)); break;
                case MetadataValue.Number d:
                    string number = d.Value == 0 ? "0" : d.Value.ToString("0.############################", CultureInfo.InvariantCulture);
                    Formats.MetadataValueConverter.ParseDecimal(number);
                    Put(number); break;
                case MetadataValue.Text s: String(s.Value); break;
                case MetadataValue.Object o: Map(o.Fields, child => Value(child, depth + 1)); break;
                case MetadataValue.Sequence seq:
                    if (seq.Items.Count > 256) throw new InvalidDataException("Component list exceeds 256 entries.");
                    Put("[");
                    for (int i = 0; i < seq.Items.Count; i++) { if (i != 0) Put(","); Value(seq.Items[i], depth + 1); }
                    Put("]"); break;
                default: throw new InvalidDataException("Expected a non-null component value.");
            }
        }
        Put("{\"components\":");
        Map(components, component =>
        {
            if (component is not { Version: > 0, Value: MetadataValue.Object })
                throw new InvalidDataException("Canonical component requires a positive version and object value.");
            Put("{\"value\":"); Value(component.Value, 1);
            Put(",\"version\":"); Put(component.Version.ToString(CultureInfo.InvariantCulture)); Put("}");
        });
        Put(",\"format\":1}"); return stream.ToArray();
    }

    /// <summary>SHA-256 of the exact canonical UTF-8 byte sequence, in lowercase hexadecimal.</summary>
    /// <param name="components">The resolved component snapshot.</param>
    /// <returns>Lowercase hexadecimal SHA-256.</returns>
    public static string Digest(IReadOnlyDictionary<string, ResolvedComponent> components) =>
        Convert.ToHexStringLower(SHA256.HashData(Encode(components)));
}
