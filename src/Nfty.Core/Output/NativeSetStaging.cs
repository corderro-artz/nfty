using System.IO.Compression;
using System.Security.Cryptography;
using Nfty.Core.Formats;
using Nfty.Core.Generation;
using Nfty.Core.Model;
using Nfty.Core.Stats;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;

namespace Nfty.Core.Output;

public static partial class SetWriter
{
    // One working native pipeline for art, rich items, and extension. The legacy ordinary
    // frontend stays gated until its explicit current-format migration.
    internal static void CookNative(LoadedCookBook book, GenerateOptions options, string outDir, string setId,
        BoundGameRates? gameRates = null, IAssetModeler? models = null, IProgress<WriteProgress>? progress = null,
        CancellationToken ct = default) =>
        CookNativeAsync(book,options,outDir,setId,gameRates,models,progress,ct).GetAwaiter().GetResult();

    internal static Task CookNativeAsync(LoadedCookBook book, GenerateOptions options, string outDir, string setId,
        BoundGameRates? gameRates = null, IAssetModeler? models = null, IProgress<WriteProgress>? progress = null,
        CancellationToken ct = default) =>
        StageNative(book,options,outDir,setId,gameRates,models,progress,null,null,ct);

    internal static void ExtendNative(string cookbookPath,string sourceSetDir,string newDestination,GenerateOptions additional,
        BoundGameRates? gameRates=null,IAssetModeler? models=null,IProgress<WriteProgress>? progress=null,CancellationToken ct=default) =>
        ExtendNativeAsync(cookbookPath,sourceSetDir,newDestination,additional,gameRates,models,progress,ct).GetAwaiter().GetResult();

    internal static Task ExtendNativeAsync(string cookbookPath,string sourceSetDir,string newDestination,GenerateOptions additional,
        BoundGameRates? gameRates=null,IAssetModeler? models=null,IProgress<WriteProgress>? progress=null,CancellationToken ct=default) =>
        WithVerifiedParent(sourceSetDir,newDestination,async (original,digest,source,dest) =>
        {
            using var book=await CookBookArchive.ReadForNativeItemsAsync(cookbookPath,ct).ConfigureAwait(false);
            RequireSourceMatch(book, original);
            return await StageNative(book,additional,dest,original.SetId!,gameRates,models,progress,source,(original,digest),ct).ConfigureAwait(false);
        }, ct);

    private static async Task<SetManifest> WithVerifiedParent(string sourceSetDir,string newDestination,
        Func<SetManifest,string,string,string,Task<SetManifest>> extend,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string source=Path.GetFullPath(sourceSetDir);
        string? temp=null;
        try
        {
            source=SetReader.FolderOfManifest(source);
            if(File.Exists(source))
            {
                temp=Directory.CreateTempSubdirectory("nfty-extend-source-").FullName;
                await SetReader.ExtractNative(source,temp,ct).ConfigureAwait(false); source=temp;
            }
            var dest=SetLayout.NewDestination(newDestination,source);
            var header=SetLayout.ManifestPath(source); SetLayout.NoLinks(header);
            if(!File.Exists(header)) throw new InvalidDataException("A working native Set requires set.json. Extend the source Set, then export again.");
            using var file=File.OpenRead(header); // same held bytes for binding, never a replacement file
            NativeItemCodec.Check(file.Length<=NativeSetContract.MaxManifestBytes);
            var original=NativeSetContract.Read(file,header,nativeItems:true);
            if(original.Lineage is null) throw new InvalidDataException("This native Set has no verified run lineage. Re-cook to a new Set before extending.");
            file.Position=0;
            string digest=await NativeItemCodec.Hash(file,ct).ConfigureAwait(false);
            return await extend(original,digest,source,dest).ConfigureAwait(false);
        }
        finally { if(temp is not null) Directory.Delete(temp,true); }
    }

    internal static void PackNative(string sourceSetDir,string newArchive,CancellationToken ct=default) =>
        PackNativeAsync(sourceSetDir,newArchive,ct).GetAwaiter().GetResult();

