using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Nfty.Core.Formats;
using Nfty.Core.Imaging;
using Nfty.Core.Output;

namespace Nfty.Core.Publish.Community;

/// <summary>
/// Decides whether a packed Set may go in the community gallery. This half judges the ARCHIVE
/// itself, without extracting anything: a public gallery takes files from strangers, so a zip bomb,
/// a path that climbs out of its folder, a link, or a stray file must be refused before any reader
/// opens the contents.
/// </summary>
/// <remarks>Everything here reports; nothing throws, so every surface can show the same sentences
/// (<see cref="ShareRules"/>). Sizes and the entry count come from the zip's central directory,
/// which a hostile file can lie about, so a consumer that extracts must still enforce its own
/// limits while reading; this check refuses what is visibly wrong.</remarks>
public static partial class ShareCheck
{
    private const int MaxStrayReports = 10;

    [GeneratedRegex("^[A-Za-z]:")]
    private static partial Regex DriveLetter();

    /// <summary>Inspects the archive at <paramref name="setPath"/> and lists what keeps it out of the gallery.</summary>
    /// <param name="setPath">A packed <c>.set</c> file.</param>
    /// <returns>Problems in <see cref="ShareRules"/>' words; empty when the archive is safe and shaped like a Set. A hostile archive yields one problem and stops there.</returns>
    public static IReadOnlyList<string> CheckArchive(string setPath)
    {
        long length;
        try { length = new FileInfo(setPath).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return [ShareRules.NotASet]; }
        if (length > ShareRules.MaxSetBytes) return [ShareRules.SetTooLarge(length, 0)];

        try
        {
            using var zip = ZipFile.OpenRead(setPath);
            return Inspect(zip);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException
                                      or NotSupportedException or InvalidOperationException)
        {
            return [ShareRules.NotASet];
        }
    }

    /// <summary>
    /// Judges a packed Set for the gallery: the archive first, then the Set inside it.
    /// </summary>
    /// <param name="setPath">A packed <c>.set</c> file.</param>
    /// <param name="ct">Stops the check; the only thing that throws.</param>
    /// <returns>The facts the gallery lists, or the problems that keep the Set out (facts then carry defaults). Bad input never throws: every failure becomes a sentence from <see cref="ShareRules"/>.</returns>
    public static Task<ShareFacts> CheckAsync(string setPath, CancellationToken ct = default) =>
        CheckAsync(setPath, ct, null);

    /// <summary>Test seams: what a check does at the points a test needs to reach.</summary>
    internal sealed class Hooks
    {
        /// <summary>Runs after every chunk the real-byte count reads.</summary>
        public Action? OnChunk { get; init; }
        /// <summary>Runs after every check, just before the file is looked at once more.</summary>
        public Action? AfterChecks { get; init; }
        /// <summary>Runs after the archive check, before the file is hashed.</summary>
        public Action? AfterArchiveCheck { get; init; }
    }

    internal static Task<ShareFacts> CheckAsync(string setPath, CancellationToken ct, Hooks? hooks) =>
        // The archive checks read the file synchronously (up to 1 GiB of inflating), so the whole
        // thing runs on the pool: a UI caller gets its thread back before the first byte is read.
        Task.Run(() => CheckCoreAsync(setPath, ct, hooks), ct);

