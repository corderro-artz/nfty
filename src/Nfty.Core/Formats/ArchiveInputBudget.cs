using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Nfty.Core.Model;

namespace Nfty.Core.Formats;

// One operation owns the counters; nested archives inherit them. Nothing is shared across
// requests or cached on a caller-owned ZipArchive. Small injected limits let tests use ordinary files.
internal sealed record ArchiveReadLimits(int Levels = 3, int Entries = 65_536,
    long ExpandedBytes = 4L * 1024 * 1024 * 1024, long ManifestBytes = 64L * 1024 * 1024,
    long DirectoryBytes = 64L * 1024 * 1024);

internal sealed class ArchiveInputBudget
{
    private sealed class Totals(ArchiveReadLimits limits)
    {
        internal readonly ArchiveReadLimits Limits = limits;
        internal int Entries;
        internal long Expanded, Metadata, Directory;
    }

    internal static StringComparer MemberComparer => StringComparer.OrdinalIgnoreCase;
    private readonly Totals totals;
    internal string Source { get; }
    internal int Level { get; }
    private bool directoryChecked;
    internal bool HasGrammar { get; set; }
    internal bool AmbiguousMembers { get; private set; }
    internal ArchiveInputBudget(string source, ArchiveReadLimits? limits = null)
        : this(source, 1, new Totals(limits ?? new())) { }

    private ArchiveInputBudget(string source, int level, Totals totals) =>
        (Source, Level, this.totals) = (source, level, totals);

    internal ArchiveInputBudget FreshRoot() => new(Source, totals.Limits);

    internal ArchiveInputBudget Child(string entry)
    {
        if (Level >= totals.Limits.Levels) throw Failure("container depth");
        return new ArchiveInputBudget($"{Source}!{entry}", Level + 1, totals) { HasGrammar = HasGrammar };
    }

    // ZipArchive.Entries materializes the entire central directory. On streams we own, count
    // fixed headers and skip variable-length names/extras/comments before giving the BCL the
    // stream. The BCL remains the decoder for ZIP members, flags, compression and ZIP64 extras.
    internal ZipArchive OpenFile(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var stream = File.OpenRead(Source);
        try { return Open(stream, ct); }
        catch { stream.Dispose(); throw; }
    }

