using Nfty.Core.Formats;

namespace Nfty.Core.Output;

public static partial class SetReader
{
    /// <summary>Recognize a working Set folder by its current envelope, without reading items or an index.</summary>
    /// <param name="path">A possible directory.</param>
    /// <returns>False when no manifest exists. An unsupported or malformed manifest is an error, not a reason to try another reader.</returns>
    public static bool IsCurrentFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
        string header=SetLayout.ManifestPath(path);
        if (!File.Exists(header)) return false;
        SetLayout.NoLinks(header);
        _ = NativeSetContract.Read(header,nativeItems:true);
        return true;
    }

    /// <summary>Open a validated current working Set for browsing. No marketplace files or original CookBook are required.</summary>
    /// <param name="source">A working folder, its set.json, or a packed .set.</param>
    /// <param name="ct">Cancels loading; any temporary material is removed.</param>
    /// <returns>A disposable owner of the verified native rows and a private working snapshot of their media.</returns>
    /// <param name="progress">Optional ordered item verification progress.</param>
    public static LoadedSet ReadCurrent(string source, CancellationToken ct = default, IProgress<SetReadProgress>? progress=null) =>
        ReadCurrentAsync(source, ct, progress).GetAwaiter().GetResult();

    /// <inheritdoc cref="ReadCurrent"/>
    public static Task<LoadedSet> ReadCurrentAsync(string source, CancellationToken ct = default, IProgress<SetReadProgress>? progress=null) =>
        ReadCurrentOwnedAsync(source,ct,()=>Directory.CreateTempSubdirectory("nfty-current-view-").FullName,progress);

    internal static async Task<LoadedSet> ReadCurrentOwnedAsync(string source,CancellationToken ct,Func<string> createSnapshot,
        IProgress<SetReadProgress>? progress=null)
    {
        ct.ThrowIfCancellationRequested();
        source = FolderOfManifest(Path.GetFullPath(source));
        string snapshot=createSnapshot();
        bool transferred = false;
        try
        {
            bool archive = File.Exists(source);
            if (archive) await ExtractNative(source, snapshot, ct).ConfigureAwait(false);
            string root = archive ? snapshot : source;
            var rows = new List<SetItem>();
            // Copy only members actually verified by WalkNative, never all files in someone's Kitchen.
            // Receipts bind the second open-by-name on a folder to the original bytes.
            List<(string Path,string Hash)>? receipts = archive ? null : [];
            void Receipt(string path, string hash) => receipts!.Add((path,hash));
            int total=0;
            await foreach (var row in WalkNative(root, archive ? null : Receipt, ct, m=>{ total=m.Count; progress?.Report(new(0,total)); }).ConfigureAwait(false))
            {
                var image = row.Resources!.Single(r => r.Path.StartsWith("images/",StringComparison.Ordinal));
                rows.Add(new SetItem(row.SetNumber, Path.Combine(snapshot,image.Path), row.Dna, row.Recipe,
                    row.Rarity, row.Layers, row.AbsentLayers) { Native = new NativeItem(row) });
                progress?.Report(new(rows.Count,total));
            }

            if (receipts is not null)
                foreach (var (relative,hash) in receipts)
                {
                    ct.ThrowIfCancellationRequested();
                    string src = Path.Combine(root,relative), dest = Path.Combine(snapshot,relative);
                    SetLayout.NoLinks(src);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    using var input = File.OpenRead(src);
                    using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await SetLayout.CopyExactly(input,output,input.Length,ct,hash).ConfigureAwait(false);
                }
            var manifest = NativeSetContract.Read(SetLayout.ManifestPath(snapshot),nativeItems:true);
            ct.ThrowIfCancellationRequested();
            var result = new LoadedSet { Manifest=manifest, Items=rows.AsReadOnly(), SourceDirectory=snapshot, TempDir=snapshot,
                CookbookSearchDirectory=archive ? Path.GetDirectoryName(source) : source };
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred) Directory.Delete(snapshot,true);
        }
    }
}