    private static async Task<ShareFacts> CheckCoreAsync(string setPath, CancellationToken ct, Hooks? hooks)
    {
        var before = TryStamp(setPath);
        if (Archives.TryKindOf(setPath, out var kind) && kind == ArchiveKind.Sealed) return Refuse(ShareRules.Sealed);
        DirectoryInfo? work = null;
        try
        {
            // Return the existing local diagnostics before touching a scratch directory.
            using (var source = File.OpenRead(setPath))
            {
                if (source.Length > ShareRules.MaxSetBytes) return Refuse(ShareRules.SetTooLarge(source.Length, 0));
                using var directory = OpenDirectory(source, ct);
                if (Preflight(directory, ct, out _) is { Count: > 0 } reasons) return Refuse([.. reasons]);
            }
            hooks?.AfterArchiveCheck?.Invoke();
            if (before is null || TryStamp(setPath) != before) return Refuse(ShareRules.FileChanged);
            work = Directory.CreateTempSubdirectory("nfty-share-verify-");
            using var held = await FreezeAsync(setPath, work.FullName, ShareRules.MaxSetBytes, ct).ConfigureAwait(false);
            var facts = await CheckHeldAsync(held, work.FullName, ct, hooks?.OnChunk).ConfigureAwait(false);
            hooks?.AfterChecks?.Invoke();
            return TryStamp(setPath) != before ? Refuse(ShareRules.FileChanged) : facts;
        }
        catch (OperationCanceledException) { throw; }
        catch (CommunityException e) { return Refuse(e.Message); }
        catch (Exception) { return Refuse(ShareRules.NotASet); }
        finally
        {
            try { work?.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static ZipArchive OpenDirectory(Stream held, CancellationToken ct)
    {
        try
        {
            return new ArchiveInputBudget("community package", new ArchiveReadLimits(Entries: ShareRules.MaxZipEntries))
                .Open(held, ct, leaveOpen: true);
        }
        // The shared ZIP budget reports this before ZipArchive materializes the directory.
        // Keep the gallery's existing, more specific diagnosis for the very same entry cap.
        catch (InvalidDataException e) when (e.Message.EndsWith(" exceeds the entry count budget.", StringComparison.Ordinal))
        { throw new CommunityException(ShareRules.UnsafeArchive(ShareRules.ReasonTooManyFiles)); }
    }

    private static IReadOnlyList<string> Preflight(ZipArchive zip, CancellationToken ct, out SetManifest? manifest)
    {
        manifest = null;
        if (zip.Entries.Any(e => string.Equals(e.FullName, Seal.ManifestEntry, StringComparison.OrdinalIgnoreCase)))
            return [ShareRules.Sealed];
        if (InspectStructure(zip) is { Count: > 0 } problems) return problems;
        try
        {
            manifest = NativeSetContract.AdmitCommunityArchive(zip, "community package", ct);
            return InspectMembers(zip);
        }
        catch (NativeSetContract.PrivateItemFormat) { return [ShareRules.RichNative]; }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or CorruptSetException)
        { return [ShareRules.NotASet]; }
    }

    // A seekable, bounded, private copy. The caller is its sole owner, and disposal deletes it.
    internal static async Task<FileStream> FreezeAsync(string path, string work, long limit, CancellationToken ct)
    {
        using var source = File.OpenRead(path);
        return await FreezeAsync(source, work, limit, ct).ConfigureAwait(false);
    }

    private static async Task<FileStream> FreezeAsync(Stream source, string work, long limit, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var held = new FileStream(Path.Combine(work, Path.GetRandomFileName()), options);
        try
        {
            byte[] chunk = new byte[64 * 1024];
            for (int n; (n = await source.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0;)
            {
                if (n > limit - held.Length) throw new CommunityException(ShareRules.FileChanged);
                await held.WriteAsync(chunk.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            held.Position = 0;
            return held;
        }
        catch { held.Dispose(); throw; }
    }

    internal static async Task<ShareFacts> CheckHeldAsync(Stream held, string work, CancellationToken ct,
        Action? onChunk = null, Func<LoadedSet, ShareFacts, Task>? preview = null)
    {
        try
        {
            using var zip = OpenDirectory(held, ct);
            if (Preflight(zip, ct, out var manifest) is { Count: > 0 } problems) return Refuse([.. problems]);
            var book = zip.Entries.FirstOrDefault(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".cbk", StringComparison.OrdinalIgnoreCase));
            if (book is not null)
            {
                // Check the packed source itself before inflating other members or judging any imagery.
                using var member = book.Open();
                using var attachment = await FreezeAsync(member, work, Math.Min(book.Length, ShareRules.MaxUncompressedBytes), ct).ConfigureAwait(false);
                if (attachment.Length != book.Length) return Refuse(ShareRules.NotASet);
                await ShareRules.RequireOrdinaryBookAsync(attachment, manifest!.CookbookSha256, ct).ConfigureAwait(false);
            }
            if (CheckActualBytes(zip, ShareRules.MaxUncompressedBytes, ct, onChunk) is { } tooFar) return Refuse(tooFar);
            held.Position = 0;
            string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(held, ct).ConfigureAwait(false));
            string extracted = Path.Combine(work, "checked-set");
            await zip.ExtractToDirectoryAsync(extracted, ct).ConfigureAwait(false);
            using var set = await SetReader.ReadAsync(extracted, ct).ConfigureAwait(false);
            var facts = Judge(set, digest, book is not null, ct);
            if (facts.Problems.Count == 0) ShareRules.CheckOrdinaryRecords(extracted, set.Manifest, ct);
            if (facts.Problems.Count == 0 && preview is not null) await preview(set, facts).ConfigureAwait(false);
            return facts;
        }
        catch (OperationCanceledException) { throw; }
        catch (CommunityException e) { return Refuse(e.Message); }
        catch (Exception) { return Refuse(ShareRules.NotASet); }
    }

    private static (long Length, DateTime Written)? TryStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return (info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception) { return null; }
    }

    private static ShareFacts Refuse(params string[] problems) =>
        new(problems, 0, [], false, false, null, "", "", "");

    private static ShareFacts Judge(LoadedSet set, string fileSha, bool book, CancellationToken ct)
    {
        var manifest = set.Manifest;
        if (manifest.Files is not null) return Refuse(ShareRules.RenamedExport);

        var items = set.Items;
        if (items.Count == 0) return Refuse(ShareRules.NotASet);
        if (manifest.Count != items.Count || ImageFileCount(set.SourceDirectory) != items.Count)
            return Refuse(ShareRules.CountMismatch);
        if (items.Count > ShareRules.MaxAssets) return Refuse(ShareRules.TooManyAssets(items.Count));

        var ordered = items.OrderBy(i => i.Number).ToList();
        var problems = new List<string>();

        // Each picture is held to ITS RECIPE's size: set.json's canvases block when the Set is mixed,
        // else the first picture's size for every recipe (what a Set with one size has always meant).
        if (!TryIdentify(ordered[0].ImagePath, out int width, out int height))
            return Refuse(ShareRules.ImageUnreadable(Path.GetFileName(ordered[0].ImagePath)));
        var first = new CommunityCanvas(width, height);
        var recorded = SetCanvases.Read(manifest.Canvases);
        CommunityCanvas Expected(SetItem item) =>
            recorded.TryGetValue(item.Recipe, out var d) ? new CommunityCanvas(d.Width, d.Height) : first;

        var canvases = CommunityCanvas.ListOf(ordered.Select(Expected));
        if (canvases.FirstOrDefault(c => c.Width > ShareRules.MaxCanvas || c.Height > ShareRules.MaxCanvas) is { } big)
            return Refuse(ShareRules.CanvasTooLarge(big.Width, big.Height));

        foreach (var item in ordered)
        {
            ct.ThrowIfCancellationRequested();
            if (problems.Count >= MaxStrayReports) break;
            string name = Path.GetFileName(item.ImagePath);
            var want = Expected(item);
            int w = width, h = height;
            if (!ReferenceEquals(item, ordered[0]) && !TryIdentify(item.ImagePath, out w, out h)) problems.Add(ShareRules.ImageUnreadable(name));
            else if (w != want.Width || h != want.Height) problems.Add(ShareRules.ImageWrongSize(name));
        }
        if (problems.Count > 0) return Refuse([.. problems]);

        string fingerprint = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join('\n', ordered.Select(i => i.Dna)))));

