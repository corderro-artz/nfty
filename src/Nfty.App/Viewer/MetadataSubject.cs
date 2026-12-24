using System.Globalization;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Imaging;
using Nfty.Core.Output;
using Nfty.Core.Publish;
using Nfty.Core.Publish.Profiles;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.App.Viewer;

/// <summary>Opens one metadata record through its own wire contract. Current private records
/// are self-contained; public tokens are a different, positive disclosure shape and never
/// acquire facts from a nearby native record, source book or Set manifest.</summary>
internal static class MetadataSubject
{
    public static ViewerSubject? Open(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        byte[] bytes = NativePublication.Read(path, NativeItemCodec.MaxBytes);
        using var doc = JsonDocument.Parse(bytes);
        var wire = doc.RootElement;
        if (wire.ValueKind != JsonValueKind.Object) return null;

        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string kind = Path.GetFileName(folder);
        string root = Path.GetDirectoryName(folder) ?? "";
        // Current native declarations must never fall back to the legacy DTO if a field is
        // absent, unknown or invalid. The bounded native codec owns the entire wire contract.
        if (HasNativeMarker(wire))
            return OpenNative(path, kind, root, NativeItemCodec.Decode(bytes), ct);

        if (kind == SetLayout.NftyDir && LegacyNativeFields(wire) &&
            Try<NftyMetadata>(bytes) is { SetNumber: > 0, Dna: not null, Rarity: not null } legacy)
            return OpenLegacyNative(path, root, legacy);

        if (!IsPublicShape(wire)) return null;
        return OpenPublic(path, kind, root, bytes, wire);
    }

    private static bool HasNativeMarker(JsonElement element) =>
        new[] { "format", "setId", "bookDigest", "generatorVersion", "selection", "canvas", "displayPrefix", "visualTraits", "item", "resources", "policy", "dropRates" }
            .Any(name => element.TryGetProperty(name, out _));

    // This is the exact pre-native NftyMetadata root DTO (including its optional absentLayers).
    // Name/description overlap public token fields, so do not globally mark those native;
    // instead require the closed old private shape before allowing the legacy renderer.
    private static bool LegacyNativeFields(JsonElement wire) =>
        ClosedFields(wire, "setNumber","recipe","dna","seed","rarity","layers","absentLayers") &&
        wire.TryGetProperty("rarity",out var rarity) && rarity.ValueKind==JsonValueKind.Array &&
        rarity.EnumerateArray().All(v=>ClosedFields(v,"trait_type","value","rarityPct")) &&
        wire.TryGetProperty("layers",out var layers) && layers.ValueKind==JsonValueKind.Array &&
        layers.EnumerateArray().All(v=>ClosedFields(v,"layer","kind","model","h","s","exactH","exactS"));

    private static bool ClosedFields(JsonElement wire, params string[] allowed)
    {
        if (wire.ValueKind != JsonValueKind.Object) return false;
        var names=wire.EnumerateObject().Select(p=>p.Name).ToArray();
        return names.Length==names.Distinct(StringComparer.Ordinal).Count() &&
            names.All(n=>allowed.Contains(n,StringComparer.Ordinal));
    }

    private static bool IsPublicShape(JsonElement wire) =>
        wire.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
        wire.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String;

