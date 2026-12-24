using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Nfty.Core.Formats;
using Nfty.Core.Items;
using Nfty.Core.Model;
using Nfty.Core.Stats;
using Nfty.Ticket;

namespace Nfty.Core.Output;

// One bounded codec for the current working item. Temporary staged records are never valid input.
internal static class NativeItemCodec
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal const long MaxTotal = 4L * 1024 * 1024 * 1024;
    private static readonly JsonSerializerOptions Wire = new(Json.Options)
    {
        MaxDepth = 32,
        Converters = { new LosslessString() },
        // The Stats wire intentionally omits these null constructor arguments. Make only those
        // arguments optional for this private codec; duplicate, required and unknown fields
        // everywhere else remain strict, and completed snapshots are semantically revalidated.
        TypeInfoResolver = Json.Options.TypeInfoResolver!.WithAddedModifier(info =>
        {
            foreach (var p in info.Properties)
                if (info.Type == typeof(GenerationRatePolicy) && p.Name == "forcedRecipeId"
                    || info.Type == typeof(NativeGenerationRate) && p.Name is "probability" or "lowerBound" or "reason"
                    || info.Type == typeof(NativeDropRates) && p.Name == "gameUnavailableReason")
                    p.IsRequired = false;
        })
    };

    internal static bool ValidSetId(string? id) => id is { Length: >= 1 and <= 128 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    internal static bool Digest(string? s) => s is { Length: 64 } && s.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');
    private static bool Label(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 4096;
    internal static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid or inconsistent native item record.");
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false,true);

    internal static string StrictText(string value)
    {
        try
        {
            if (value is null || StrictUtf8.GetByteCount(value) > 4096)
                throw new InvalidDataException("Native strings exceed the 4096-byte limit.");
            return value;
        }
        catch (EncoderFallbackException) { throw new InvalidDataException("Native text must be lossless UTF-8."); }
    }

    private sealed class LosslessString : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader r,Type t,JsonSerializerOptions o) => StrictText(r.GetString()!);
        public override void Write(Utf8JsonWriter w,string value,JsonSerializerOptions o) => w.WriteStringValue(StrictText(value));
        public override string ReadAsPropertyName(ref Utf8JsonReader r,Type t,JsonSerializerOptions o) => StrictText(r.GetString()!);
        public override void WriteAsPropertyName(Utf8JsonWriter w,string value,JsonSerializerOptions o) => w.WritePropertyName(StrictText(value));
    }

    // Utf8JsonWriter writes to a bounded reusable segment, not a growable MemoryStream. Count
    // actual bytes first, so neither the size of an input graph nor its escaped wire length can
    // dictate an over-limit full buffer/destination write. Each ordinary string is bounded above;
    // the strictly bounded metadata-value converter handles its own typed strings.
    private sealed class WireSink(Stream? destination,int limit,CancellationToken ct) : IBufferWriter<byte>
    {
        private byte[] segment = new byte[4096];
        internal int Written { get; private set; }
        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ct.ThrowIfCancellationRequested();
            if (sizeHint > 128*1024) throw new InvalidDataException("Oversized native JSON token.");
            if (sizeHint > segment.Length) segment = new byte[sizeHint];
            return segment;
        }
        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        public void Advance(int count)
        {
            ct.ThrowIfCancellationRequested();
            if ((uint)count > (uint)(limit-Written) || count > segment.Length)
                throw new InvalidDataException("Native metadata exceeds its encoded byte limit.");
            destination?.Write(segment.AsSpan(0,count));
            Written += count;
        }
    }

    private static int Pass<T>(T value,Stream? destination,int limit,CancellationToken ct)
    {
        var sink = new WireSink(destination,limit,ct);
        using var writer = new Utf8JsonWriter(sink,new() { Indented=Wire.WriteIndented, NewLine=Wire.NewLine,
            MaxDepth=Wire.MaxDepth, Encoder=Wire.Encoder });
        JsonSerializer.Serialize(writer,value,Wire);
        writer.Flush();
        return sink.Written;
    }

    internal static byte[] Encode(NftyMetadata m)
    {
        // MetadataValue uses its own converter, so it does not pass through LosslessString.
        // Validate programmatic snapshots too, not just the normal resolver-produced values.
        static void TextIn(MetadataValue value,int depth)
        {
            Check(depth <= 32);
            switch (value)
            {
                case MetadataValue.Text t: StrictText(t.Value); break;
                case MetadataValue.Object obj:
                    foreach (var (key,child) in obj.Fields) { StrictText(key); TextIn(child,depth+1); }
                    break;
                case MetadataValue.Sequence list:
                    foreach (var child in list.Items) TextIn(child,depth+1);
                    break;
            }
        }
        if (m.Item is { } item)
            foreach (var component in item.Components.Values) TextIn(component.Value,0);
        int size = Pass(m,null,MaxBytes,default);
        var bytes = new byte[size];
        using var output = new MemoryStream(bytes,writable:true);
        Check(Pass(m,output,size,default) == size);
        return bytes;
    }

    // Reuse ordinary Json.Options (including its historical text semantics) at the outer
    // gate. Only the stats policy's intentionally omitted null differs. Native rows still
    // use the strict lossless codec and lineage fields are separately bounded/validated.
    private static readonly JsonSerializerOptions HeaderWire=new(Json.Options)
    {
        TypeInfoResolver=Json.Options.TypeInfoResolver!.WithAddedModifier(info=>
        {
            if(info.Type!=typeof(GenerationRatePolicy)) return;
            info.UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow;
            foreach(var p in info.Properties) if(p.Name=="forcedRecipeId") p.IsRequired=false;
        })
    };
    internal static SetManifest? ParseManifest(Stream stream) => JsonSerializer.Deserialize<SetManifest>(stream,HeaderWire);
    internal static SetManifest? ParseManifest(string json) => JsonSerializer.Deserialize<SetManifest>(json,HeaderWire);
    internal static ValueTask<SetManifest?> ParseManifestAsync(Stream stream,CancellationToken ct) =>
        JsonSerializer.DeserializeAsync<SetManifest>(stream,HeaderWire,ct);

    internal static bool SameFacts(NftyMetadata current,ResolvedItemComponents facts)
    {
        using var a=JsonDocument.Parse(Encode(current));
        using var b=JsonDocument.Parse(Encode(current with { Item=facts }));
        return JsonElement.DeepEquals(a.RootElement.GetProperty("item"),b.RootElement.GetProperty("item"));
    }

    internal static void CheckLineage(SetManifest m)
    {
        if (m.Lineage is null) return; // W3 native items are readable, never extendable.
        var l=m.Lineage;
        Check(l.Format==1 && l.SelectionVersion==1 && l.Runs is { Count: > 0 } &&
            l.Runs.Count<=ObservedSelections.MaxItems && l.Runs.Count<=m.Count && Digest(m.CookbookSha256));
        int last=0;
        var first=l.Runs[0];
        foreach(var r in l.Runs)
        {
            Check(r is not null && r.Start==(long)last+1 && r.Count>0 && (long)last+r.Count<=m.Count &&
                r.MaxRerollsPerAsset>0 && r.MaxRerollsPerAsset==first.MaxRerollsPerAsset && r.Policy is { AlgorithmVersion:1, EnumerationBudget:>0 } &&
                r.Policy.UniqueDna==m.UniqueDna && r.Policy==first.Policy && r.GameRatesDigest==first.GameRatesDigest &&
                (r.GameRatesDigest is null || Digest(r.GameRatesDigest)));
            StrictText(r!.Seed); last+=r.Count;
        }
        Check(last==m.Count && first.Seed==m.Seed);
    }

    internal static string WriteManifest(SetManifest manifest,string path,CancellationToken ct)
    {
        int size = Pass(manifest,null,NativeSetContract.MaxManifestBytes,ct);
        using var output = new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        Check(Pass(manifest,output,size,ct) == size);
        output.Position=0;
        return Hash(output,ct).GetAwaiter().GetResult();
    }

    internal static NftyMetadata Decode(ReadOnlyMemory<byte> bytes, bool provisional = false)
    {
        Check(bytes.Length <= MaxBytes);
        try
        {
            var m = JsonSerializer.Deserialize<NftyMetadata>(bytes.Span, Wire);
            Check(m is not null);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            // Also refuse ignored, missing and fabricated read-only fields anywhere in the tree.
            using var canonical = JsonDocument.Parse(Encode(m!),new JsonDocumentOptions { MaxDepth=32 });
            Check(JsonElement.DeepEquals(doc.RootElement,canonical.RootElement));
            return Validate(m!, provisional);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or ItemFault or NullReferenceException
            or OverflowException or FormatException or InvalidOperationException)
        { throw new InvalidDataException("Malformed native item record."); }
    }

    internal static bool ModelPath(string path, string stem) => path == $"models/{stem}.glb" || path == $"models/{stem}.gltf" ||
        path == $"models/{stem}.bin";

    // The codec has already proven that every selected ID is aligned with this layer's
    // colors, kind, quantization and DNA. The source binder independently checks legality.
    internal static AssetTicket TicketOf(NftyMetadata m)
    {
        int i=0;
        var layers=new List<TicketLayer>();
        foreach (var s in m.Selection!)
            if(s.VariantId is not null)
            {
                var l=m.Layers[i++];
                var kind=Enum.Parse<LayerKind>(l.Kind,true);
                var model=l.Model is null ? (ColorModel?)null : Enum.Parse<ColorModel>(l.Model,true);
                layers.Add(new(s.IngredientId,s.VariantId,s.ExactH,s.ExactS,model,kind,l.HueQuantize!.Value,l.SatQuantize!.Value));
            }
        return new(m.Dna,m.Recipe,layers);
    }

    private static NftyMetadata Validate(NftyMetadata m, bool provisional)
    {
        Check(m.Format == 1 && m.SetNumber is > 0 and <= ObservedSelections.MaxItems && ValidSetId(m.SetId)
            && Digest(m.BookDigest) && Label(m.Recipe) && m.Seed is not null && m.GeneratorVersion == SetWriter.GeneratorVersion
            && Label(m.DisplayPrefix) && m.Name == FormattableString.Invariant($"{m.DisplayPrefix} #{m.SetNumber}")
            && m.Description is not null && m.Canvas is { Width: > 0, Height: > 0 } canvas
            && (long)canvas.Width * canvas.Height <= Dimensions.MaxPixels
            && m.Policy is { AlgorithmVersion: 1, EnumerationBudget: > 0 } && (m.Policy.ForcedRecipeId is null || m.Policy.ForcedRecipeId == m.Recipe)
            && m.Selection is not null && m.VisualTraits is { Count: > 0 } && m.VisualTraits[0].Trait_type == SetWriter.TypeTrait
            && m.VisualTraits.All(a => a is not null && Label(a.Trait_type) && a.Value is not null) && m.Resources is { Count: > 0 and <= 32 }
            && m.Item is not null && m.Layers is not null && m.Rarity is not null);
        string stem = SetLayout.Stem(m.SetNumber);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in m.Resources!)
            Check(r is not null && Digest(r.Sha256) && paths.Add(r.Path) && (r.Path == $"images/{stem}.png" || ModelPath(r.Path,stem)));
        Check(paths.Contains($"images/{stem}.png") && !(paths.Contains($"models/{stem}.glb") && paths.Contains($"models/{stem}.gltf")) &&
            (!paths.Contains($"models/{stem}.bin") || paths.Contains($"models/{stem}.gltf")));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        List<TicketLayer> ticket = []; int omitted = 0;
        foreach (var s in m.Selection!)
        {
            Check(s is not null && Label(s.IngredientId) && ids.Add(s.IngredientId));
            if (s!.VariantId is null) { Check(s.ExactH is null && s.ExactS is null); omitted++; continue; }
            Check(Label(s.VariantId) && ticket.Count < m.Layers!.Count);
            var l = m.Layers![ticket.Count];
            Check(l.Layer == s.IngredientId && l.ExactH == s.ExactH && l.ExactS == s.ExactS &&
                l.H == (s.ExactH is double h ? Math.Round(h,1) : null) && l.S == (s.ExactS is double sat ? Math.Round(sat,3) : null) &&
                l.Kind is "custom" or "static" or "dynamic" && l.HueQuantize is >= 0 && l.SatQuantize is >= 0);
            var kind = Enum.Parse<LayerKind>(l.Kind,true);
            ColorModel? model = l.Model is "hsv" or "hsl" ? Enum.Parse<ColorModel>(l.Model,true) : null;
            Check(kind == LayerKind.Custom ? l.Model is null && s.ExactH is null && s.ExactS is null && l.HueQuantize == 0 && l.SatQuantize == 0
                : model is not null && s.ExactH is >= 0 and <= 360 && s.ExactS is >= 0 and <= 1);
            ticket.Add(new(l.Layer,s.VariantId!,s.ExactH,s.ExactS,model,kind,l.HueQuantize!.Value,l.SatQuantize!.Value));
        }
        Check(ticket.Count == m.Layers!.Count && (m.AbsentLayers?.Count ?? 0) == omitted && AssetTicket.ComputeDna(m.Recipe,ticket) == m.Dna);
        int index = 1; // Type first, then selected layers with adjacent derived color rows, then omissions.
        foreach (var t in ticket)
        {
            Check(index < m.VisualTraits!.Count);
            var row = m.VisualTraits[index++];
            if (t.Kind == LayerKind.Custom) continue;
            Check(index < m.VisualTraits.Count && m.VisualTraits[index++] ==
                new MetadataAttribute(Imaging.ColorName.TraitTypeOf(row.Trait_type), Imaging.ColorName.Of(t.Hue!.Value,t.Sat!.Value)));
        }
        foreach (var absent in m.AbsentLayers ?? [])
            Check(index < m.VisualTraits!.Count && m.VisualTraits[index++] == new MetadataAttribute(absent,MetadataTraits.Absent));
        Check(index == m.VisualTraits!.Count);

        var facts = m.Item!;
        Check(ItemSchemaValidator.ValidateOwner(new() { Format = 1, Schemas = facts.Schemas, Traits = facts.Traits }, ItemOwnerKind.Book,"/").Count == 0);
        var referenced = facts.Components.Keys.ToHashSet(StringComparer.Ordinal);
        var typed = new Dictionary<string,ResolvedComponent>(StringComparer.Ordinal);
        foreach (var (id,c) in facts.Components)
        {
            var schema = ItemSchemaValidator.Schema(facts.Schemas,id,"/");
            Check(c.Version == schema.Version);
            ItemSchemaValidator.ValidateObject(c.Value,schema.Fields,"/","/"+id,true);
            typed.Add(id,new(c.Version,ItemSchemaValidator.TypedObject((MetadataValue.Object)c.Value,schema.Fields)));
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in m.VisualTraits!) Check(names.Add(ItemSchemaValidator.TraitName(v.Trait_type,"/")));
        var values = typed.ToDictionary(p=>p.Key,p=>p.Value.Value,StringComparer.Ordinal);
        foreach (var b in facts.Traits)
        {
            referenced.Add(ItemSchemaValidator.Pointer(b.Path,"/")[0]);
            Check(names.Add(ItemSchemaValidator.TraitName(b.Name,"/")) && (!b.Required || ItemResolver.At(values,b.Path) is not null));
        }
        Check(referenced.SetEquals(facts.Schemas.Keys));
        string digest = ComponentCanonicalizer.Digest(typed);
        Check(facts.Key is null || ItemSchemaValidator.Qualified(facts.Key.Family) && facts.Key.Revision > 0 && facts.Key.ComponentDigest == digest);
        if (!provisional)
        {
            Check(m.DropRates is { Format: 1 } && m.DropRates.Observed.SetId == m.SetId && m.DropRates.Observed.Count > 0
                && m.SetNumber <= m.DropRates.Observed.SetSize && m.DropRates.Observed.Count <= m.DropRates.Observed.SetSize && m.DropRates.Observed.SetSize <= ObservedSelections.MaxItems);
            var g=m.DropRates!.Generation;
            Check(g.RecipeMode == m.Policy!.RecipeMode && g.UniqueDna == m.Policy.UniqueDna && g.Certainty switch
            {
                "exact" => g.Probability is >= 0 and <= 1 && g.LowerBound is null && g.Reason is null,
                "atLeast" => g.LowerBound is >= 0 and <= 1 && g.Probability is null && g.Reason is null,
                "unknown" => g.Probability is null && g.LowerBound is null && Label(g.Reason),
                _ => false
            });
            if (m.DropRates.Game.Count > 0)
            {
                Check(facts.Key is not null && m.DropRates.GameUnavailableReason is null);
                _ = new GameRateManifest(1,"fraction",[facts.Key!],m.DropRates.Game.Select(r=>new GameRateRow(facts.Key!,r)).ToArray(),[]).Bind([facts.Key!]);
            }
            else Check(facts.Key is null ? m.DropRates.GameUnavailableReason == "noDefinitionKey" :
                m.DropRates.GameUnavailableReason is "noGameRateManifest" or "noMatchingGameRate");
            Check(m.VisualTraits.Count == m.Rarity!.Count && m.VisualTraits.Zip(m.Rarity).All(pair =>
                pair.First.Trait_type == pair.Second.Trait_type && pair.First.Value == pair.Second.Value && pair.Second.RarityPct is >= 0 and <= 100));
        }
        return m with { Item = new(typed,facts.Schemas,facts.Traits,facts.Key), Selection = Array.AsReadOnly(m.Selection!.ToArray()),
            Resources = Array.AsReadOnly(m.Resources!.ToArray()), VisualTraits = Array.AsReadOnly(m.VisualTraits!.ToArray()),
            Layers = Array.AsReadOnly(m.Layers!.ToArray()), Rarity = Array.AsReadOnly(m.Rarity!.ToArray()),
            AbsentLayers = m.AbsentLayers is null ? null : Array.AsReadOnly(m.AbsentLayers.ToArray()) };
    }

    internal static async Task<byte[]> ReadBytes(string path, CancellationToken ct)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked native resources are unsupported.");
        using var input = File.OpenRead(path);
        Check(input.Length is > 0 and <= MaxBytes);
        byte[] bytes = new byte[checked((int)input.Length)];
        await input.ReadExactlyAsync(bytes,ct).ConfigureAwait(false);
        Check(input.ReadByte() == -1);
        return bytes;
    }

    internal static async Task<string> Hash(Stream stream,CancellationToken ct) =>
        Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,ct).ConfigureAwait(false));
}
