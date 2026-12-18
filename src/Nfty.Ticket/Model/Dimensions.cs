namespace Nfty.Core.Model;

/// <summary>Canvas size in pixels. The CookBook holds the default; a Recipe may state its own.
/// Every asset of one recipe has one size: every variant image in a recipe is validated against
/// that recipe's effective canvas (<c>CookBookCanvas.Of</c>), so recipes of one book may differ
/// but layers of one recipe never do.</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
public record Dimensions(int Width, int Height)
{
    /// <summary>The most pixels a canvas may have, so allocating a raster for one cannot overflow an
    /// <c>int</c> or exhaust memory.</summary>
    public const long MaxPixels = 100_000_000;
}
