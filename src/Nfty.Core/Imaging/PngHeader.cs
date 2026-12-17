using System.Buffers.Binary;
using Nfty.Core.Model;

namespace Nfty.Core.Imaging;

/// <summary>
/// Reads a PNG's pixel size from its header, decoding nothing.
/// </summary>
/// <remarks>This reads the first 24 bytes (signature, IHDR length and type, width, height) and never
/// hands them to ImageSharp, so it does not go through <see cref="ImageFormats"/>: nothing is
/// decoded, identified or parsed beyond two big-endian integers, and the decoder advisories that
/// rule exists for are unreachable from here.</remarks>
public static class PngHeader
{
    /// <summary>A PNG's pixel size, read from its IHDR (width at bytes 16..19, height at 20..23,
    /// big-endian).</summary>
    /// <param name="stream">The PNG, positioned at its start. Left wherever the read ended.</param>
    /// <returns>The size, or null for anything that is not a PNG this can read (short, wrong
    /// signature, zero or negative side).</returns>
    public static Dimensions? TryReadSize(Stream stream)
    {
        Span<byte> head = stackalloc byte[24];
        if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return null;
        if (head[0] != 0x89 || head[1] != 'P' || head[2] != 'N' || head[3] != 'G') return null;
        var w = BinaryPrimitives.ReadInt32BigEndian(head[16..20]);
        var h = BinaryPrimitives.ReadInt32BigEndian(head[20..24]);
        return w > 0 && h > 0 ? new Dimensions(w, h) : null;
    }
}