    internal ZipArchive Open(Stream stream, CancellationToken ct = default, bool leaveOpen = false)
    {
        ct.ThrowIfCancellationRequested();
        CheckDirectory(stream, ct);
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen);
    }

    // Windows read sharing denies both writes and replacement for the lifetime of our handle.
    // On POSIX, a path can be replaced while open and a writer can ignore cooperative locks.
    // Pin our own private byte snapshot there, so both decoding and provenance use identical bytes.
    internal Task<Stream> OpenBookSource(bool asynchronous, CancellationToken ct) =>
        OpenPinnedSource(asynchronous, ct, forceSnapshot: false);

    // Unlike a finite cook operation, a gallery may stay open across another editor's atomic
    // Save. Windows denies replacement even with delete sharing; use a bounded private copy on
    // every OS for this viewer-only lifetime, and release the original read handle immediately.
    internal Task<Stream> OpenViewerSource(CancellationToken ct) =>
        OpenPinnedSource(false, ct, forceSnapshot: true);

    private async Task<Stream> OpenPinnedSource(bool asynchronous, CancellationToken ct, bool forceSnapshot)
    {
        ct.ThrowIfCancellationRequested();
        var source = new FileStream(Source, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            asynchronous ? FileOptions.Asynchronous : FileOptions.None);
        // Apply the same physical byte cap to the exact held handle on either OS. ZIP
        // member accounting alone excludes any bytes outside the archive directory and members.
        long remaining = totals.Limits.ExpandedBytes + 2 * totals.Limits.DirectoryBytes + 128 * 1024;
        try
        {
            if (source.Length > remaining) throw Failure("snapshot bytes");
            if (OperatingSystem.IsWindows() && !forceSnapshot) return source;
        }
        catch { source.Dispose(); throw; }
        using (source)
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                BufferSize = 64 * 1024,
                Options = FileOptions.DeleteOnClose | (asynchronous ? FileOptions.Asynchronous : FileOptions.None)
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var snapshot = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
            try
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = asynchronous ? await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)
                            : source.Read(buffer);
                        if (n == 0) break;
                        if (n > remaining) throw Failure("snapshot bytes");
                        if (asynchronous) await snapshot.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        else snapshot.Write(buffer, 0, n);
                        remaining -= n;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                snapshot.Position = 0;
                return snapshot;
            }
            catch { snapshot.Dispose(); throw; }
        }
    }

    private void CheckDirectory(Stream s, CancellationToken ct)
    {
        static ushort U16(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b[i..]);
        static uint U32(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt32LittleEndian(b[i..]);
        static ulong U64(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt64LittleEndian(b[i..]);
        InvalidDataException Invalid() => new($"{Source}: invalid ZIP central directory.");
        long length = s.Length;
        if (length < 22) throw Invalid();
        // Normally there is no comment: read only the footer. With a comment, search the
        // bounded final 64 KiB and require its stated size to end exactly at EOF.
        Span<byte> footer = stackalloc byte[22];
        s.Position = length - footer.Length;
        s.ReadExactly(footer);
        long end = length - 22;
        if (U32(footer, 0) != 0x06054b50 || U16(footer, 20) != 0)
        {
            byte[] tail = new byte[(int)Math.Min(length, 22 + ushort.MaxValue)];
            s.Position = length - tail.Length;
            s.ReadExactly(tail);
            int offset = tail.Length - 22;
            while (offset >= 0 && !(U32(tail, offset) == 0x06054b50 &&
                U16(tail, offset + 20) == tail.Length - 22 - offset)) offset--;
            if (offset < 0) throw Invalid();
            tail.AsSpan(offset, 22).CopyTo(footer);
            end = length - tail.Length + offset;
        }
        if (U16(footer, 4) != 0 || U16(footer, 6) != 0 || U16(footer, 8) != U16(footer, 10)) throw Invalid();
        ulong count = U16(footer, 10), bytes = U32(footer, 12), start = U32(footer, 16);
        if ((count == ushort.MaxValue || bytes == uint.MaxValue || start == uint.MaxValue) && end >= 20)
        {
            Span<byte> locator = stackalloc byte[20];
            s.Position = end - 20;
            s.ReadExactly(locator);
            if (U32(locator, 0) == 0x07064b50)
            {
                ulong record = U64(locator, 8);
                if (U32(locator, 4) != 0 || U32(locator, 16) != 1 || end < 76 || record > (ulong)(end - 76)) throw Invalid();
                s.Position = (long)record;
                Span<byte> zip64 = stackalloc byte[56];
                s.ReadExactly(zip64);
                if (U32(zip64, 0) != 0x06064b50 || U64(zip64, 4) < 44 || U32(zip64, 16) != 0 ||
                    U32(zip64, 20) != 0 || U64(zip64, 24) != U64(zip64, 32)) throw Invalid();
                count = U64(zip64, 32); bytes = U64(zip64, 40); start = U64(zip64, 48);
                end = (long)record;
            }
        }
        if (count > (ulong)(totals.Limits.Entries - totals.Entries)) throw Failure("entry count");
        if (bytes > (ulong)(totals.Limits.DirectoryBytes - totals.Directory)) throw Failure("directory bytes");
        totals.Directory += (long)bytes;
        directoryChecked = true;
        if (start > (ulong)end || bytes > (ulong)end - start) throw Invalid();
        long stop = (long)(start + bytes);
        s.Position = (long)start;
        Span<byte> header = stackalloc byte[46];
        for (ulong n = 0; n < count; n++)
        {
            ct.ThrowIfCancellationRequested();
            if (stop - s.Position < header.Length) throw Invalid();
            s.ReadExactly(header);
            if (U32(header, 0) != 0x02014b50) throw Invalid();
            int skip = U16(header, 28) + U16(header, 30) + U16(header, 32);
            if (skip > stop - s.Position) throw Invalid();
            s.Position += skip;
        }
        if (s.Position != stop || stop != end) throw Invalid();
    }

    internal void Inspect(ZipArchive zip, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var entries = zip.Entries;
        if (entries.Count > totals.Limits.Entries - totals.Entries) throw Failure("entry count");
        totals.Entries += entries.Count;
        var names = new HashSet<string>(MemberComparer);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.FullName;
            if (!directoryChecked)
            {
                // Public overloads accepting a caller-created ZipArchive have no access to its
                // raw central directory; still bound the visible metadata before reading any entry.
                long overhead = 46L + System.Text.Encoding.UTF8.GetByteCount(name) +
                    System.Text.Encoding.UTF8.GetByteCount(entry.Comment);
                if (overhead > totals.Limits.DirectoryBytes - totals.Directory) throw Failure("directory bytes");
                totals.Directory += overhead;
            }
            if (!IsRelativeName(name)) throw new InvalidDataException($"{Source}: invalid archive entry name.");
            if (!names.Add(name.TrimEnd('/')))
            {
                if (name.TrimEnd('/').Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{Source}: ambiguous manifest.json.");
                // First report a duplicate variant ID from the manifest when that is the cause;
                // either defect is rejected before extracting anything except the manifest.
                AmbiguousMembers = true;
            }
            long length = entry.Length;
            if (length < 0 || length > totals.Limits.ExpandedBytes - totals.Expanded) throw Failure("expanded bytes");
            totals.Expanded += length;
            if (name == "manifest.json") ChargeManifest(length);
        }
    }

    internal void ChargeNativePixels(int width, int height)
    {
        long pixels = (long)width * height;
        if (width <= 0 || height <= 0 || pixels > Dimensions.MaxPixels) throw Failure("native image dimensions");
        long bytes = 4 * pixels;
        if (bytes > totals.Limits.ExpandedBytes - totals.Expanded) throw Failure("expanded bytes (including native RGBA)");
        totals.Expanded += bytes;
    }

    internal void ChargeManifest(long length)
    {
        if (length < 0 || length > totals.Limits.ManifestBytes - totals.Metadata) throw Failure("manifest bytes");
        totals.Metadata += length;
    }

    private InvalidDataException Failure(string what) => new($"{Source}: authoring archive exceeds the {what} budget.");

    internal static bool IsRelativeName(string name)
    {
        if (name.Length == 0 || name[0] == '/' || name.Contains('\\') || name.Contains(':') ||
            name.Any(char.IsControl)) return false;
        string content = name.EndsWith('/') ? name[..^1] : name;
        return content.Length > 0 && content.Split('/').All(part => part is not ("" or "." or ".."));
    }

    // The directory is only a reservation. Read actual bytes up to that reservation, including
    // an EOF check, before materializing an array. Do not preallocate a claimed multi-GB length.
    internal static MemoryStream Extract(Stream input, long length, CancellationToken ct = default)
    {
        if (length < 0 || length > Array.MaxLength)
            throw new InvalidDataException("Archive entry exceeds the in-memory asset size limit.");
        var output = new MemoryStream((int)Math.Min(length, 64 * 1024));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long left = length;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                int n = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (n == 0) throw LengthError();
                output.Write(buffer, 0, n);
                left -= n;
            }
            ct.ThrowIfCancellationRequested();
            if (input.ReadByte() != -1) throw LengthError();
            output.Position = 0;
            return output;
        }
        catch { output.Dispose(); throw; }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static async Task<MemoryStream> ExtractAsync(Stream input, long length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (length < 0 || length > Array.MaxLength)
            throw new InvalidDataException("Archive entry exceeds the in-memory asset size limit.");
        var output = new MemoryStream((int)Math.Min(length, 64 * 1024));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long left = length;
            while (left > 0)
            {
                int n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), ct).ConfigureAwait(false);
                if (n == 0) throw LengthError();
                output.Write(buffer, 0, n);
                left -= n;
            }
            if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0) throw LengthError();
            output.Position = 0;
            return output;
        }
        catch { output.Dispose(); throw; }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static InvalidDataException LengthError() => new("Archive entry length differs from its declared size.");
}
