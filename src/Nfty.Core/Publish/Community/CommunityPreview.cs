using Nfty.Core.Imaging;
using Nfty.Core.Output;
using SixLabors.ImageSharp;

namespace Nfty.Core.Publish.Community;

/// <summary>
/// The preview sheet a shared Set carries: its first assets stitched into one PNG that holds its own
/// <c>nfty-grid</c> chunk, never more than <see cref="ShareRules.MaxPreviewSide"/> pixels a side.
/// </summary>
/// <remarks>
/// It is the ordinary <see cref="SpriteSheet"/> over a prefix of the Set, so a preview is addressable
/// exactly as a full sheet is: cell <c>n</c> is asset <c>n + 1</c>. Nothing here resamples.
/// </remarks>
public static class CommunityPreview
{
    /// <summary>The most assets a preview shows, however small the art.</summary>
    private const int MaxCells = 64;

    /// <summary>How many assets the preview holds.</summary>
    /// <param name="count">How many assets the Set has.</param>
    /// <param name="cellW">The cell width: the canvas, or the largest width when the Set's recipes differ in size.</param>
    /// <param name="cellH">The cell height: the canvas, or the largest height.</param>
    /// <returns>The largest n up to 64 and up to <paramref name="count"/> whose grid stays within the side limit; 0 when not even one cell fits or there is nothing to show.</returns>
    public static int CellCount(int count, int cellW, int cellH)
    {
        if (count <= 0 || cellW <= 0 || cellH <= 0) return 0;
        for (int n = Math.Min(MaxCells, count); n >= 1; n--)
        {
            var layout = SpriteSheet.Fit(n, cellW, cellH);
            if (layout.Width <= ShareRules.MaxPreviewSide && layout.Height <= ShareRules.MaxPreviewSide)
                return n;
        }
        return 0;
    }

    /// <summary>Writes the preview sheet of a Set.</summary>
    /// <param name="items">The Set's assets.</param>
    /// <param name="destination">The <c>.png</c> to write.</param>
    /// <param name="ct">Stops between assets.</param>
    /// <returns>A task that completes when the file is written.</returns>
    /// <exception cref="ArgumentException">There is nothing to show, or the canvas is too large for even one cell.</exception>
    /// <remarks>Takes the first cells in Set (number) order. The cell is the Set's canvas, read from the first asset's header.
    /// <b>Single-size Sets only</b>, so internal: on a mixed Set a larger asset than the first would spill
    /// into its neighbours. Product code passes the Set's canvases to the other overload.</remarks>
    internal static Task WriteAsync(IReadOnlyList<SetItem> items, string destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        var ordered = items.OrderBy(i => i.Number).ToList();
        if (ordered.Count == 0)
            throw new ArgumentException("A preview needs at least one asset.", nameof(items));
        var info = ImageFormats.Identify(ordered[0].ImagePath);
        return WriteAsync(items, [new CommunityCanvas(info.Width, info.Height)], destination, ct);
    }

    /// <summary>Writes the preview sheet of a Set whose recipes may differ in size.</summary>
    /// <param name="items">The Set's assets.</param>
    /// <param name="canvases">Every canvas size the Set holds (<see cref="ShareFacts.Canvases"/>); at least one.</param>
    /// <param name="destination">The <c>.png</c> to write.</param>
    /// <param name="ct">Stops between assets.</param>
    /// <returns>A task that completes when the file is written.</returns>
    /// <exception cref="ArgumentException">There is nothing to show, or the cell is too large for even one.</exception>
    /// <remarks>The cell is the largest width by the largest height, so the sheet is the ordinary mixed
    /// <see cref="SpriteSheet"/>: each asset bottom-center in its cell, and the grid chunk names that anchor.</remarks>
    public static async Task WriteAsync(IReadOnlyList<SetItem> items, IReadOnlyList<CommunityCanvas> canvases,
        string destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(canvases);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);

        var ordered = items.OrderBy(i => i.Number).ToList();
        if (ordered.Count == 0 || canvases.Count == 0)
            throw new ArgumentException("A preview needs at least one asset.", nameof(items));

        var cell = CommunityCanvas.Largest(canvases);
        int n = CellCount(ordered.Count, cell.Width, cell.Height);
        if (n == 0)
            throw new ArgumentException("The canvas is too large for a preview sheet.", nameof(items));

        var layout = SpriteSheet.Fit(n, cell.Width, cell.Height);
        if (CommunityCanvas.ListOf(canvases).Count > 1) layout = layout with { Anchor = SheetGrid.BottomCenter };
        await SpriteSheet.WriteAsync(ordered.Take(n).ToList(), layout, destination, null, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Checks a preview file against the Set's canvases: its grid cell must be the largest of them.</summary>
    /// <param name="pngPath">The preview.</param>
    /// <param name="canvases">Every canvas size the Set holds; at least one.</param>
    /// <returns>No problems, or the single <see cref="ShareRules.PreviewBad"/> sentence. Never throws.</returns>
    public static IReadOnlyList<string> Check(string pngPath, IReadOnlyList<CommunityCanvas> canvases)
    {
        try
        {
            using var stream = File.OpenRead(pngPath);
            return Check(stream, canvases);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return [ShareRules.PreviewBad]; }
    }

    internal static IReadOnlyList<string> Check(Stream held, IReadOnlyList<CommunityCanvas> canvases)
    {
        if (canvases is null || canvases.Count == 0 || held.Length > ShareRules.MaxPreviewBytes) return [ShareRules.PreviewBad];
        try
        {
            held.Position = 0;
            // A gallery preview is a PNG with a grid chunk, not an arbitrary image.
            var info = SixLabors.ImageSharp.Formats.Png.PngDecoder.Instance.Identify(new SixLabors.ImageSharp.Formats.DecoderOptions(), held);
            var cell = CommunityCanvas.Largest(canvases);
            var grid = SheetGrid.Of(info.Metadata);
            if (info.Width > ShareRules.MaxPreviewSide || info.Height > ShareRules.MaxPreviewSide ||
                grid is null || grid.CellWidth != cell.Width || grid.CellHeight != cell.Height || !grid.FitsWithin(info.Width, info.Height))
                return [ShareRules.PreviewBad];
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or InvalidImageContentException or UnknownImageFormatException or NotSupportedException)
        { return [ShareRules.PreviewBad]; }
    }
}