    internal static async Task PackNativeAsync(string sourceSetDir,string newArchive,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        string source=Path.GetFullPath(sourceSetDir);
        string dest=SetLayout.NewDestination(newArchive,source);
        var files=new SortedDictionary<string,string>(StringComparer.Ordinal);
        var limits=new ArchiveReadLimits();
        void Receipt(string path,string hash)
        {
            NativeItemCodec.Check(files.Count<limits.Entries && files.TryAdd(path,hash));
        }
        await foreach(var _ in SetReader.WalkNative(source,Receipt,ct).ConfigureAwait(false)) { }
        string stage=Path.Combine(Path.GetDirectoryName(dest)!,".nfty-pack-"+Guid.NewGuid().ToString("N"));
        try
        {
            long total=0;
            using (var output=new FileStream(stage,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using (var archive=new ZipArchive(output,ZipArchiveMode.Create))
                foreach(var (relative,hash) in files)
                {
                    ct.ThrowIfCancellationRequested();
                    string path=Path.Combine(source,relative); SetLayout.NoLinks(path);
                    using var input=File.OpenRead(path);
                    long length=input.Length; NativeItemCodec.Check(length<=limits.ExpandedBytes-total); total+=length;
                    var entry=archive.CreateEntry(relative,CompressionLevel.NoCompression);
                    entry.LastWriteTime=new DateTimeOffset(1980,1,1,0,0,0,TimeSpan.Zero); entry.ExternalAttributes=0;
                    using var member=entry.Open();
                    await SetLayout.CopyExactly(input,member,length,ct,hash).ConfigureAwait(false);
                }
            await foreach(var _ in SetReader.StreamNativeAsync(stage,ct).ConfigureAwait(false)) { }
            ct.ThrowIfCancellationRequested(); File.Move(stage,dest);
        }
        finally { if(File.Exists(stage)) File.Delete(stage); }
    }

    private static async Task<SetManifest> StageNative(LoadedCookBook book,GenerateOptions options,string outDir,string setId,
        BoundGameRates? gameRates,IAssetModeler? models,IProgress<WriteProgress>? progress,string? source,
        (SetManifest Manifest,string Hash)? previousSet,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        NativeItemCodec.Check(NativeItemCodec.ValidSetId(setId) && options.Count is > 0 and <= ObservedSelections.MaxItems);
        NativeItemCodec.StrictText(options.Seed);
        string dest=SetLayout.NewDestination(outDir,source);
        SetManifest? old=previousSet?.Manifest;
        int have=old?.Count ?? 0;
        NativeItemCodec.Check((long)have+options.Count<=ObservedSelections.MaxItems && options.MaxRerollsPerAsset>0);
        List<string>? existingDnas=options.EnforceUniqueDna && old is not null ? [] : null;
        var (assets,resolver,calculator)=Generator.PrepareNativeCook(book,options,existingDnas,have+1,ct);
        var run=new NativeRun(have+1,options.Count,options.Seed,options.MaxRerollsPerAsset,calculator.Policy,gameRates?.SnapshotDigest);
        var runs=new List<NativeRun>();
        if (old is not null)
        {
            var orig=old.Lineage!.Runs[0];
            if (orig.Policy!=run.Policy || orig.MaxRerollsPerAsset!=run.MaxRerollsPerAsset || orig.GameRatesDigest!=run.GameRatesDigest)
                throw new InvalidDataException("The source Set's generation policy, reroll budget and game-rate table must match. Re-cook to a new Set to change them.");
            if (old.Models is null ? models is not null : models is null || (old.Models with { Skipped=null })!=(models.Options with { Skipped=null }))
            {
                // Name only admitted engine settings, not arbitrary adapter-supplied text or a local pathname.
                static string Choice(SetModels? m)=> m is null ? "without 3D models" :
                    m.Format is "glb" or "gltf" or "gltf-embedded" && m.Pivot is "center" or "min-corner" or "bottom-center" && float.IsFinite(m.VoxelSize)
                    ? Describe(m) : "unsupported model options";
                throw new InvalidDataException($"The source Set was cooked {Choice(old.Models)}; this run requests {Choice(models?.Options)}. Extend with its recorded model settings.");
            }
            runs.AddRange(old.Lineage.Runs);
        }
        runs.Add(run);
        string parent = Path.GetDirectoryName(dest)!;
        string stage=Path.Combine(parent,".nfty-stage-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string images=Directory.CreateDirectory(Path.Combine(stage,SetLayout.ImagesDir)).FullName;
            string native=Directory.CreateDirectory(Path.Combine(stage,SetLayout.NftyDir)).FullName;
            string spool=Directory.CreateDirectory(Path.Combine(stage,".pending")).FullName;
            if (models is not null) Directory.CreateDirectory(Path.Combine(stage,SetLayout.ModelsDir));
            var counts = new Dictionary<(string Name,string Value),int>();
            var recipes = new SortedDictionary<string,int>(StringComparer.Ordinal);
            var sizes = new SortedDictionary<string,Dimensions>(StringComparer.Ordinal);
            var skips = new List<int>();
            int total=0; long provisionalBytes=0, finalBytes=0, copiedBytes=0;
            // One 32-byte receipt per accepted item, not a copy of any item or media.
            // After grading, replace its provisional receipt with its exact final-byte receipt.
            byte[] receipts=new byte[checked((have+options.Count)*32)];
            void Record(int n,byte[] bytes)=>SHA256.HashData(bytes,receipts.AsSpan((n-1)*32,32));
            void Require(int n,byte[] bytes)
            {
                Span<byte> hash=stackalloc byte[32];
                SHA256.HashData(bytes,hash);
                if(!hash.SequenceEqual(receipts.AsSpan((n-1)*32,32)))
                    throw new InvalidDataException("A staged native item changed after it was written.");
            }
            void Count(NftyMetadata m)
            {
                foreach(var row in m.VisualTraits!) { var key=(row.Trait_type,row.Value); counts[key]=counts.GetValueOrDefault(key)+1; }
                recipes[m.Recipe]=recipes.GetValueOrDefault(m.Recipe)+1;
                NativeItemCodec.Check(!sizes.TryGetValue(m.Recipe,out var size) || size==m.Canvas);
                sizes[m.Recipe]=m.Canvas!;
            }
            static async Task PutNew(string path,byte[] bytes,CancellationToken token)
            {
                SetLayout.NoLinks(Path.GetDirectoryName(path)!);
                using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                await file.WriteAsync(bytes,token).ConfigureAwait(false);
            }
            async Task Spool(NftyMetadata m)
            {
                var bytes=NativeItemCodec.Encode(m);
                provisionalBytes+=bytes.Length; NativeItemCodec.Check(provisionalBytes<=NativeItemCodec.MaxTotal);
                Record(m.SetNumber,bytes);
                await PutNew(Path.Combine(spool,SetLayout.Stem(m.SetNumber)+".json"),bytes,ct).ConfigureAwait(false);
                Count(m);
            }
            if (old is not null)
            {
                var check=SetItemSelection.Bind(book,book.SourceSha256!,options.RecipeId is not null,ct,resolver);
                using var cache=new SetIndex.NativeCache(source!,false);
                string? currentHash=null;
                void Receipt(string path,string hash)
                {
                    if(path==SetLayout.ManifestFile) { NativeItemCodec.Check(hash==previousSet!.Value.Hash); cache.Header(hash); }
                    else if(path.StartsWith("nfty/",StringComparison.Ordinal)) currentHash=hash;
                }
                await foreach(var m in SetReader.WalkNative(source!,Receipt,ct).ConfigureAwait(false))
                {
                    check(m);
                    NativeItemCodec.Check(m.Policy==calculator.Policy && m.DropRates!.Generation==calculator.Generation(m.Recipe,m.Selection!,ct));
                    var rows=gameRates?.For(m.Item!.Key) ?? [];
                    NativeItemCodec.Check(m.DropRates!.Game.SequenceEqual(rows) && m.DropRates.GameUnavailableReason==
                        (rows.Count>0 ? null : m.Item!.Key is null ? "noDefinitionKey" : gameRates is null ? "noGameRateManifest" : "noMatchingGameRate"));
                    cache.Item(m,currentHash!); existingDnas?.Add(m.Dna);
                    total++;
                    if(models is not null && !SetLayout.HasModels(m,old.Models)) skips.Add(m.SetNumber);
                    foreach (var r in m.Resources!)
                    {
                        var src=Path.Combine(source!,r.Path); SetLayout.NoLinks(src);
                        using var input=File.OpenRead(src);
                        copiedBytes=checked(copiedBytes+input.Length); NativeItemCodec.Check(copiedBytes<=NativeItemCodec.MaxTotal);
                        using var file=new FileStream(Path.Combine(stage,r.Path),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
                        await SetLayout.CopyExactly(input,file,input.Length,ct).ConfigureAwait(false);
                        file.Position=0; NativeItemCodec.Check(await NativeItemCodec.Hash(file,ct).ConfigureAwait(false)==r.Sha256);
                    }
                    await Spool(m).ConfigureAwait(false);
                }
                NativeItemCodec.Check(total==have);
                _=cache.Complete(); // Stale or absent is harmless: the validated walk supplied the authoritative rows.
            }
            foreach (var entry in assets)
            {
                using var asset = entry; // generator transfers ownership at yield
                ct.ThrowIfCancellationRequested();
                var draft = asset.Native!;
                int number=++total;
                NativeItemCodec.Check(asset.SetNumber == number);
                string stem=SetLayout.Stem(number);
                string imageRel=$"images/{stem}.png";
                var files=new List<NativeResource>();
                using (var output = new FileStream(Path.Combine(images,stem+".png"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                {
                    await asset.Image.SaveAsync(output,new PngEncoder(),ct).ConfigureAwait(false);
                    output.Position=0; files.Add(new(imageRel,await NativeItemCodec.Hash(output,ct).ConfigureAwait(false)));
                }
                var modelFiles=ModelFor(models,asset);
                if(models is not null && modelFiles is null) skips.Add(number);
                foreach(var model in (modelFiles ?? []).OrderBy(x=>x.FileName,StringComparer.Ordinal))
                {
                    string rel=SetLayout.ModelsDir+"/"+model.FileName;
                    NativeItemCodec.Check(NativeItemCodec.ModelPath(rel,stem));
                    using var output = new FileStream(Path.Combine(stage,rel),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
                    await output.WriteAsync(model.Bytes,ct).ConfigureAwait(false);
                    output.Position=0; files.Add(new(rel,await NativeItemCodec.Hash(output,ct).ConfigureAwait(false)));
                }
                var visual = MetadataTraits.WithType(asset,MetadataTraits.CurrentShape);
                var size = new Dimensions(asset.Image.Width,asset.Image.Height);
                var collection=book.Manifest.Collection;
                var m = new NftyMetadata(number,asset.RecipeId,asset.Dna,options.Seed,[],
                    asset.ColorRolls.Zip(draft.Ticket.Layers,(c,t)=>ToLayerColor(c) with { HueQuantize=t.HueQuantize,SatQuantize=t.SatQuantize }).ToArray(),
                    asset.AbsentLayers.Count==0 ? null : asset.AbsentLayers.Select(a=>a.IngredientName).ToArray())
                {
                    Format=1, SetId=setId, BookDigest=book.SourceSha256, Name=FormattableString.Invariant($"{collection.Name} #{number}"),
                    DisplayPrefix=collection.Name, Description=collection.Description, GeneratorVersion=GeneratorVersion,
                    Canvas=size, Selection=draft.Selection, Item=draft.Item, Policy=draft.Rates.Policy, Resources=files, VisualTraits=visual
                };
                await Spool(m).ConfigureAwait(false);
                progress?.Report(new(number-have,options.Count));
            }
            NativeItemCodec.Check(total==options.Count+have);
            IEnumerable<SelectionObservation> Events()
            {
                for(int n=1;n<=total;n++) {
                    ct.ThrowIfCancellationRequested();
                    var path=Path.Combine(spool,SetLayout.Stem(n)+".json");
                    var bytes=NativeItemCodec.ReadBytes(path,ct).GetAwaiter().GetResult();
                    Require(n,bytes);
                    var m=NativeItemCodec.Decode(bytes,provisional:true);
                    yield return new(m.Recipe,m.Selection!);
                }
            }
            var observed=ObservedSelections.Count(setId,Events(),ct);
            double Pct(int count)=>Math.Round((double)count/total*100,2);
            RarityAttribute Grade(string name,string val)=>new(name,val,Pct(counts[(name,val)]));
            for(int n=1;n<=total;n++)
            {
                ct.ThrowIfCancellationRequested();
                string file=SetLayout.Stem(n)+".json", src=Path.Combine(spool,file);
                var provisional=await NativeItemCodec.ReadBytes(src,ct).ConfigureAwait(false);
                Require(n,provisional);
                var m=NativeItemCodec.Decode(provisional,provisional:true);
                var result=m with { Rarity=m.VisualTraits!.Select(a=>Grade(a.Trait_type,a.Value)).ToArray(),
                    DropRates=n<=have ? m.DropRates! with { Observed=observed.Of(m.Recipe,m.Selection!) } :
                    calculator.Snapshot(m.Recipe,m.Selection!,observed,m.Item!.Key,gameRates,ct) };
                var bytes=NativeItemCodec.Encode(result); finalBytes+=bytes.Length;
                NativeItemCodec.Check(finalBytes<=NativeItemCodec.MaxTotal);
                _=NativeItemCodec.Decode(bytes); // refuse malformed completed records before visibility
                Record(n,bytes);
                await PutNew(Path.Combine(native,file),bytes,ct).ConfigureAwait(false);
                File.Delete(src);
            }
            Directory.Delete(spool);
            var manifest=new SetManifest(book.Manifest.Collection.Name,total,runs[0].Seed,book.SourceSha256,GeneratorVersion,
                recipes.Select(p=>new RecipeCount(p.Key,p.Value,Pct(p.Value))).ToArray(),
                counts.Keys.OrderBy(k=>k.Name,StringComparer.Ordinal).ThenBy(k=>k.Value,StringComparer.Ordinal).Select(k=>Grade(k.Name,k.Value)).ToArray(),
                options.EnforceUniqueDna,models is null ? null : models.Options with { Skipped=skips.Count==0 ? null : skips.ToArray() },
                book.Manifest.Collection.Symbol,MetadataTraits.CurrentShape,Canvases:SetCanvases.Block(sizes)) { ItemFormat=1,SetId=setId,Lineage=new(1,1,runs.AsReadOnly()) };
            string manifestHash=NativeItemCodec.WriteManifest(manifest,SetLayout.ManifestPath(stage),ct);
            // Final gate compares the canonical writer's exact first-written bytes (not just
            // internally consistent claims), and the corresponding actual decoded media.
            await VerifyNativeStage(stage,manifestHash,receipts,ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage,dest); // same-volume, new-only atomic promotion; never replaces another destination
            return manifest;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage,true); }
    }

    internal static async Task VerifyNativeStage(string stage,string manifestHash,byte[] receipts,CancellationToken ct)
    {
        int total=receipts.Length/32, n=0;
        NativeItemCodec.Check(total>0 && receipts.Length%32==0);
        using var cache=new SetIndex.NativeCache(stage,true,total);
        string? currentHash=null;
        void Receipt(string path,string hash)
        {
            if(path==SetLayout.ManifestFile)
            {
                NativeItemCodec.Check(hash==manifestHash);
                cache.Header(hash);
            }
            else if(path.StartsWith("nfty/",StringComparison.Ordinal)) currentHash=hash;
        }
        await foreach(var m in SetReader.WalkNative(stage,Receipt,ct).ConfigureAwait(false))
        {
            if(++n>total || m.SetNumber!=n ||
                currentHash!=Convert.ToHexStringLower(receipts.AsSpan((n-1)*32,32)))
                throw new InvalidDataException("A finalized native item changed after it was written.");
            cache.Item(m,currentHash!);
        }
        NativeItemCodec.Check(n==total);
    }
}