    private static ViewerSubject OpenNative(string path, string kind, string root, NftyMetadata row, CancellationToken ct)
    {
        var native = new NativeItem(row);
        var facts = new List<ViewerFact>
        {
            new("ASSET", "#" + SetLayout.Stem(native.SetNumber)),
            new("RECIPE", native.RecipeId),
            new("SIZE", string.Create(CultureInfo.InvariantCulture, $"{native.Canvas.Width} x {native.Canvas.Height}")),
            new("DNA", native.Dna),
        };
        SetItemViewerFacts.AddTraits(facts, row.Rarity);
        SetItemViewerFacts.AddNative(facts, native);

        // In isolation the record establishes no ownership or presence of its media. Show
        // exactly the stored facts, not guessed same-name pictures or a re-render from a book.
        if (kind != SetLayout.NftyDir || !File.Exists(SetLayout.ManifestPath(root)))
        {
            facts.Add(new("MEDIA", "Standalone native record; linked media was not verified.", Group: ViewerFactGroup.File));
            return new SnapshotSubject(row.Name!, facts, null, null) { ImageMissing = true };
        }

        // A canonical row inside a current Set can use its verified, owned snapshot. Compare
        // that snapshot's row with the one the caller opened; never mix facts and changed media.
        if (Path.GetFileName(path) != SetLayout.Stem(native.SetNumber) + ".json")
            throw new InvalidDataException("The item filename does not match its recorded Set number.");
        using var set = SetReader.ReadCurrent(root, ct);
        var item = set.Items.SingleOrDefault(x => x.Number == native.SetNumber);
        if (item?.Native is not { } held || !NativeItemCodec.Encode(row).AsSpan().SequenceEqual(NativeItemCodec.Encode(held.VerifiedRow)))
            throw new InvalidDataException("The Set no longer contains this native record.");

        using var art = ImageFormats.Load(item.ImagePath);
        var files = held.ResourceHashes.Keys.Where(p => p.StartsWith("models/", StringComparison.Ordinal))
            .Select(p => Path.Combine(set.SourceDirectory,p)).ToArray();
        var main = files.FirstOrDefault(p => Path.GetExtension(p) is ".gltf" or ".glb");
        var model = main is null ? null : ModelSubjects.TryModel(main, files);
        facts.Add(new("MEDIA", "Verified current Set", Group: ViewerFactGroup.File));
        facts.Add(new("MODEL", model is null ? "none recorded" : "recorded in the Set", Group: ViewerFactGroup.File));
        using (model?.Texture)
            return new SnapshotSubject(row.Name!, facts, art, model);
    }

    private static ViewerSubject OpenLegacyNative(string path, string root, NftyMetadata legacy)
    {
        var facts = new List<ViewerFact>
        {
            new("ASSET", "#" + SetLayout.Stem(legacy.SetNumber)),
            new("RECIPE", legacy.Recipe),
            new("DNA", legacy.Dna),
        };
        SetItemViewerFacts.AddTraits(facts, legacy.Rarity);
        string filename = File.Exists(SetLayout.ManifestPath(root))
            ? HistoricalNaming(SetLayout.ManifestPath(root)).ImageFile(legacy.SetNumber)
            : Path.GetFileNameWithoutExtension(path) + ".png";
        string? png = InMediaDirectory(root, SetLayout.ImagesDir,
            Path.Combine(root, SetLayout.ImagesDir, filename));
        using var art = LoadArt(png);
        return new SnapshotSubject(Path.GetFileName(path), facts, art, null) { ImageMissing = art is null };
    }

