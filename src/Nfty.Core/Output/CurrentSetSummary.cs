namespace Nfty.Core.Output;

/// <summary>Verified extension inventory from current native records. Never inferred from public attributes or a disposable index.</summary>
public sealed class CurrentSetSummary
{
    internal CurrentSetSummary(SetManifest manifest, IReadOnlyList<string> dnas)
    {
        Manifest=manifest with {
            Distribution=Array.AsReadOnly(manifest.Distribution.ToArray()),
            Rarity=Array.AsReadOnly(manifest.Rarity.ToArray()),
            Models=manifest.Models is { Skipped: { } skipped } models ? models with { Skipped=Array.AsReadOnly(skipped.ToArray()) } : manifest.Models,
            Canvases=manifest.Canvases is null ? null : new System.Collections.ObjectModel.ReadOnlyDictionary<string,string>(new Dictionary<string,string>(manifest.Canvases,StringComparer.Ordinal)),
            Lineage=manifest.Lineage is { } lineage ? lineage with { Runs=Array.AsReadOnly(lineage.Runs.ToArray()) } : null
        };
        Dnas=dnas;
    }

    /// <summary>The verified working manifest and recorded model/lineage information.</summary>
    public SetManifest Manifest { get; }
    /// <summary>Native DNAs in logical order when requested, otherwise empty. Duplicates are valid for an unlimited cook.</summary>
    public IReadOnlyList<string> Dnas { get; }
    /// <summary>The first unused logical number following the verified contiguous run.</summary>
    public int NextNumber=>checked(Manifest.Count+1);
}

public static partial class SetReader
{
    /// <summary>Verify an entire current Set and return only its inventory, without retaining a gallery or decoded media.</summary>
    /// <param name="source">Working folder, its set.json, or packed .set.</param>
    /// <param name="includeDnas">Collect issued DNAs in number order. False avoids retaining the list.</param>
    /// <param name="ct">Cancels the walk and removes temporary archive extraction.</param>
    /// <returns>The verified manifest, next number and requested DNA inventory.</returns>
    public static CurrentSetSummary SummarizeCurrent(string source,bool includeDnas=true,CancellationToken ct=default) =>
        SummarizeCurrentAsync(source,includeDnas,ct).GetAwaiter().GetResult();

    /// <inheritdoc cref="SummarizeCurrent"/>
    public static async Task<CurrentSetSummary> SummarizeCurrentAsync(string source,bool includeDnas=true,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        source=FolderOfManifest(Path.GetFullPath(source));
        string? snapshot=null;
        try
        {
            if (File.Exists(source))
            {
                snapshot=Directory.CreateTempSubdirectory("nfty-current-summary-").FullName;
                await ExtractNative(source,snapshot,ct).ConfigureAwait(false);
                source=snapshot;
            }
            SetManifest? manifest=null;
            List<string>? dnas=includeDnas ? [] : null;
            int n=0;
            await foreach(var row in WalkNative(source,null,ct,m=>manifest=m).ConfigureAwait(false))
            {
                NativeItemCodec.Check(row.SetNumber==++n);
                dnas?.Add(row.Dna);
            }
            ct.ThrowIfCancellationRequested();
            NativeItemCodec.Check(manifest is not null && n==manifest.Count);
            return new CurrentSetSummary(manifest!,dnas is null ? Array.Empty<string>() : dnas.AsReadOnly());
        }
        finally { if (snapshot is not null) Directory.Delete(snapshot,true); }
    }
}
