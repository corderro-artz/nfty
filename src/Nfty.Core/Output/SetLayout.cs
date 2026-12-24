namespace Nfty.Core.Output;

/// <summary>
/// The parts a cooked Set is made of, named once.
/// </summary>
/// <remarks>
/// <para><b>This exists because four places had their own copy of these four strings</b> — the
/// writer's <c>Prepare</c>, the writer's <c>ReadExisting</c>, <see cref="SetReader"/>, and
/// <see cref="SetReader.IsSetFolder"/> — and a fifth was about to be added by
/// <c>SetWriter.Pack</c>, which is the one that has to be exactly right. A Set folder is a folder
/// the user chose, so the only thing separating "the Set" from "everything else the user keeps
/// there" is this list.</para>
///
/// <para><b>It is an INCLUDE list, and that direction is the whole point.</b> <c>Pack</c> used to
/// zip every file under the output folder and merely exclude a top-level <c>.set</c>, which is
/// unbounded in exactly the wrong direction: cooking into a Kitchen — a folder whose entire purpose
/// is to hold loose <c>.cbk</c>, <c>.rcp</c> and <c>.igt</c> parts — packed the author's complete
/// source into the archive they were about to hand a buyer. No exclusion list can enumerate what a
/// person might leave in a folder; a description of what a Set IS can. It is the same rule
/// <c>Archives.KindOf</c> follows in refusing an unknown extension rather than guessing at it.</para>
///
/// <para>The three directories are taken WHOLE rather than filtered by extension. They are nfty's
/// own namespace inside the user's folder, so the boundary that matters is the directory, not the
/// file type — and filtering on <c>.png</c> would silently drop an asset the day the format grows a
/// second image encoding.</para>
/// </remarks>
public static class SetLayout
{
    // These paths are for the private current native lifecycle only. Public transport never
    // inherits a directory walk, an index file, or an unlisted model companion.
    internal const string LinkedPathMessage = "Linked native paths are not allowed.";