    // Looking at one pre-native JSON record is not admitting an old Set to generation,
    // extension, or publication. Read only the old header's naming, never its asset graph.
    // Old manifests emitted before the native format have neither "kind" nor "format".
    private static SetFiles HistoricalNaming(string path)
    {
        byte[] bytes=NativePublication.Read(path,NativeSetContract.MaxManifestBytes);
        using var doc=JsonDocument.Parse(bytes);
        var header=doc.RootElement;
        if(header.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("Invalid historical Set header.");
        SetFiles naming;
        if(header.TryGetProperty("kind",out _) || header.TryGetProperty("format",out _))
        {
            // For the newer ordinary envelope, use the existing contract on the very same
            // bounded bytes. Its art-only path rejects the current native item format.
            using var stream=new MemoryStream(bytes,writable:false);
            naming=NativeSetContract.Read(stream,path).FileNaming;
        }
        else
        {
            if(!ClosedFields(header,"name","count","seed","cookbookSha256","generatorVersion","distribution","rarity",
                "uniqueDna","models","symbol","metadataShape","files","canvases") ||
                !header.TryGetProperty("name",out var name) || name.ValueKind!=JsonValueKind.String ||
                !header.TryGetProperty("count",out var count) || count.ValueKind!=JsonValueKind.Number || !count.TryGetInt32(out int total) || total<1 ||
                !header.TryGetProperty("seed",out var seed) || seed.ValueKind!=JsonValueKind.String ||
                !header.TryGetProperty("generatorVersion",out var version) || version.ValueKind!=JsonValueKind.String ||
                !header.TryGetProperty("distribution",out var distribution) || distribution.ValueKind!=JsonValueKind.Array ||
                !header.TryGetProperty("rarity",out var rarity) || rarity.ValueKind!=JsonValueKind.Array)
                throw new InvalidDataException("Invalid historical Set header.");
            naming=SetFiles.Default;
            if(header.TryGetProperty("files",out var files))
            {
                if(!ClosedFields(files,"naming","start"))
                    throw new InvalidDataException("Invalid historical file naming.");
                naming=JsonSerializer.Deserialize<SetFiles>(files,Json.Options)
                    ?? throw new InvalidDataException("Invalid historical file naming.");
            }
        }
        if(!naming.IsKnown || naming.Start is not (0 or 1))
            throw new InvalidDataException("Unsupported historical file naming.");
        return naming;
    }

    private static ViewerSubject? OpenPublic(string path, string kind, string root, byte[] bytes, JsonElement wire)
    {
        // The key shape chooses which closed public contract to validate. An invalid current
        // numeric/boolean/object trait cannot be coerced to a string by a legacy viewer.
        PublicTarget target = wire.TryGetProperty("attributes", out _) ? PublicTarget.OpenSea :
            wire.TryGetProperty("decimals", out _) || wire.TryGetProperty("properties", out _) ? PublicTarget.Erc1155 : PublicTarget.Erc721;
        PublicToken? token = null;
        string image = wire.GetProperty("image").GetString()!;
        string? animation = null;
        string? external = null;
        try
        {
            token = PublicToken.Read(bytes, target);
            if (token is OpenSeaToken op) { animation = op.AnimationUrl; external = op.ExternalUrl; }
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or ArgumentException)
        {
            // Old ordinary OpenSea exports accepted nonstandard local image link spellings.
            // Keep that string-only legacy viewing behavior, using only the old closed fields.
            // Substitute inert addresses *only* for validation of the legacy display shape.
            if (kind != SetLayout.MetadataDir || target != PublicTarget.OpenSea ||
                !LegacyPublicFields(wire) || Try<OpenSeaMetadata>(bytes) is not { } legacy) return null;
            animation = StringField(wire, "animation_url");
            external = StringField(wire, "external_url");
            try
            {
                token = new OpenSeaToken(legacy.Name, legacy.Description, "images/1.png",
                    legacy.Attributes.Select(a => new PublicTrait(a.Trait_type, PublicScalar.FromText(a.Value))).ToArray(),
                    animation is null ? null : "models/1.glb", external);
                PublicTokenLint.CheckShape(token);
            }
            catch (Exception invalid) when (invalid is InvalidDataException or JsonException or ArgumentException)
            { return null; }
        }

        var facts = new List<ViewerFact> { new("NAME", token.Name) };
        if (token.Description.Length > 0) facts.Add(new("ABOUT",token.Description));
        foreach (var trait in token.GetTraits())
            facts.Add(new(trait.Name.ToUpperInvariant(), trait.Value.Text ??
                trait.Value.Number!.Value.ToString(CultureInfo.InvariantCulture), Group: ViewerFactGroup.Traits));
        facts.Add(new("IMAGE", image, Group: ViewerFactGroup.Links));
        if (external is { Length: > 0 }) facts.Add(new("LINK", external, Group: ViewerFactGroup.Links));
        if (animation is { Length: > 0 }) facts.Add(new("MODEL URL", animation, Group: ViewerFactGroup.Links));
        facts.Add(new("FILE", Path.GetFileName(path), Group: ViewerFactGroup.File));

        // A standalone public token still has useful display facts, but no proven local bundle.
        // Even in metadata/, use only public image and model locations. Never use a Set manifest
        // or a neighboring private row to pick a picture, a model, a name or any statistic.
        string? png = kind == SetLayout.MetadataDir
            ? ResolvePublicMedia(root, image, SetLayout.ImagesDir, ".png", ".jpg", ".jpeg") : null;
        using var art = LoadArt(png);
        string? modelPath = kind == SetLayout.MetadataDir && animation is { Length: > 0 }
            ? ResolvePublicMedia(root, animation, SetLayout.ModelsDir, ".glb", ".gltf") : null;
        var model = modelPath is null ? null : LoadPublicModel(modelPath);
        using (model?.Texture)
            return new SnapshotSubject(token.Name, facts, art, model) { ImageMissing = art is null };
    }

    private static bool LegacyPublicFields(JsonElement wire)
    {
        // Legacy metadata allowed string values and optional model/external URL fields only.
        string[] names = ["name","description","image","attributes","animation_url","external_url"];
        if (wire.EnumerateObject().Any(p => !names.Contains(p.Name, StringComparer.Ordinal))) return false;
        if (!wire.TryGetProperty("attributes",out var attrs) || attrs.ValueKind != JsonValueKind.Array) return false;
        if (new[] {"animation_url","external_url"}.Any(p => wire.TryGetProperty(p,out var v) && v.ValueKind != JsonValueKind.String)) return false;
        return attrs.EnumerateArray().All(a => a.ValueKind == JsonValueKind.Object &&
            a.EnumerateObject().All(p => p.Name is "trait_type" or "value") &&
            a.TryGetProperty("trait_type",out var t) && t.ValueKind == JsonValueKind.String &&
            a.TryGetProperty("value",out var v) && v.ValueKind == JsonValueKind.String);
    }

    private static string? StringField(JsonElement wire, string key) =>
        wire.TryGetProperty(key,out var field) && field.ValueKind==JsonValueKind.String ? field.GetString() : null;

    private static string? ResolvePublicMedia(string root, string link, string dir, params string[] extensions)
    {
        try
        {
            string? path = dir == SetLayout.ImagesDir ? MarketplaceBundle.ResolveImage(root, link) : MarketplaceBundle.ResolveModel(root, link);
            return path is not null && extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
                ? InMediaDirectory(root, dir, path) : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? InMediaDirectory(string root, string dir, string path)
    {
        if (!NativePublication.Below(path, Path.Combine(root,dir)) || !File.Exists(path)) return null;
        try { NativePublication.Local(path); return path; }
        catch (InvalidDataException) { return null; }
    }

    private static Image<Rgba32>? LoadArt(string? png)
    {
        if (png is null) return null;
        try
        {
            byte[] bytes = NativePublication.Read(png);
            var info = ImageFormats.Identify(bytes);
            if ((long)info.Width * info.Height > Nfty.Core.Model.Dimensions.MaxPixels) return null;
            return ImageFormats.Load(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or
            InvalidDataException or UnknownImageFormatException or InvalidImageContentException) { return null; }
    }

    private static ViewerModel? LoadPublicModel(string path)
    {
        // Current .gltf exports either inline their buffer or use a same-stem .bin companion
        // in models/. Do not let an arbitrary companion acquire a private neighboring file.
        // Decode immutable copies of only the allowed public resources. This also prevents a
        // model replaced between the initial JSON check and decode from changing its companion.
        try
        {
            byte[] bytes = NativePublication.Read(path);
            using var snapshot = new NativeScratch();
            string local = Path.Combine(snapshot.Child("model"), Path.GetFileName(path));
            File.WriteAllBytes(local, bytes);
            var files = new List<string> { local };
            if (Path.GetExtension(path).Equals(".gltf", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(bytes);
                string companion = Path.ChangeExtension(path,".bin");
                var buffers = doc.RootElement.GetProperty("buffers");
                if (buffers.ValueKind != JsonValueKind.Array || buffers.GetArrayLength()!=1) return null;
                string? uri = buffers[0].GetProperty("uri").GetString();
                if (uri == Path.GetFileName(companion))
                {
                    string copy = Path.ChangeExtension(local,".bin");
                    File.WriteAllBytes(copy, NativePublication.Read(companion));
                    files.Add(copy);
                }
                else if (uri is null || !uri.StartsWith("data:application/octet-stream;base64,",StringComparison.Ordinal))
                    return null;
            }
            return ModelSubjects.TryModel(local, files);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException
            or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    private static T? Try<T>(byte[] bytes) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(bytes, Json.Options); }
        catch (JsonException) { return null; }
    }
}
