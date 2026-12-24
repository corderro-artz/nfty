using Nfty.Core.Generation;

namespace Nfty.Core.Output;

/// <summary>How far a set write has got. <see cref="Fraction"/> suits a progress bar.</summary>
/// <param name="Completed">Assets written so far.</param>
/// <param name="Total">Assets the write will produce.</param>
public readonly record struct WriteProgress(int Completed, int Total)
{
    /// <summary>Completion as 0..1, suitable for a progress bar.</summary>
    public double Fraction => Total <= 0 ? 0 : (double)Completed / Total;
}

/// <summary>Creates and extends current native working Sets from saved authoring archives.
/// Each issued asset has one native record and its declared media. Public representations are
/// projected separately; they are not working inputs.</summary>
public static partial class SetWriter
{
    /// <summary>The engine stamp written into every Set manifest.</summary>
    public const string GeneratorVersion = "nfty/1.0";

    /// <summary>The reserved public trait label for an item's recipe. Ingredient display names must not collide with it.</summary>
    public const string TypeTrait = "Type";

    private static void CheckModelFileName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || Path.GetFileName(name) != name
            || name.Contains('/') || name.Contains('\\') || Path.IsPathRooted(name))
            throw new InvalidOperationException(
                $"A model file name must be a bare file name inside '{SetLayout.ModelsDir}/', "
                + $"but the modeler named '{name}'.");
    }

    private static IReadOnlyList<SetFile>? ModelFor(IAssetModeler? models, GeneratedAsset asset)
    {
        if (models is null) return null;
        string baseName = SetLayout.Stem(asset.SetNumber);
        var files = models.Model(asset, baseName);
        if (files is null) return null;

        var declared = models.FileNames(baseName);
        foreach (var file in files)
        {
            CheckModelFileName(file.FileName);
            if (!declared.Contains(file.FileName, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"The modeler wrote '{file.FileName}' for asset {baseName} without declaring it in FileNames.");
        }
        return files;
    }

    private static string Describe(SetModels m) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{m.Format}, {m.Pivot}, voxel {m.VoxelSize}");

    private static LayerColor ToLayerColor(ColorRoll c) => new(
        Layer: c.LayerId,
        Kind: c.Kind.ToString().ToLowerInvariant(),
        Model: c.Model?.ToString().ToLowerInvariant(),
        H: c.H is double h ? Math.Round(h, 1) : null,
        S: c.S is double s ? Math.Round(s, 3) : null,
        ExactH: c.H,
        ExactS: c.S);
}
