using CommunityToolkit.Mvvm.ComponentModel;

namespace Nfty.App.ViewModels;

/// <summary>
/// The one scale a grid of asset tiles shares.
/// </summary>
/// <remarks>
/// A CookBook whose recipes state different canvases cooks a Set of mixed sizes. Fitting each
/// asset to its own tile would blow a 32px asset up to the size of a 64px one beside it, and the
/// grid would lie about the collection. So the LARGEST side in the Set fills a tile and every asset
/// draws at <c>pixels × tile / <see cref="MaxSide"/></c>: a half-size asset reads as half size.
/// <see cref="MaxSide"/> is 0 until the browser has read every header; until then a tile fits its
/// own asset, which is exactly the answer for the common, single-size Set.
/// </remarks>
public partial class TileFrame : ObservableObject
{
    /// <summary>The largest width or height of any asset in the Set, in pixels; 0 while unknown.</summary>
    [ObservableProperty] private int _maxSide;

    /// <summary>Whether the Set holds assets of more than one size.</summary>
    [ObservableProperty] private bool _isMixed;

    /// <summary>
    /// One side of an asset drawn in a tile.
    /// </summary>
    /// <param name="side">This side of the asset, in pixels; 0 while unknown.</param>
    /// <param name="otherSide">The asset's other side, in pixels.</param>
    /// <param name="maxSide">The frame's <see cref="MaxSide"/>; 0 while unknown.</param>
    /// <param name="tile">The tile's side, in device-independent pixels.</param>
    /// <returns>The drawn length: the whole tile for an asset whose size is not yet known.</returns>
    public static double Scaled(int side, int otherSide, int maxSide, double tile)
    {
        if (side <= 0) return tile;
        int frame = maxSide > 0 ? maxSide : Math.Max(side, otherSide);
        return Math.Min(tile, side * tile / frame);
    }
}