        return new ShareFacts([], ordered.Count, canvases, manifest.Models is not null, book,
            manifest.CookbookSha256, manifest.Name, fingerprint, fileSha);
    }

    private static int ImageFileCount(string dir)
    {
        string images = Path.Combine(dir, SetLayout.ImagesDir);
        return Directory.Exists(images) ? Directory.EnumerateFiles(images, "*", SearchOption.AllDirectories).Count() : 0;
    }

    private static bool TryIdentify(string path, out int width, out int height)
    {
        width = height = 0;
        try
        {
            var info = ImageFormats.Identify(path);
            width = info.Width;
            height = info.Height;
            return width > 0 && height > 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Counts the bytes each entry REALLY inflates to. The central directory's sizes are the file's own
    /// claim, and the reader that follows extracts with no limit of its own, so a lying archive is
    /// stopped here: reading stops the moment one entry passes its declared length or the total passes
    /// <paramref name="maxTotal"/>, never inflating further.
    /// </summary>
    /// <param name="zip">The opened archive.</param>
    /// <param name="maxTotal">The real decompressed total allowed.</param>
    /// <param name="ct">Checked after every chunk, so a stop never waits out a gigabyte.</param>
    /// <param name="onChunk">Test seam, called after each chunk.</param>
    /// <returns>The refusal sentence, or null when every entry is as small as it said.</returns>
    internal static string? CheckActualBytes(ZipArchive zip, long maxTotal = ShareRules.MaxUncompressedBytes,
        CancellationToken ct = default, Action? onChunk = null)
    {
        long total = 0;
        foreach (var e in zip.Entries)
        {
            if (IsDirectory(e.FullName)) continue;
            using var s = e.Open();
            if (CountEntry(s, e.Length, ref total, maxTotal, ct, onChunk) is { } refusal) return refusal;
        }
        return null;
    }

    /// <summary>Reads one entry's stream, stopping at the first byte past its declared length or the total.</summary>
    internal static string? CountEntry(Stream s, long declared, ref long total, long maxTotal,
        CancellationToken ct, Action? onChunk)
    {
        var buffer = new byte[81920];
        long entry = 0;
        int n;
        while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
        {
            onChunk?.Invoke();
            ct.ThrowIfCancellationRequested();
            entry += n;
            total += n;
            if (entry > declared || total > maxTotal)
                return ShareRules.UnsafeArchive(ShareRules.ReasonExpandsTooFar);
        }
        return null;
    }

    private static IReadOnlyList<string> Inspect(ZipArchive zip) =>
        InspectStructure(zip) is { Count: > 0 } problems ? problems : InspectMembers(zip);

    private static IReadOnlyList<string> InspectStructure(ZipArchive zip)
    {
        var entries = zip.Entries;
        if (entries.Count > ShareRules.MaxZipEntries)
            return [ShareRules.UnsafeArchive(ShareRules.ReasonTooManyFiles)];

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (!names.Add(e.FullName)) return [ShareRules.UnsafeArchive(ShareRules.ReasonDuplicateName)];
            if (LeavesArchive(e.FullName)) return [ShareRules.UnsafeArchive(ShareRules.ReasonNameLeaves)];
            if (IsLink(e)) return [ShareRules.UnsafeArchive(ShareRules.ReasonHoldsLink)];
        }

        var sizes = entries.Where(e => !IsDirectory(e.FullName)).Select(e => (e.CompressedLength, e.Length));
        if (CheckSizes(sizes) is { } tooFar) return [tooFar];

        return names.Contains(SetLayout.ManifestFile) ? [] : [ShareRules.NotASet];
    }

    private static IReadOnlyList<string> InspectMembers(ZipArchive zip)
    {
        var entries = zip.Entries;
        var problems = new List<string>();
        bool book = false;
        foreach (var e in entries)
        {
            string name = e.FullName;
            if (IsDirectory(name))
            {
                if (!InSetDirectory(name.TrimEnd('/'), isDirectory: true)) Stray(name);
            }
            else if (!name.Contains('/'))
            {
                if (name == SetLayout.ManifestFile) continue;
                if (name.EndsWith(".cbk", StringComparison.OrdinalIgnoreCase) && !book) { book = true; continue; }
                Stray(name);
            }
            else if (!InSetDirectory(name, isDirectory: false)) Stray(name);
        }
        return problems;

        void Stray(string path)
        {
            if (problems.Count < MaxStrayReports) problems.Add(ShareRules.UnexpectedFile(path));
        }
    }

    /// <summary>The expansion test: refuses an entry that grows past <see cref="ShareRules.MaxEntryRatio"/> to one, or entries that together grow past <see cref="ShareRules.MaxUncompressedBytes"/>.</summary>
    /// <param name="entries">Each file entry's compressed and uncompressed size; directories carry no ratio and are left out.</param>
    /// <returns>The refusal sentence, or null when the sizes are fine.</returns>
    internal static string? CheckSizes(IEnumerable<(long Compressed, long Length)> entries)
    {
        long total = 0;
        foreach (var (compressed, length) in entries)
        {
            if (length > (long)ShareRules.MaxEntryRatio * Math.Max(compressed, 1))
                return ShareRules.UnsafeArchive(ShareRules.ReasonExpandsTooFar);
            total += length;
            if (total > ShareRules.MaxUncompressedBytes)
                return ShareRules.UnsafeArchive(ShareRules.ReasonExpandsTooFar);
        }
        return null;
    }

    private static bool IsDirectory(string name) => name.EndsWith('/');

    // Also refuses ':' anywhere (drive letters, NTFS streams) and an empty or '.' segment, which two
    // readers can resolve differently ("images//x", "images/./x").
    private static bool LeavesArchive(string name) =>
        name.StartsWith('/') || name.Contains('\\') || name.Contains(':') || DriveLetter().IsMatch(name)
        || (IsDirectory(name) ? name[..^1] : name).Split('/').Any(s => s is "" or "." or "..");

    // The Unix file type sits in the high 16 bits of the external attributes; 0xA000 is a symlink.
    private static bool IsLink(ZipArchiveEntry e) => ((e.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    // A path below one of the Set's directories. A bare file name at the root is judged by the caller.
    private static bool InSetDirectory(string path, bool isDirectory)
    {
        int slash = path.IndexOf('/');
        if (slash < 0 && !isDirectory) return false;
        string top = slash < 0 ? path : path[..slash];
        return top == SetLayout.ModelsDir || SetLayout.Directories.Contains(top, StringComparer.Ordinal);
    }
}
