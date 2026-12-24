using System.Globalization;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;
using Nfty.Core.Imaging;
using Nfty.Core.Items;
using SixLabors.ImageSharp;
using System.IO.Compression;
using System.Text.Json;
using Nfty.Core.Formats;

namespace Nfty.Core.Output;

/// <summary>One asset in a Set already on disk.</summary>
/// <param name="Number">Its set number.</param>
/// <param name="ImagePath">Path to its PNG. A path, not a decoded image, so listing a Set does
/// not pull the whole collection into memory.</param>
/// <param name="Dna">Its identity hash.</param>
/// <param name="Recipe">The recipe it came from.</param>
/// <param name="Rarity">Its traits with collection-wide rarity.</param>
/// <param name="Layers">The per-layer color record.</param>
/// <param name="AbsentLayers">The layers the roll left out of this asset entirely, by display
/// name. Null for a Set written before optional layers existed, and for any collection that does
/// not use them.</param>
public record SetItem(int Number, string ImagePath, string Dna, string Recipe,
    IReadOnlyList<RarityAttribute> Rarity, IReadOnlyList<LayerColor> Layers,
    IReadOnlyList<string>? AbsentLayers = null)
{
    /// <summary>The validated private item when opened through the current reader. Do not serialize private facts into a view or public export.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public NativeItem? Native { get; internal init; }
}

/// <summary>A cooked Set read from disk for browsing: the manifest + per-item metadata and image
/// paths (images are NOT decoded here). If read from a .set archive, owns the extracted temp dir.</summary>
/// <remarks>
/// Not sealed, so <c>Publish.SealedSet</c> can BE one while also carrying the seal it came out of.
/// A sealed Set is a loaded Set with provenance, and every screen that shows one has to show what it
/// is permitted to do with it — a policy handed back beside the data, for the caller to remember to
/// carry, is a policy that eventually arrives nowhere. There is no protected state and
/// <see cref="Dispose"/> frees only what this type owns, so subclassing costs nothing.
/// </remarks>
public class LoadedSet : IDisposable
{
    /// <summary>The Set's manifest.</summary>
    public required SetManifest Manifest { get; init; }
    /// <summary>Its assets, as metadata plus image paths.</summary>
    public required IReadOnlyList<SetItem> Items { get; init; }

    /// <summary>
    /// The folder this Set's files are actually in — the folder it was opened from, or the
    /// temporary directory a <c>.set</c> was unpacked into.
    /// </summary>
    /// <remarks>
    /// So a caller that already has the Set open does not have to unpack it a second time to do
    /// something with its files. The export dialog recomputes what it is about to ship on every
    /// checkbox, and re-extracting a ten-thousand-asset archive per keystroke is not a thing that
    /// can be made fast afterwards.
    ///
    /// <para>Empty for a <see cref="LoadedSet"/> that was never read from disk — which is only ever
    /// a test fixture, since every reader here sets it. Not <c>required</c> for that reason: making
    /// it so would force every hand-built fixture to name a directory it does not have and would
    /// not use.</para>
    /// </remarks>
    public string SourceDirectory { get; init; } = string.Empty;

    /// <summary>Original local directory to search for a matching saved CookBook, or null for views without a verified working source.</summary>
    /// <remarks>Only a discovery hint. Authenticate any candidate against <see cref="SetManifest.CookbookSha256"/>; read item metadata and media only from the verified snapshot.</remarks>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CookbookSearchDirectory { get; internal init; }

    internal string? TempDir { get; init; }

