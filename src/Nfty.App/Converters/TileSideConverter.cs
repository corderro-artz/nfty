using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Nfty.App.ViewModels;

namespace Nfty.App.Converters;

/// <summary>
/// One drawn side of an asset in a tile of a fixed size, at the grid's shared scale
/// (<see cref="TileFrame.Scaled"/>).
/// </summary>
public sealed class TileSideConverter : IMultiValueConverter
{
    /// <summary>A grid tile, 120 a side.</summary>
    public static readonly TileSideConverter Tile = new(120);

    /// <summary>The Set browser rail's preview: 66 less its 4px padding and 1px border each side.</summary>
    public static readonly TileSideConverter Rail = new(56);

    private readonly double _tile;

    private TileSideConverter(double tile) => _tile = tile;

    /// <summary>Scales one side.</summary>
    /// <param name="values">This side in pixels, the asset's other side, then the frame's largest side.</param>
    /// <param name="targetType">Unused.</param>
    /// <param name="parameter">Unused.</param>
    /// <param name="culture">Unused.</param>
    /// <returns>The drawn length.</returns>
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        int side = values.Count > 0 && values[0] is int a ? a : 0;
        int other = values.Count > 1 && values[1] is int b ? b : 0;
        int max = values.Count > 2 && values[2] is int c ? c : 0;
        return TileFrame.Scaled(side, other, max, _tile);
    }
}
