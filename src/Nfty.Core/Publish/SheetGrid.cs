using Nfty.Core.Imaging;
using Nfty.Core.Formats;
using System.Globalization;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Png.Chunks;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Publish;

/// <summary>
/// The grid a spritesheet is made of, as a sheet carries it: written into the PNG itself.
/// </summary>
/// <param name="Columns">Cells across.</param>
/// <param name="Rows">Cells down.</param>
/// <param name="CellWidth">One cell's width in pixels.</param>
/// <param name="CellHeight">One cell's height in pixels.</param>
/// <param name="Count">How many cells hold a picture, in reading order; the rest are empty.</param>
/// <param name="Anchor">Where a picture smaller than its cell sits inside it, or null when every
/// picture fills its cell. Only a sheet of mixed-size assets states one (<see cref="BottomCenter"/>):
/// the key is written only then, so a single-size sheet's chunk is byte-identical to one written
/// before the key existed.</param>
/// <remarks>
/// <para><b>The grid travels IN the file</b>, as a <c>tEXt</c> chunk named <c>nfty-grid</c>, so a
/// sheet handed to somebody else (or reopened next week) still knows how to slice itself with
/// nothing recorded beside it. Readers that do not know the chunk ignore it, as the PNG spec
/// requires of any ancillary chunk.</para>
/// <para><b>The text is parsed leniently on keys and strictly on values.</b> Unknown keys are
/// ignored so a later build can add one without making this one refuse the sheet; every number
/// must be a positive invariant integer, and a count past the grid's capacity is malformed.</para>
/// </remarks>
public sealed record SheetGrid(int Columns, int Rows, int CellWidth, int CellHeight, int Count,
    string? Anchor = null)
{
    /// <summary>The PNG text keyword the grid is stored under.</summary>
    public const string ChunkKeyword = "nfty-grid";

    /// <summary>The anchor a mixed-size sheet places its pictures at: centered across the cell, standing
    /// on its bottom edge, the same point a model's <c>bottom-center</c> pivot names.</summary>
    public const string BottomCenter = "bottom-center";

    /// <summary>The grid as chunk text: <c>cols=8;rows=4;cell=64x64;count=29</c>, with
    /// <c>;anchor=bottom-center</c> after it only when <see cref="Anchor"/> is set.</summary>
    /// <returns>The text, invariant, with the keys in this fixed order so the bytes never vary.</returns>
    public string ToChunkText() =>
        string.Create(CultureInfo.InvariantCulture,
            $"cols={Columns};rows={Rows};cell={CellWidth}x{CellHeight};count={Count}")
        + (Anchor is null ? "" : ";anchor=" + Anchor);

    /// <summary>Whether the grid's cells stay inside a picture: its columns and rows of cells fit the width and height, and it holds as many cells as it claims.</summary>
    /// <param name="width">The picture's width.</param>
    /// <param name="height">The picture's height.</param>
    /// <returns>False for a grid that describes more picture than there is (a hostile or damaged chunk), which no reader should slice by.</returns>
    public bool FitsWithin(int width, int height) =>
        Columns > 0 && Rows > 0 && CellWidth > 0 && CellHeight > 0 && Count >= 0
        && (long)Columns * CellWidth <= width && (long)Rows * CellHeight <= height
        && Count <= (long)Columns * Rows;

    /// <summary>Reads chunk text back into a grid.</summary>
    /// <param name="text">The chunk text.</param>
    /// <returns>The grid, or null when anything is missing or malformed.</returns>
    public static SheetGrid? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        int? cols = null, rows = null, count = null, cw = null, ch = null;
        string? anchor = null;
        foreach (string part in text.Split(';'))
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) continue;
            string key = part[..eq], value = part[(eq + 1)..];
            switch (key)
            {
                case "cols": cols = PositiveInt(value); if (cols is null) return null; break;
                case "rows": rows = PositiveInt(value); if (rows is null) return null; break;
                case "count": count = PositiveInt(value); if (count is null) return null; break;
                case "cell":
                    string[] wh = value.Split('x');
                    if (wh.Length != 2) return null;
                    cw = PositiveInt(wh[0]);
                    ch = PositiveInt(wh[1]);
                    if (cw is null || ch is null) return null;
                    break;
                // Kept verbatim: an anchor this build does not know still leaves every cell
                // addressable, so it is no reason to refuse the grid.
                case "anchor":
                    if (value.Length == 0) return null;
                    anchor = value;
                    break;
            }
        }

        if (cols is null || rows is null || count is null || cw is null || ch is null) return null;
        if ((long)count.Value > (long)cols.Value * rows.Value) return null;
        return new SheetGrid(cols.Value, rows.Value, cw.Value, ch.Value, count.Value, anchor);
    }

    private static int? PositiveInt(string s) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : null;

    /// <summary>Reads the grid from metadata already in hand (a picture loaded with its text chunks kept), so a
    /// caller that decodes the picture anyway opens the file once.</summary>
    /// <param name="metadata">The picture's metadata.</param>
    /// <returns>The grid, or null when there is no <c>nfty-grid</c> entry or it is malformed.</returns>
    public static SheetGrid? Of(SixLabors.ImageSharp.Metadata.ImageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var entry = metadata.GetPngMetadata().TextData.FirstOrDefault(t => t.Keyword == ChunkKeyword);
        return entry.Keyword is null ? null : Parse(entry.Value);
    }

    /// <summary>Reads the grid a PNG carries, without decoding its pixels.</summary>
    /// <exception cref="ArgumentException"><paramref name="pngPath"/> is null or whitespace.</exception>
    /// <param name="pngPath">The sheet.</param>
    /// <returns>The grid, or null when the file has no <c>nfty-grid</c> entry, it is malformed, or the file is not an image.</returns>
    public static SheetGrid? Read(string pngPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pngPath);
        try
        {
            return Of(ImageFormats.Identify(pngPath, keepMetadata: true).Metadata);
        }
        catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Finds a grid in a picture that does not say: equal cells separated by transparent gutters.
    /// </summary>
    /// <param name="image">The picture.</param>
    /// <returns>The grid, or null when the picture is empty or is one picture (a 1 x 1 grid).</returns>
    /// <remarks>
    /// Per axis, the SMALLEST divisor of the side such that no run of content (a maximal span of
    /// columns, or rows, holding any pixel with alpha above zero) crosses a multiple of it. Smallest,
    /// not largest: the largest divisor is always the whole side, which always "works" and says
    /// nothing. Equal cells hold by construction. <c>Count</c> runs to the last cell holding content
    /// in reading order, so a short last row is counted as it was drawn.
    /// </remarks>
    public static SheetGrid? Detect(Image<Rgba32> image)
    {
        ArgumentNullException.ThrowIfNull(image);

        int w = image.Width, h = image.Height;
        var colHas = new bool[w];
        var rowHas = new bool[h];
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    if (row[x].A == 0) continue;
                    colHas[x] = true;
                    rowHas[y] = true;
                }
            }
        });

        if (!rowHas.Contains(true)) return null;

        int cw = SmallestClearDivisor(colHas);
        int ch = SmallestClearDivisor(rowHas);
        int cols = w / cw, rows = h / ch;
        if (cols == 1 && rows == 1) return null;

        int last = -1;
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < h; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < w; x++)
                {
                    if (row[x].A == 0) continue;
                    int index = y / ch * cols + x / cw;
                    if (index > last) last = index;
                }
            }
        });

        return new SheetGrid(cols, rows, cw, ch, last + 1);
    }

    private static int SmallestClearDivisor(bool[] has)
    {
        int side = has.Length;
        for (int c = 1; c < side; c++)
        {
            if (side % c != 0) continue;

            bool clear = true;
            for (int i = 0; i < side && clear; i++)
            {
                // A run crosses a multiple of c exactly when two adjacent content positions
                // sit on either side of one.
                if (i % c == 0 && i > 0 && has[i] && has[i - 1]) clear = false;
            }

            if (clear) return c;
        }

        return side;
    }

    /// <summary>Why a grid does not tile a picture exactly, or null when it does.</summary>
    /// <param name="grid">The grid.</param>
    /// <param name="width">The picture's width.</param>
    /// <param name="height">The picture's height.</param>
    /// <returns>A sentence naming both numbers, or null.</returns>
    /// <remarks>Returns a problem rather than throwing, like <c>Validator</c>: a dialog binds this
    /// while someone is still typing a column count.</remarks>
    public static string? ProblemWith(SheetGrid grid, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(grid);
        var inv = CultureInfo.InvariantCulture;

        if (grid.Columns <= 0 || grid.Rows <= 0 || grid.CellWidth <= 0 || grid.CellHeight <= 0)
            return "A grid needs at least one column and one row of cells with a size.";
        if (width % grid.Columns != 0)
            return string.Create(inv, $"{width} px does not divide into {grid.Columns} columns");
        if (height % grid.Rows != 0)
            return string.Create(inv, $"{height} px does not divide into {grid.Rows} rows");
        if (width / grid.Columns != grid.CellWidth || height / grid.Rows != grid.CellHeight)
            return string.Create(inv, $"{grid.Columns} x {grid.Rows} cells of {grid.CellWidth} x {grid.CellHeight} px do not fill {width} x {height} px");
        return null;
    }

    /// <summary>A grid from a column and row count, every cell filled.</summary>
    /// <param name="columns">Cells across.</param>
    /// <param name="rows">Cells down.</param>
    /// <param name="width">The picture's width.</param>
    /// <param name="height">The picture's height.</param>
    /// <returns>The grid, with <c>Count</c> = columns x rows.</returns>
    /// <exception cref="ArgumentException">The grid does not divide the picture; the message says how.</exception>
    public static SheetGrid FromColumnsRows(int columns, int rows, int width, int height) =>
        TryFromColumnsRows(columns, rows, width, height, out var grid) is { } problem
            ? throw new ArgumentException(problem)
            : grid!;

    /// <summary>The same as <see cref="FromColumnsRows"/>, reporting a problem instead of throwing.</summary>
    /// <param name="columns">Cells across.</param>
    /// <param name="rows">Cells down.</param>
    /// <param name="width">The picture's width.</param>
    /// <param name="height">The picture's height.</param>
    /// <param name="grid">The grid, or null when there is a problem.</param>
    /// <returns>A sentence naming the numbers typed and the size they fail to divide, or null.</returns>
    /// <remarks>For a screen bound while someone is still typing; <see cref="FromColumnsRows"/> is this
    /// rule, thrown.</remarks>
    public static string? TryFromColumnsRows(int columns, int rows, int width, int height, out SheetGrid? grid)
    {
        grid = null;
        if (columns <= 0 || rows <= 0) return "A grid needs at least one column and one row.";
        if (width % columns != 0)
            return string.Create(CultureInfo.InvariantCulture, $"{width} px does not divide into {columns} columns");
        if (height % rows != 0)
            return string.Create(CultureInfo.InvariantCulture, $"{height} px does not divide into {rows} rows");
        grid = new SheetGrid(columns, rows, width / columns, height / rows, columns * rows);
        return null;
    }

    /// <summary>A grid from a cell size, every cell filled.</summary>
    /// <param name="cellWidth">One cell's width.</param>
    /// <param name="cellHeight">One cell's height.</param>
    /// <param name="width">The picture's width.</param>
    /// <param name="height">The picture's height.</param>
    /// <returns>The grid, with <c>Count</c> = columns x rows.</returns>
    /// <exception cref="ArgumentException">The cell size does not divide the picture; the message says how.</exception>
    public static SheetGrid FromCellSize(int cellWidth, int cellHeight, int width, int height) =>
        TryFromCellSize(cellWidth, cellHeight, width, height, out var grid) is { } problem
            ? throw new ArgumentException(problem)
            : grid!;

    /// <summary>The same as <see cref="FromCellSize"/>, reporting a problem instead of throwing.</summary>
    /// <param name="cellWidth">One cell's width.</param>
    /// <param name="cellHeight">One cell's height.</param>
    /// <param name="width">The picture's width.</param>
    /// <param name="height">The picture's height.</param>
    /// <param name="grid">The grid, or null when there is a problem.</param>
    /// <returns>A sentence naming the cell size typed and the picture size it fails to divide, or null.</returns>
    public static string? TryFromCellSize(int cellWidth, int cellHeight, int width, int height, out SheetGrid? grid)
    {
        grid = null;
        if (cellWidth <= 0 || cellHeight <= 0) return "A cell needs a width and a height.";
        if (width % cellWidth != 0)
            return string.Create(CultureInfo.InvariantCulture, $"{width} px does not divide into cells {cellWidth} px wide");
        if (height % cellHeight != 0)
            return string.Create(CultureInfo.InvariantCulture, $"{height} px does not divide into cells {cellHeight} px tall");
        int cols = width / cellWidth, rows = height / cellHeight;
        grid = new SheetGrid(cols, rows, cellWidth, cellHeight, cols * rows);
        return null;
    }

    /// <summary>Writes a grid into an existing PNG, keeping every pixel exactly.</summary>
    /// <param name="pngPath">The sheet to rewrite.</param>
    /// <param name="grid">The grid to record.</param>
    /// <returns>How many bytes the file grew by; negative when it shrank.</returns>
    /// <remarks>
    /// Loads WITHOUT naming a pixel type, so a 16-bit or palette sheet is re-encoded at its own depth
    /// instead of being rounded to 8-bit. Saves beside the file and moves over it, so a failure
    /// leaves the original untouched; the temp is removed either way. I/O errors propagate: the
    /// caller decides whether "could not write" means "keep the grid for the session".
    /// <para><b>An anchor already recorded survives a rewrite at the same cell size.</b> The grid
    /// builders (<see cref="Detect"/>, <see cref="TryFromColumnsRows"/>, <see cref="TryFromCellSize"/>)
    /// see pixels, not how a mixed-size Set was packed, so a grid they make carries none; the file's
    /// own <c>anchor=</c> still describes those cells, and dropping it would lose the one fact that
    /// says where each smaller asset sits. A grid that states an anchor, or changes the cell size,
    /// is written as given.</para>
    /// </remarks>
    public static long WriteInto(string pngPath, SheetGrid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        if (grid.Anchor is null && Read(pngPath) is { Anchor: { } kept } old
            && old.CellWidth == grid.CellWidth && old.CellHeight == grid.CellHeight)
            grid = grid with { Anchor = kept };
        return Rewrite(pngPath, grid);
    }

    /// <summary>Takes the grid out of a PNG, keeping every pixel exactly: the file becomes one
    /// picture again.</summary>
    /// <exception cref="ArgumentException"><paramref name="pngPath"/> is null or whitespace.</exception>
    /// <param name="pngPath">The sheet to rewrite.</param>
    /// <returns>How many bytes the file changed by (negative when it shrank); 0, with nothing
    /// written, when the file carries no grid.</returns>
    /// <remarks>Same temp-beside-then-replace write as <see cref="WriteInto"/>.</remarks>
    public static long RemoveFrom(string pngPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pngPath);
        return Read(pngPath) is null ? 0 : Rewrite(pngPath, null);
    }

    private static long Rewrite(string pngPath, SheetGrid? grid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pngPath);

        long before = new FileInfo(pngPath).Length;
        AtomicFile.Replace(pngPath, tmp =>
        {
            using var image = ImageFormats.LoadAny(pngPath, keepMetadata: true);
            var text = image.Metadata.GetPngMetadata().TextData;
            for (int i = text.Count - 1; i >= 0; i--)
                if (text[i].Keyword == ChunkKeyword) text.RemoveAt(i);
            if (grid is not null) text.Add(new PngTextData(ChunkKeyword, grid.ToChunkText(), "", ""));
            image.Save(tmp, new PngEncoder());
        });
        return new FileInfo(pngPath).Length - before;
    }
}