    internal static void NoLinks(string path)
    {
        for (var entry = NativeLocalPath.Canonicalize(path); entry is not null; entry = Path.GetDirectoryName(entry))
        {
            try
            {
                // A dangling symlink can make both Exists calls false. Inspect the entry
                // itself and report only the redacted link refusal; genuine missing paths
                // are permitted here for an unused destination.
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException(LinkedPathMessage);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static string NewDestination(string path,string? sourceDirectory=null)
    {
        string destination=Path.TrimEndingDirectorySeparator(NativeLocalPath.Canonicalize(path));
        NoLinks(destination);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("Native cook requires a new destination. Existing content was not opened for writing.");
        string parent=Path.GetDirectoryName(destination) ?? throw new InvalidDataException("Invalid native destination.");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("Native staging requires an existing parent directory.");
        NoLinks(parent);
        if (sourceDirectory is not null)
        {
            string source=NativeLocalPath.Canonicalize(sourceDirectory);
            NoLinks(source);
            string relative=Path.GetRelativePath(source,destination);
            if (!Path.IsPathRooted(relative) && relative!=".." && !relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal))
                throw new IOException("The new native output must be outside the original Set.");
        }
        return destination;
    }

    internal static async Task CopyExactly(Stream input,Stream output,long expected,CancellationToken ct,string? expectedHash=null)
    {
        using var hash=expectedHash is null ? null : System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        NativeItemCodec.Check(expected is >=0 and <=NativeItemCodec.MaxTotal);
        byte[] buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long left=expected;
            while(left>0)
            {
                int n=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(left,buffer.Length)),ct).ConfigureAwait(false);
                NativeItemCodec.Check(n>0);
                hash?.AppendData(buffer,0,n);
                await output.WriteAsync(buffer.AsMemory(0,n),ct).ConfigureAwait(false); left-=n;
            }
            NativeItemCodec.Check(await input.ReadAsync(buffer.AsMemory(0,1),ct).ConfigureAwait(false)==0);
            if(hash is not null) NativeItemCodec.Check(Convert.ToHexStringLower(hash.GetHashAndReset())==expectedHash);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static bool HasModels(NftyMetadata m,SetModels? options)
    {
        var stem=Stem(m.SetNumber);
        var suffixes=m.Resources!.Where(r=>r.Path.StartsWith("models/",StringComparison.Ordinal))
            .Select(r=>r.Path).Order(StringComparer.Ordinal).ToArray();
        if (options is null) { NativeItemCodec.Check(suffixes.Length==0); return false; }
        NativeItemCodec.Check(float.IsFinite(options.VoxelSize) && options.VoxelSize>0 &&
            options.Pivot is "center" or "bottom-center" or "min-corner" && options.Format is "glb" or "gltf" or "gltf-embedded");
        if (suffixes.Length==0) return false;
        string prefix="models/"+stem;
        string[] expected=options.Format switch {
            "glb"=>[prefix+".glb"], "gltf-embedded"=>[prefix+".gltf"], _=>[prefix+".bin",prefix+".gltf"] };
        NativeItemCodec.Check(suffixes.SequenceEqual(expected,StringComparer.Ordinal));
        return true;
    }

    /// <summary>The name an asset's files share, without extension: its set number padded to four
    /// digits (growing past 9,999), invariant so no culture's digits or sign ever reach a file name.</summary>
    /// <param name="number">The asset's number within the Set.</param>
    /// <returns>For example <c>0042</c>.</returns>
    public static string Stem(int number) => number.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The Set manifest, which is also what identifies a folder as a Set at all.</summary>
    public const string ManifestFile = "set.json";

    /// <summary>The packed archive path inside a Set folder, also used to preflight a new CLI cook.</summary>
    /// <param name="directory">The Set folder.</param>
    /// <returns>The folder's name with a .set extension, or collection.set at a filesystem root.</returns>
    internal static string PackedPath(string directory)
    {
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        // The folder's own name, which is what the sibling archive was called too, so a Set packed
        // by an older build keeps the name people already know it by. A path with no leaf at all (a
        // drive root) would otherwise produce a bare ".set".
        string leaf = Path.GetFileName(dir);
        return Path.Combine(dir, (leaf.Length > 0 ? leaf : "collection") + ".set");
    }

    /// <summary>The generated art, one <c>NNNN.png</c> per asset.</summary>
    public const string ImagesDir = "images";

    /// <summary>The standards-pure OpenSea metadata, one <c>NNNN.json</c> per asset.</summary>
    public const string MetadataDir = "metadata";

    /// <summary>The rich nfty metadata — dna, seed, rarity, per-layer color — one per asset.</summary>
    public const string NftyDir = "nfty";

    /// <summary>The 3D models a modeled cook writes, one per fully-opaque asset. Absent from a Set
    /// cooked without models. NOT taken whole: see <see cref="ModelFilesIn(string)"/>.</summary>
    public const string ModelsDir = "models";

    /// <summary>The subdirectories taken whole, in the order a listing reads best. <c>models/</c> is
    /// deliberately NOT here: it belongs to a Set only as far as <c>set.json</c> says
    /// (<see cref="ModelFilesIn(string)"/>), because a folder named <c>models</c> is a name an art workspace
    /// plausibly already uses.</summary>
    public static IReadOnlyList<string> Directories { get; } =
        [ImagesDir, MetadataDir, NftyDir];

    /// <summary>
    /// The model files <c>set.json</c> in <paramref name="setDir"/> accounts for: for a Set that
    /// recorded a <c>models</c> block, <c>NNNN.glb</c> (or <c>.gltf</c> and <c>.bin</c> per the
    /// recorded format) for each numbered asset that was not recorded as skipped. Nothing else in
    /// <c>models/</c>, and nothing at all for a Set without the block.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="setDir"/> is null or whitespace.</exception>
    /// <param name="setDir">The Set folder.</param>
    /// <returns>Paths relative or absolute as <paramref name="setDir"/>, in <see cref="StringComparer.Ordinal"/> order.</returns>
    /// <remarks>This is the one rule for "which of the folder's <c>models/</c> is the Set's": the
    /// listing, <c>Pack</c>, the exporter and the export dialog all ask here, so a user's own
    /// <c>models/secret-source.blend</c> - or a stray <c>0001.glb</c> beside a Set cooked without
    /// models - cannot ride along into a buyer's archive.</remarks>
    public static IReadOnlyList<string> ModelFilesIn(string setDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setDir);
        string dir = Path.Combine(setDir, ModelsDir);
        var recorded = ReadManifest(setDir);
        if (recorded?.Models is not { } models || !Directory.Exists(dir)) return [];

        var naming = recorded.FileNaming;
        var extensions = ExtensionsFor(models.Format);
        var skipped = models.Skipped is null ? new HashSet<int>() : new HashSet<int>(models.Skipped);
        var files = new List<string>();
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
            // Exactly the name the Set's own naming gives it (the writer pads with D4, growing past
            // 9999; an export may use token ids): a user's own 1.glb or 00002.glb is not a Set file.
            if (naming.NumberOf(file) is not { } number) continue;
            if (number > recorded.Count || skipped.Contains(number)) continue;
            files.Add(file);
        }
        files.Sort(StringComparer.Ordinal);
        return files;
    }

    /// <summary>Model members of a loaded Set. A current working view uses only the verified
    /// positive resource inventory and its owned snapshot, never nearby files or its original location.</summary>
    /// <param name="set">The open Set; the returned paths belong to its lifetime.</param>
    /// <returns>Verified native model member paths, or the established historical listing for a historical view.</returns>
    public static IReadOnlyList<string> ModelFilesIn(LoadedSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.CookbookSearchDirectory is not null)
        {
            if (set.TempDir is null || !string.Equals(set.SourceDirectory,set.TempDir,StringComparison.Ordinal))
                throw new InvalidDataException("Working Set has no owned media snapshot.");
            return set.Items.SelectMany(i=>(i.Native ?? throw new InvalidDataException("Working item has no verified media record."))
                        .ResourceHashes.Keys.Where(name=>name.StartsWith("models/",StringComparison.Ordinal)))
                .Order(StringComparer.Ordinal).Select(name=>Path.Combine(set.SourceDirectory,name.Replace('/',Path.DirectorySeparatorChar))).ToArray();
        }
        if (set.Items.Any(i=>i.Native is not null))
            throw new InvalidDataException("Native media paths require the original verified view.");
        return set.SourceDirectory.Length==0 ? [] : ModelFilesIn(set.SourceDirectory);
    }

    /// <summary>How many assets have a model in <paramref name="setDir"/> - a <c>.gltf</c> with its
    /// <c>.bin</c> is one model, not two.</summary>
    /// <param name="setDir">The Set folder.</param>
    /// <returns>The count of distinct numbered assets among <see cref="ModelFilesIn(string)"/>.</returns>
    public static int ModelCountIn(string setDir) =>
        ModelFilesIn(setDir).Select(f => Path.GetFileNameWithoutExtension(f)).Distinct(StringComparer.Ordinal).Count();

    private static string[] ExtensionsFor(string format) => format switch
    {
        "glb" => [".glb"],
        "gltf" => [".gltf", ".bin"],
        "gltf-embedded" => [".gltf"],
        // A token this build does not know: stay inside nfty's own shapes rather than guess wider.
        _ => [".glb", ".gltf", ".bin"],
    };

    /// <summary>How the Set in <paramref name="setDir"/> names its per-asset files: what its
    /// <c>set.json</c> records, or the writer's own names when it records none or has no manifest.</summary>
    /// <param name="setDir">The Set folder.</param>
    /// <returns>The naming; ask it for a number's file name rather than spelling one here.</returns>
    public static SetFiles NamingOf(string setDir) => ReadManifest(setDir)?.FileNaming ?? SetFiles.Default;

    private static SetManifest? ReadManifest(string setDir)
    {
        string path = ManifestPath(setDir);
        if (!File.Exists(path)) return null;
        return NativeSetContract.Read(path);
    }

    /// <summary>Where a Set folder keeps its manifest.</summary>
    /// <param name="setDir">The Set folder.</param>
    /// <returns>The full path to <c>set.json</c>.</returns>
    public static string ManifestPath(string setDir) => Path.Combine(setDir, ManifestFile);

    /// <summary>
    /// Every file that belongs to the Set in <paramref name="setDir"/>, and nothing else in that
    /// folder.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="setDir"/> is null or whitespace.</exception>
    /// <param name="setDir">The Set folder.</param>
    /// <returns>
    /// Paths relative or absolute as <paramref name="setDir"/>, in <see cref="StringComparer.Ordinal"/>
    /// order. Ordinal because these reach an
    /// output file: the default comparer sorts by the current culture, so the same Set would pack to
    /// a different archive on an <c>en-US</c> machine than on a <c>sv-SE</c> one — the rule every
    /// other sort that reaches disk here already follows.
    /// </returns>
    public static IReadOnlyList<string> FilesIn(string setDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setDir);
        var files = new List<string>();

        string manifest = ManifestPath(setDir);
        if (File.Exists(manifest)) files.Add(manifest);

        foreach (var name in Directories)
        {
            string sub = Path.Combine(setDir, name);
            if (Directory.Exists(sub))
                files.AddRange(Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories));
        }

        files.AddRange(ModelFilesIn(setDir));

        files.Sort(StringComparer.Ordinal);
        return files;
    }
}