    /// <summary>Releases anything the reader holds. A Set is read as paths, so this frees the
    /// temporary extraction directory when the Set came from a packed <c>.set</c> or a seal.</summary>
    public void Dispose()
    {
        if (TempDir is not null && Directory.Exists(TempDir))
            try { Directory.Delete(TempDir, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>Opens a cooked Set — a folder, or a packed <c>.set</c> archive.</summary>
public static partial class SetReader
{
    // Single-record reader for trusted local tools. Facts are self-contained; media existence is
    // verified when opening a complete folder, not inferred when inspecting an individual record.
    internal static NftyMetadata ReadNativeItem(string path) =>
        NativeItemCodec.Decode(NativeItemCodec.ReadBytes(path,default).GetAwaiter().GetResult());

    internal static IReadOnlyList<NftyMetadata> ReadNative(string outDir,CancellationToken ct = default) =>
        ReadNativeAsync(outDir,ct).GetAwaiter().GetResult();

    internal static async Task<IReadOnlyList<NftyMetadata>> ReadNativeAsync(string outDir,CancellationToken ct = default)
    {
        var items = new List<NftyMetadata>();
        await foreach (var item in StreamNativeAsync(outDir,ct).ConfigureAwait(false)) items.Add(item);
        return items.AsReadOnly();
    }

    internal static IReadOnlyList<ExactLayerSelection> ResolveNativeSelection(LoadedCookBook book,NftyMetadata item)
    {
        var m=NativeItemCodec.Decode(NativeItemCodec.Encode(item));
        SetItemSelection.Bind(book,m.BookDigest!,m.Policy!.ForcedRecipeId is not null,default)(m);
        return m.Selection!;
    }

    // First pass checks aggregate Set claims and counts ID events; the second streams each
    // verified record and its media. Keep compact hashes/counts, never all decoded records or PNGs.
    internal static async IAsyncEnumerable<NftyMetadata> StreamNativeAsync(string outDir,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        outDir=FolderOfManifest(outDir);
        if (File.Exists(outDir))
        {
            string temp=Directory.CreateTempSubdirectory("nfty-native-read-").FullName;
            try
            {
                await ExtractNative(outDir,temp,ct).ConfigureAwait(false);
                await foreach(var m in WalkNative(temp,null,ct).ConfigureAwait(false)) yield return m;
            }
            finally { Directory.Delete(temp,true); }
            yield break;
        }
        await foreach(var m in WalkNative(outDir,null,ct).ConfigureAwait(false)) yield return m;
    }

    // Receipts are emitted from the same held streams/bytes that passed validation. They
    // let trusted repacking compare what it copies without trusting an index or a second path.
    internal static async IAsyncEnumerable<NftyMetadata> WalkNative(string dir, Action<string,string>? receipt,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct, Action<SetManifest>? onManifest=null)
    {
        dir=NativeLocalPath.Canonicalize(dir); SetLayout.NoLinks(dir);
        static void Local(string path) => NativeItemCodec.Check((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);
        void RequiredDirectory(string name)
        {
            string path=name.Length==0 ? dir : Path.Combine(dir,name);
            try { NativeItemCodec.Check((File.GetAttributes(path) & (FileAttributes.Directory|FileAttributes.ReparsePoint))==FileAttributes.Directory); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException)
            { throw new InvalidDataException(name.Length==0 ? "Cannot verify the working native Set directory." : "Cannot verify required native Set directory "+name+"/."); }
        }
        ct.ThrowIfCancellationRequested();
        RequiredDirectory("");
        var manifestPath = SetLayout.ManifestPath(dir);
        if(!File.Exists(manifestPath)) throw new InvalidDataException("A working native Set requires set.json.");
        Local(manifestPath);
        SetManifest manifest;
        using(var stream=File.OpenRead(manifestPath))
        {
            NativeItemCodec.Check(stream.Length<=NativeSetContract.MaxManifestBytes);
            manifest=NativeSetContract.Read(stream,manifestPath,nativeItems:true);
            if (receipt is not null) { stream.Position=0; receipt(SetLayout.ManifestFile,await NativeItemCodec.Hash(stream,ct).ConfigureAwait(false)); }
        }
        NativeItemCodec.Check(manifest.Count is > 0 and <= ObservedSelections.MaxItems && manifest.FileNaming.IsDefault &&
            manifest.MetadataShape == MetadataTraits.CurrentShape && manifest.GeneratorVersion == SetWriter.GeneratorVersion);
        onManifest?.Invoke(manifest);
        var native = Path.Combine(dir,SetLayout.NftyDir); RequiredDirectory(SetLayout.NftyDir); RequiredDirectory(SetLayout.ImagesDir);
        NativeItemCodec.Check(Directory.EnumerateFileSystemEntries(native).Take(manifest.Count+1).Count() == manifest.Count);
        var hashes = new List<byte[]>();
        var traits = new Dictionary<(string,string),int>();
        var sizes = new Dictionary<string,Model.Dimensions>(StringComparer.Ordinal);
        var recipes = new SortedDictionary<string,int>(StringComparer.Ordinal);
        var dnas = manifest.UniqueDna == true ? new HashSet<string>(StringComparer.Ordinal) : null;
        var skipped = new List<int>();
        string? description = null;
        GenerationRatePolicy? policy = null;
        async Task<byte[]> ReadRow(int n)
        {
            string stem=SetLayout.Stem(n)+".json";
            string path=Path.Combine(native,stem);
            try
            {
                SetLayout.NoLinks(path);
                return await NativeItemCodec.ReadBytes(path,ct).ConfigureAwait(false);
            }
            // Preserve only the shared guard's fixed, verified-link diagnostic. All
            // incidental filesystem/parse errors stay redacted below.
            catch(InvalidDataException error) when(error.Message==SetLayout.LinkedPathMessage)
            { throw new InvalidDataException(SetLayout.LinkedPathMessage); }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException)
            { throw new InvalidDataException("Cannot verify required native Set record nfty/"+stem+"."); }
        }
        static NftyMetadata DecodeRow(byte[] data,int n)
        {
            try { return NativeItemCodec.Decode(data); }
            catch (InvalidDataException)
            {
                // Only the algorithmic item filename is disclosed. A malformed private scalar,
                // JSON exception text or local full pathname must not reach a shared diagnostic.
                string detail="";
                try {
                    using var parsed=JsonDocument.Parse(data,new JsonDocumentOptions{MaxDepth=32});
                    var root=parsed.RootElement;
                    if(root.ValueKind==JsonValueKind.Object){
                        if(!root.TryGetProperty("setNumber",out var number) || number.ValueKind!=JsonValueKind.Number)
                            detail=" Missing or invalid setNumber.";
                        else if(!root.TryGetProperty("dna",out var dna) || dna.ValueKind!=JsonValueKind.String)
                            detail=" Missing or invalid dna.";
                    }
                } catch(JsonException) { }
                throw new InvalidDataException("Invalid native Set record nfty/"+SetLayout.Stem(n)+".json."+detail);
            }
        }
        IEnumerable<SelectionObservation> Events()
        {
            long bytes = 0; int runIndex=0;
            for (int n=1; n<=manifest.Count; n++)
            {
                ct.ThrowIfCancellationRequested();
                var data = ReadRow(n).GetAwaiter().GetResult();
                bytes += data.Length; NativeItemCodec.Check(bytes <= NativeItemCodec.MaxTotal);
                var m = DecodeRow(data,n);
                hashes.Add(System.Security.Cryptography.SHA256.HashData(data));
                description ??= m.Description; policy ??= m.Policy;
                var run=manifest.Lineage?.Runs[runIndex];
                if (run is not null)
                {
                    NativeItemCodec.Check(m.Policy==run.Policy &&
                        (run.GameRatesDigest is null ? m.DropRates!.Game.Count==0 && m.DropRates.GameUnavailableReason!="noMatchingGameRate" :
                        m.DropRates!.GameUnavailableReason!="noGameRateManifest"));
                    if(n==run.Start+run.Count-1 && n<manifest.Count) runIndex++;
                }
                NativeItemCodec.Check(m.SetNumber == n && m.SetId == manifest.SetId && m.BookDigest == manifest.CookbookSha256 &&
                    m.Seed == (run?.Seed ?? manifest.Seed) && m.DisplayPrefix == manifest.Name && m.Policy!.UniqueDna == manifest.UniqueDna &&
                    m.Description == description && m.Policy == policy && (dnas?.Add(m.Dna) ?? true));
                NativeItemCodec.Check(!sizes.TryGetValue(m.Recipe,out var size) || size == m.Canvas);
                sizes[m.Recipe] = m.Canvas!;
                recipes[m.Recipe] = recipes.GetValueOrDefault(m.Recipe)+1;
                if (!SetLayout.HasModels(m,manifest.Models)) skipped.Add(n);
                foreach (var row in m.VisualTraits!) { var k=(row.Trait_type,row.Value); traits[k]=traits.GetValueOrDefault(k)+1; }
                yield return new(m.Recipe,m.Selection!);
            }
        }
        var byEvent = ObservedSelections.Count(manifest.SetId!,Events(),ct);
        NativeItemCodec.Check(manifest.Models is null ? skipped.Count==manifest.Count :
            (manifest.Models.Skipped ?? []).SequenceEqual(skipped));
        var expectedSizes = SetCanvases.Block(sizes);
        NativeItemCodec.Check(expectedSizes is null ? manifest.Canvases is null :
            manifest.Canvases?.Count==expectedSizes.Count && expectedSizes.All(p=>manifest.Canvases.GetValueOrDefault(p.Key)==p.Value));
        double Pct(int count) => Math.Round((double)count/manifest.Count*100,2);
        NativeItemCodec.Check(manifest.Distribution.SequenceEqual(recipes.Select(p=>new RecipeCount(p.Key,p.Value,Pct(p.Value)))));
        NativeItemCodec.Check(manifest.Rarity.SequenceEqual(traits.OrderBy(p=>p.Key.Item1,StringComparer.Ordinal)
            .ThenBy(p=>p.Key.Item2,StringComparer.Ordinal).Select(p=>new RarityAttribute(p.Key.Item1,p.Key.Item2,Pct(p.Value)))));
        long resourceBytes=0;
        for (int n=1; n<=manifest.Count; n++)
        {
            ct.ThrowIfCancellationRequested();
            var data = await ReadRow(n).ConfigureAwait(false);
            NativeItemCodec.Check(System.Security.Cryptography.SHA256.HashData(data).AsSpan().SequenceEqual(hashes[n-1]));
            receipt?.Invoke("nfty/"+SetLayout.Stem(n)+".json",Convert.ToHexStringLower(hashes[n-1]));
            var m = DecodeRow(data,n);
            NativeItemCodec.Check(m.DropRates!.Observed == byEvent.Of(m.Recipe,m.Selection!) &&
                m.Rarity.All(r=>r.RarityPct==Pct(traits[(r.Trait_type,r.Value)])));
            foreach (var r in m.Resources!)
            {
                try
                {
                var path=Path.Combine(dir,r.Path); Local(Path.GetDirectoryName(path)!); Local(path);
                using var source=File.OpenRead(path);
                long length=source.Length;
                NativeItemCodec.Check(length<=NativeItemCodec.MaxTotal-resourceBytes); resourceBytes+=length;
                bool image=r.Path.StartsWith("images/",StringComparison.Ordinal);
                if (image)
                {
                    // The decoder alone can accept trailing bytes after IEND. Reuse the
                    // authoring archive's bounded still-PNG envelope check on this held stream,
                    // with independent per-image dimension/resource limits.
                    try { IngredientArchive.CheckNativePng(source,length,new ArchiveInputBudget(path),ct); }
                    catch(EndOfStreamException ex) { throw new InvalidDataException("Native image requires one complete still PNG.",ex); }
                    source.Position=0;
                }
                NativeItemCodec.Check(r.Sha256 == await NativeItemCodec.Hash(source,ct).ConfigureAwait(false));
                receipt?.Invoke(r.Path,r.Sha256);
                if (image)
                {
                    try
                    {
                        source.Position=0;
                        var info=ImageFormats.Identify(source);
                        NativeItemCodec.Check(info.Metadata.DecodedImageFormat?.Name=="PNG" &&
                            m.Canvas==new Model.Dimensions(info.Width,info.Height) &&
                            (long)info.Width*info.Height<=Model.Dimensions.MaxPixels);
                        source.Position=0;
                        using var pixels=ImageFormats.Load(source);
                        NativeItemCodec.Check(pixels.Width==info.Width && pixels.Height==info.Height && pixels.Frames.Count==1);
                    }
                    catch(Exception ex) when(ex is ImageFormatException or EndOfStreamException)
                    {
                        throw new InvalidDataException("A declared native PNG is not decodable.",ex);
                    }
                }
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException or ImageFormatException or InvalidDataException)
                {
                    throw new InvalidDataException("Invalid native Set resource "+r.Path+". Check the recorded media; an image must be one complete, unmodified still PNG.");
                }
            }
            yield return m;
        }
    }

    internal static async Task ExtractNative(string path,string dir,CancellationToken ct)
    {
        if (string.Equals(Path.GetExtension(path),Archives.SealedExtension,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A sealed .tin is view-only, not a working native Set.");
        SetLayout.NoLinks(path);
        var budget=new ArchiveInputBudget(path);
        using var source=await budget.OpenBookSource(true,ct).ConfigureAwait(false);
        using var zip=OpenCurrentArchive();
        ZipArchive OpenCurrentArchive()
        {
            try { return budget.Open(source,ct,leaveOpen:true); }
            catch(InvalidDataException) {
                string name=Path.GetFileName(path);
                string subject=name.Length is >0 and <=96 && name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_' or ' ') ? "'"+name+"'" : "The selected file";
                throw new InvalidDataException(subject+" is not a readable working Set. Choose a native .set archive, or a Set folder's set.json.");
            }
        }
        budget.Inspect(zip,ct);
        NativeItemCodec.Check(!budget.AmbiguousMembers);
        var entries=zip.Entries.ToDictionary(e=>e.FullName,StringComparer.Ordinal);
        if(!entries.ContainsKey(SetLayout.ManifestFile)) throw new InvalidDataException("A working native Set requires set.json.");
        async Task Pull(string relative,long cap)
        {
            ct.ThrowIfCancellationRequested();
            if (!entries.Remove(relative,out var entry) || entry.Length>cap)
                throw new InvalidDataException("Missing or oversized native archive member.");
            string dest=Path.Combine(dir,relative);
            using var input=entry.Open();
            using var file=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            await SetLayout.CopyExactly(input,file,entry.Length,ct).ConfigureAwait(false);
        }
        await Pull(SetLayout.ManifestFile,NativeSetContract.MaxManifestBytes).ConfigureAwait(false);
        var manifest=NativeSetContract.Read(SetLayout.ManifestPath(dir),nativeItems:true);
        NativeItemCodec.Check(manifest.Count is >0 and <=ObservedSelections.MaxItems && 2L*manifest.Count<=entries.Count);
        foreach(var sub in new[]{SetLayout.ImagesDir,SetLayout.NftyDir,SetLayout.ModelsDir})
            Directory.CreateDirectory(Path.Combine(dir,sub));
        for(int n=1;n<=manifest.Count;n++)
        {
            string relative="nfty/"+SetLayout.Stem(n)+".json";
            await Pull(relative,NativeItemCodec.MaxBytes).ConfigureAwait(false);
            var m=NativeItemCodec.Decode(await NativeItemCodec.ReadBytes(Path.Combine(dir,relative),ct).ConfigureAwait(false));
            NativeItemCodec.Check(m.SetNumber==n);
            foreach(var resource in m.Resources!)
                await Pull(resource.Path,NativeItemCodec.MaxTotal).ConfigureAwait(false);
        }
        NativeItemCodec.Check(entries.Count==0);
    }

    internal static PublicProjectionResult ProjectNative(NftyMetadata item,PublicProfile profile)
    {
        // Validate the complete detached snapshot even for in-memory callers. No public file is
        // read, written or authorized here. Profile naming maps from the immutable logical number.
        var m=NativeItemCodec.Decode(NativeItemCodec.Encode(item));
        var address=profile.Address(m.SetNumber);
        var model=m.Resources!.SingleOrDefault(r=>r.Path.EndsWith(".glb",StringComparison.Ordinal) || r.Path.EndsWith(".gltf",StringComparison.Ordinal));
        return PublicProjection.Create(profile,m.SetNumber,m.DisplayPrefix!,m.Description!,m.VisualTraits!,m.Item!,address.ImageEntry,
            model is null ? null : SetLayout.ModelsDir+"/"+address.Stem+Path.GetExtension(model.Path));
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a directory holding a cooked Set.
    /// </summary>
    /// <param name="path">The path to test.</param>
    /// <returns>True when it is a folder with a <c>set.json</c> in it.</returns>
    /// <remarks>
    /// <para>A Set is the one archive kind that is also a FOLDER — <c>generate --out</c> writes one
    /// and <c>--pack</c> is optional — so a caller dispatching on the file type has a question
    /// <c>Archives.KindOf</c> cannot answer: that method resolves an EXTENSION, and a directory has
    /// none. This is outside its domain rather than a second copy of it.</para>
    ///
    /// <para>It asks for <c>set.json</c> rather than merely for a directory, so an ordinary folder
    /// still falls through to whatever the caller does with a path it does not recognise instead of
    /// being guessed at — the same rule the extension table follows.</para>
    /// </remarks>
    public static bool IsSetFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
        string header = SetLayout.ManifestPath(path);
        if (!File.Exists(header)) return false;
        _ = NativeSetContract.Read(header);
        return true;
    }

    /// <summary>Reads a Set.</summary>
    /// <param name="path">A Set folder, or a <c>.set</c> archive.</param>
    /// <param name="parallelism">How wide the per-asset JSON parsing may run; null means <see cref="Parallelism.Default"/>. The result never depends on it.</param>
    /// <returns>The manifest and items; the caller owns it and must dispose it.</returns>
    /// <exception cref="CorruptSetException">The Set is missing or malformed.</exception>
    public static LoadedSet Read(string path, Parallelism? parallelism = null) => Read(path, NewTemp, parallelism);

    private static string NewTemp() => Directory.CreateTempSubdirectory("nfty-set-").FullName;

    /// <summary><see cref="Read(string, Parallelism?)"/> with the temp directory supplied, so a test can watch it go.</summary>
    internal static LoadedSet Read(string path, Func<string> newTemp, Parallelism? parallelism = null)
    {
        path = FolderOfManifest(path);
        if (!File.Exists(path)) return Load(path, null, path, CancellationToken.None, parallelism);
        // A .set archive (or any file) → extract to a temp dir, which goes again if anything fails.
        using var zip = NativeSetContract.OpenArchive(path);
        string temp = newTemp();
        try { zip.ExtractToDirectory(temp); }
        catch (InvalidDataException) { DeleteQuietly(temp); throw NotAnArchive(path); }
        catch { DeleteQuietly(temp); throw; }
        return Load(temp, temp, path, CancellationToken.None, parallelism);
    }

    /// <summary>
    /// A Set folder's own <c>set.json</c>, picked where a Set was asked for (a file picker cannot
    /// choose a folder), names that folder: it is read as the folder. Any other path is unchanged.
    /// </summary>
    /// <remarks>Without this the file was handed to the zip reader, and the reader's own words
    /// ("End of Central Directory record could not be found") were all the author was told.</remarks>
    internal static string FolderOfManifest(string path) =>
        File.Exists(path)
        && string.Equals(Path.GetFileName(path), SetLayout.ManifestFile, StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(Path.GetFullPath(path)) is { Length: > 0 } dir
            ? dir
            : path;

    // A file that is not a zip at all: say what was expected, in product words, not the zip reader's.
    private static CorruptSetException NotAnArchive(string path) =>
        new(path, $"'{Path.GetFileName(path)}' is not a cooked Set. Choose a .set file, or a Set folder's set.json.");

    /// <summary>Parses an unpacked Set. Owns <paramref name="temp"/> on failure: deletes it before
    /// rethrowing, so a canceled or broken read leaves nothing in TEMP.</summary>
    /// <param name="dir">The folder holding <c>set.json</c>.</param>
    /// <param name="temp">The temp copy to delete on failure (and to hand to the result), or null.</param>
    /// <param name="path">What the caller asked for, for messages.</param>
    /// <param name="ct">Checked before each asset.</param>
    /// <param name="parallelism">How wide the per-asset JSON parsing may run; null means <see cref="Parallelism.Default"/>. The result never depends on it.</param>
    /// <param name="progress">One report per asset parsed, in order, one at a time.</param>
    internal static LoadedSet Load(string dir, string? temp, string path, CancellationToken ct,
        Parallelism? parallelism = null, IProgress<SetReadProgress>? progress = null)
    {
        try
        {
            string setJson = SetLayout.ManifestPath(dir);
            if (!File.Exists(setJson))
                throw new FileNotFoundException($"Not a cooked Set — 'set.json' was not found in {path}.");

            var manifest = NativeSetContract.Read(setJson);

            // The names the per-asset files carry: the writer's own unless an export renamed them and
            // said so. An unknown spelling is refused, not guessed - a wrong guess opens a Set of
            // missing pictures that looks like damage.
            var naming = manifest.FileNaming;
            if (!naming.IsKnown)
                throw new CorruptSetException(path,
                    $"The Set in {path} names its files '{naming.Naming}', which this build does not know.");

            string nftyDir = Path.Combine(dir, SetLayout.NftyDir);
            string imagesDir = Path.Combine(dir, SetLayout.ImagesDir);
            var items = new List<SetItem>();
            if (Directory.Exists(nftyDir))
            {
                // ORDERED BY THE NUMBER, NOT BY THE FILENAME. The stem is zero-padded to FOUR, so
                // it stops padding at 9,999 and "10000.json" sorts ordinally BEFORE "9999.json" —
                // which made a collection past ten thousand assets load with its last ten thousand
                // in front. That is the order the Set browser's grid shows and the order this list
                // carries, so it was a real ordering bug rather than a cosmetic one.
                //
                // Fixed HERE rather than by widening the pad, deliberately. The stem is part of a
                // layout that has shipped: `metadata/NNNN.json` records its own image path, so
                // renaming would strand every URL already published from a cooked Set, and `extend`
                // adds assets to a Set whose existing files are already named — a collection-wide
                // width would leave one Set holding two paddings. Sorting by the number nfty
                // actually has is correct at every size and changes no byte on disk.
                //
                // PARSED IN PARALLEL, SORTED AFTERWARDS. Each file is parsed on its own into a slot;
                // the sort is by number, never by completion. The file list is sorted ordinally
                // first, so when several files are damaged the same one is always the one named.
                var files = Directory.EnumerateFiles(nftyDir, "*.json").ToList();
                files.Sort(StringComparer.Ordinal);
                var parsed = new NftyMetadata[files.Count];
                // Counted and reported under one lock, so a caller's handler sees 1, 2, 3 … in
                // order, one call at a time, whatever the parallel parse finishes first.
                var gate = new Lock();
                int done = 0;
                progress?.Report(new SetReadProgress(0, files.Count));
                ParallelWork.For(files.Count, parallelism ?? Parallelism.Default, ct, i =>
                {
                    parsed[i] = SetItemFile.ReadNfty(files[i], File.ReadAllText(files[i]));
                    if (progress is not null)
                        lock (gate) progress.Report(new SetReadProgress(++done, files.Count));
                });

                foreach (var m in parsed.OrderBy(m => m.SetNumber))
                {
                    items.Add(new SetItem(m.SetNumber, Path.Combine(imagesDir, naming.ImageFile(m.SetNumber)),
                        m.Dna, m.Recipe, m.Rarity, m.Layers, m.AbsentLayers));
                }
            }

            return new LoadedSet
            {
                Manifest = manifest,
                Items = items,
                SourceDirectory = dir,
                TempDir = temp,
            };
        }
        catch
        {
            if (temp is not null) DeleteQuietly(temp);
            throw;
        }
    }

    private static void DeleteQuietly(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort: TEMP is cleaned eventually */ }
    }

    /// <summary>Reads a Set off the calling thread, honoring <paramref name="ct"/> throughout: during
    /// the unpack (the archive extracts asynchronously) and between assets while parsing. A canceled
    /// or failed read deletes its unpacked copy.</summary>
    /// <param name="path">A Set folder, or a <c>.set</c> archive.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <param name="parallelism">How wide the per-asset JSON parsing may run; null means <see cref="Parallelism.Default"/>. The result never depends on it.</param>
    /// <returns>The manifest and items; the caller owns it and must dispose it.</returns>
    /// <param name="progress">Receives one report per asset parsed, in increasing order, one at a
    /// time; nothing during the unpack of a <c>.set</c>, which counts nothing it could report.</param>
    public static Task<LoadedSet> ReadAsync(string path, CancellationToken ct = default,
        Parallelism? parallelism = null, IProgress<SetReadProgress>? progress = null) =>
        ReadAsync(path, ct, NewTemp, parallelism, progress);

    /// <summary><see cref="ReadAsync(string, CancellationToken, Parallelism?, IProgress{SetReadProgress}?)"/> with the temp directory supplied.</summary>
    internal static async Task<LoadedSet> ReadAsync(string path, CancellationToken ct, Func<string> newTemp,
        Parallelism? parallelism = null, IProgress<SetReadProgress>? progress = null)
    {
        path = FolderOfManifest(path);
        if (!File.Exists(path)) return await Task.Run(() => Load(path, null, path, ct, parallelism, progress), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        using var zip = NativeSetContract.OpenArchive(path);
        string temp = newTemp();
        try
        {
            try { await zip.ExtractToDirectoryAsync(temp, ct).ConfigureAwait(false); }
            catch (InvalidDataException) { throw NotAnArchive(path); }
            // Load owns the copy once it runs; if the token stops it from starting, the catch does.
            return await Task.Run(() => Load(temp, temp, path, ct, parallelism, progress), ct).ConfigureAwait(false);
        }
        catch
        {
            DeleteQuietly(temp);
            throw;
        }
    }
}
