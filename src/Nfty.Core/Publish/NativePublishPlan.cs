using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Output;
using Nfty.Core.Publish.Ipfs;
using Nfty.Core.Publish.Profiles;
using Nfty.Core.Stats;

namespace Nfty.Core.Publish;

/// <summary>Explicit scope of a local export from a verified working item or Set.</summary>
public enum NativePackage
{
    /// <summary>Public marketplace metadata and admitted media.</summary>
    Marketplace,
    /// <summary>Public display metadata and admitted media, without working records.</summary>
    PublicAssetPack,
    /// <summary>Trusted, editable native records with all referenced media.</summary>
    AssetPack,
    /// <summary>Trusted editable Set plus the explicitly supplied, matching source book.</summary>
    FullProject,
    /// <summary>Public display records in a view-only seal.</summary>
    SealedCritique,
    /// <summary>One native item with its verified resources.</summary>
    Standalone,
    /// <summary>Private server definitions, rates and item-to-media links.</summary>
    GamePack,
    /// <summary>Only approved display PNGs.</summary>
    ImagesOnly,
    /// <summary>Only verified display models and their required buffers.</summary>
    ModelsOnly,
    /// <summary>Only a stitched sprite sheet.</summary>
    SpriteSheet,
    /// <summary>Approved visual assets: PNGs and any verified models, without metadata.</summary>
    ArtOnly
}

/// <summary>Options frozen into a reviewed export. No option authorizes a network operation.</summary>
/// <param name="Package">The intended recipient and contents.</param>
/// <param name="Profile">Positive public projection and filename settings.</param>
/// <param name="Destination">Unused local destination; its absolute path is part of the disclosure.</param>
public sealed record NativePublishRequest(NativePackage Package, PublicProfile Profile, string Destination)
{
    /// <summary>Write an archive rather than a directory. Seals are always archives.</summary>
    public bool Packed { get; init; }
    /// <summary>Include admitted model resources where supported.</summary>
    public bool IncludeModels { get; init; } = true;
    /// <summary>Include the approved public collection record, when applicable.</summary>
    public bool IncludeCollection { get; init; } = true;
    /// <summary>Explicit matching source path for a trusted full project only.</summary>
    public string? CookBookPath { get; init; }
    /// <summary>Optional one-based logical item selection.</summary>
    public int? LogicalNumber { get; init; }
    /// <summary>Replacement game-rate table, only for a private game pack.</summary>
    public BoundGameRates? RevisedRates { get; init; }
    /// <summary>Stamp logical numbers on derivative public PNGs, never on model textures.</summary>
    public bool NumberWatermark { get; init; }
    /// <summary>Stamp location, used only when numbering is requested.</summary>
    public Imaging.StampCorner WatermarkCorner { get; init; } = Imaging.StampCorner.BottomRight;
    /// <summary>Add the reviewed sheet to a local image-bearing public package.</summary>
    public bool SpriteSheet { get; init; }
    /// <summary>Optional positive sheet column count.</summary>
    public int? SpriteSheetColumns { get; init; }
    /// <summary>Optional positive sheet row count.</summary>
    public int? SpriteSheetRows { get; init; }
    /// <summary>Optional public, cleartext note on a sealed critique. Not a secret.</summary>
    public string? SealNote { get; init; }
    internal bool VisualOnly => Package is NativePackage.ImagesOnly or NativePackage.ModelsOnly or NativePackage.SpriteSheet or NativePackage.ArtOnly;
    /// <summary>Optional public collection website.</summary>
    public string? CollectionExternalLink { get; init; }
    /// <summary>Optional royalty percentage on the public collection record.</summary>
    public double? RoyaltyPercent { get; init; }
    /// <summary>Optional royalty recipient on the public collection record.</summary>
    public string? FeeRecipient { get; init; }
    /// <summary>Optional logical number of the collection cover image.</summary>
    public int? CollectionImageNumber { get; init; }
    internal bool Public => VisualOnly || Package is NativePackage.Marketplace or NativePackage.PublicAssetPack or NativePackage.SealedCritique;
}
/// <summary>One reviewed payload member, after all requested transformations.</summary>
/// <param name="Name">Relative package member.</param>
/// <param name="Length">Exact byte length.</param>
/// <param name="Sha256">Lowercase SHA-256 of the approved bytes.</param>
public sealed record NativeDisclosureEntry(string Name, long Length, string Sha256);
/// <summary>Opaque approval tied to exactly one held plan and its reviewed digest.</summary>
public sealed class NativeDisclosureApproval
{
    internal NativeDisclosureApproval(NativePublishPlan owner,string digest) { Owner=owner;Digest=digest; }
    internal NativePublishPlan Owner { get; }
    internal string Digest { get; }
}
/// <summary>An immutable receipt for the actual held bytes, options and selected destination.</summary>
public sealed class NativePublishPlan
{
    private readonly SortedDictionary<string,byte[]> files;
    /// <summary>Exact normalized options, including the absolute destination and any cleartext seal note.</summary>
    public NativePublishRequest Request { get; }
    internal IPinningService? Service { get; }
    /// <summary>Collection name disclosed by the operation.</summary>
    public string Collection { get; }
    /// <summary>Number of selected items.</summary>
    public int Count { get; }
    /// <summary>Audience and content of the export.</summary>
    public string Summary => Request.VisualOnly ? "Visual assets only; not a reimportable item or game definition." :
        Request.Package switch {
            NativePackage.GamePack=>"Private server package: gameplay definitions, rates and item-to-media links.",
            NativePackage.AssetPack=>"Trusted native package with private selection, game metadata and rates.",
            NativePackage.FullProject=>"Trusted complete project including the explicitly selected source book.",
            NativePackage.SealedCritique=>"View-only sealed public display package; source and native records excluded." +
                (Request.SealNote is null ? "" : " The explicitly selected note is readable before unlocking: " + Request.SealNote),
            NativePackage.Standalone=>"Private standalone native record and its verified media.",
            _=>"Public display only: approved text, typed traits and admitted media. No native/source files." };
    /// <summary>Policy for stale sibling data, attachments and source disclosure.</summary>
    public string RecoveryPolicy => "Stale public token siblings and previously attached books are never opened or copied from a native input archive. FullProject requires an explicitly selected, matching original book.";
    /// <summary>Digest of the complete disclosure. Review before approving.</summary>
    public string DisclosureDigest { get; }
    /// <summary>Sorted inventory of all held payload bytes.</summary>
    public IReadOnlyList<NativeDisclosureEntry> Entries { get; }
    /// <summary>Ordered numeric-trait display conversions disclosed for review.</summary>
    public IReadOnlyList<PublicTraitConversion> Conversions { get; }
    /// <summary>Actual approved sprite-sheet grid, including mixed-canvas placement; null without a sheet.</summary>
    public SpriteSheetLayout? SpriteSheet { get; }
    /// <summary>Fixed, nonblocking workflow advice derived from the actual planned public assets. No source values are quoted.</summary>
    public IReadOnlyList<string> PublicationNotices { get; }
    internal NativePublishPlan(NativePublishRequest request, SortedDictionary<string,byte[]> owned, string collection,
        int count, IPinningService? service, List<PublicTraitConversion> conversions, SpriteSheetLayout? sheet=null)
    {
        SpriteSheet=sheet; Request=request; files=owned; Collection=collection; Count=count; Service=service;
        Conversions=conversions.AsReadOnly();
        Entries=Array.AsReadOnly(files.Select(p=>new NativeDisclosureEntry(p.Key,p.Value.LongLength,Hash(p.Value))).ToArray());
        var notices=new List<string>();
        if(request.Package is NativePackage.Marketplace or NativePackage.PublicAssetPack)
        {
            if(service is null && !request.Profile.ForRelease)
            {
                if(request.Profile.ImageBaseUri is null)
                    notices.Add("Local preview: image links are relative. Upload images/ first, then set the image base URI and review a release plan.");
                if(request.Profile.AllowsExtensions && request.Profile.ModelBaseUri is null &&
                    Entries.Any(e=>e.Name.StartsWith("models/",StringComparison.Ordinal)))
                    notices.Add("Local preview: model links are relative. Upload models/ first, then set the model base URI and review a release plan.");
            }
            if(request.Package==NativePackage.Marketplace && request.Profile.Target!=PublicTarget.Erc1155 && request.Profile.Files.IsPadded)
                notices.Add("Padded token names are selected. Check the contract's token URI pattern before publishing; choose token-ID naming if it expects decimal IDs.");
        }
        PublicationNotices=notices.AsReadOnly();
        // Frozen sets do not guarantee enumeration order across CLI processes.
        var receipt=new { request.Package, profile=request.Profile with { IncludeTraits=null },
            includeTraits=request.Profile.IncludeTraits?.Order(StringComparer.Ordinal).ToArray(),
            request.Destination, request.Packed, request.IncludeModels,
            request.NumberWatermark,request.WatermarkCorner,request.SpriteSheet,request.SpriteSheetColumns,request.SpriteSheetRows,request.SealNote,
            revisedRates=request.RevisedRates?.SnapshotDigest,request.IncludeCollection, request.LogicalNumber, request.CookBookPath,request.CollectionImageNumber,request.CollectionExternalLink,request.RoyaltyPercent,request.FeeRecipient,provider=service?.Provider,
            // CLI review and execution build separate clients. Bind the selected RPC
            // destination without exposing it or including a provider credential in the plan.
            rpc=service is KuboPinning kubo ? Hash(System.Text.Encoding.UTF8.GetBytes(kubo.Api)) : null,
            substitutions=service is null ? null : "replace verified image/model directory placeholders with acquired IPFS CIDs, metadata last",
            collection,count,recoveryPolicy=RecoveryPolicy,entries=Entries,conversions=Conversions };
        var baseDigest=Hash(JsonSerializer.SerializeToUtf8Bytes(receipt,Json.Options));
        DisclosureDigest=SpriteSheet is null ? baseDigest : Hash(JsonSerializer.SerializeToUtf8Bytes(new{baseDigest,spriteSheetLayout=SpriteSheet},Json.Options));
    }
    internal static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    internal byte[] ReadEntry(string name)=>(byte[])files[name].Clone();
    /// <summary>Approve only a digest already reviewed for this local plan.</summary>
    /// <param name="reviewedDigest">The exact receipt digest independently selected by the caller.</param>
    /// <returns>Approval for this plan only.</returns>
    public NativeDisclosureApproval Approve(string reviewedDigest)=>reviewedDigest==DisclosureDigest
        ? new(this,reviewedDigest) : throw new InvalidDataException("Reviewed disclosure does not match the current bytes or destination.");
    internal void Require(NativeDisclosureApproval a)
    {
        if(a is null || !ReferenceEquals(a.Owner,this) || a.Digest!=DisclosureDigest)
            throw new InvalidDataException("A separate approval of this exact disclosure is required.");
    }
    internal ExportResult Result()=>new(Request.Destination,new(Entries.Select(e=>new ExportEntry("",e.Name,e.Length)).ToArray(),
        Collection,Count,Path.GetFileName(Request.Destination)));
}

public static partial class SetExporter
{
    /// <summary>Read verified current input and hold the exact local output; does not write the destination or upload.</summary>
    /// <param name="source">Working Set folder, manifest, packed Set or standalone native record.</param>
    /// <param name="request">Explicit recipient, options and unused destination.</param>
    /// <param name="ct">Cancellation signal.</param>
    /// <param name="progress">Optional progress for actual projected items and the finished disclosure.</param>
    /// <returns>Receipt and inventory for review before committing.</returns>
    public static Task<NativePublishPlan> PlanCurrentAsync(string source,NativePublishRequest request,CancellationToken ct=default,
        IProgress<ExportProgress>? progress=null) => Task.Run(()=>NativePublication.Plan(source,request,null,ct,progress),ct);
    /// <summary>Write only the held and approved local bytes. Never substitute a destination or re-read the source.</summary>
    /// <param name="plan">Plan from the local planning operation.</param>
    /// <param name="approval">Independent approval of this same plan's receipt.</param>
    /// <param name="passphrase">Required only to seal the approved public payload; not part of the receipt.</param>
    /// <param name="ct">Cancellation signal.</param>
    /// <param name="progress">Optional progress for actual staged members and the verified final move.</param>
    /// <returns>The committed local destination.</returns>
    public static Task<string> CommitCurrentAsync(NativePublishPlan plan,NativeDisclosureApproval approval,
        string? passphrase=null,CancellationToken ct=default,IProgress<ExportProgress>? progress=null) =>
        Task.Run(()=>WriteNativeAsync(plan,approval,passphrase,ct,progress),ct);

    internal static Task<NativePublishPlan> PlanNativeAsync(string source,NativePublishRequest request,CancellationToken ct=default)
        => NativePublication.Plan(source,request,null,ct);
    internal static Task<string> WriteNativeAsync(NativePublishPlan plan,NativeDisclosureApproval approval,
        string? passphrase=null,CancellationToken ct=default,IProgress<ExportProgress>? progress=null)
    {
        plan.Require(approval);
        if(plan.Service is not null) throw new InvalidOperationException("Use the approved IPFS destination.");
        return NativePublication.Commit(plan,passphrase,ct,progress);
    }
}

internal static partial class NativePublication
{
    internal const long Budget=256L*1024*1024;
    internal const int FileLimit=64*1024*1024;
    internal const int CountLimit=16384;
    internal static void Check(bool b,string why="Invalid native publication input or unexpected package entry.")
    { if(!b) throw new InvalidDataException(why); }
    internal static void Local(string path)
    {
        for(string? p=NativeLocalPath.Canonicalize(path); p is not null; p=Path.GetDirectoryName(p))
        {
            try { Check((File.GetAttributes(p)&FileAttributes.ReparsePoint)==0,"Linked publication paths are not allowed."); }
            catch(FileNotFoundException){} catch(DirectoryNotFoundException){}
        }
    }
    internal static void Destination(string p)
    {
        Local(p); Check(!File.Exists(p)&&!Directory.Exists(p),"Choose an unused destination; existing output was not changed.");
        Check(Directory.Exists(Path.GetDirectoryName(p)),"The destination parent must exist.");
    }
    internal static byte[] Read(string path,int limit=FileLimit)
    {
        Local(path);
        using var f=File.OpenRead(path);
        Check(f.Length is >0 && f.Length<=limit,"File exceeds publication limits.");
        var b=new byte[(int)f.Length]; f.ReadExactly(b); Check(f.ReadByte()==-1);return b;
    }
    private static bool DeviceName(string part)
    {
        var s=part.Split('.')[0].ToUpperInvariant();
        return s is "CON" or "PRN" or "AUX" or "NUL" ||
            (s.Length==4 && s[3] is >= '1' and <= '9' && s[..3] is "COM" or "LPT");
    }
    internal static void Name(string key)
    {
        Check(ArchiveInputBudget.IsRelativeName(key) && !key.EndsWith('/') &&
            key.Split('/').All(s=>s.Length<160 && !DeviceName(s) && !s.EndsWith('.') && !s.EndsWith(' ') && s.All(c=>
                char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_')),"Unsafe or ambiguous package entry.");
    }
    internal static async Task<NativePublishPlan> Plan(string source,NativePublishRequest req,IPinningService? service,CancellationToken ct,IProgress<ExportProgress>? progress=null)
    {
        ct.ThrowIfCancellationRequested();
        Check(Enum.IsDefined(req.Package) && req.Profile is not null && !string.IsNullOrWhiteSpace(req.Destination));
        req=req with {Destination=Path.GetFullPath(req.Destination)};
        Destination(req.Destination);
        Check((req.Package==NativePackage.FullProject)==(req.CookBookPath is not null),"Only an explicitly disclosed FullProject may include the original book.");
        Check(req.CollectionExternalLink is null || (MarketplaceRules.WebUrlProblem(req.CollectionExternalLink,"Collection link") is null && PublicProfile.SafeAbsolute(req.CollectionExternalLink)));
        Check(MarketplaceRules.RoyaltyProblem(req.RoyaltyPercent) is null && MarketplaceRules.FeeRecipientProblem(req.FeeRecipient) is null);
        Check(req.RoyaltyPercent is not >0 || !string.IsNullOrWhiteSpace(req.FeeRecipient),"A positive collection royalty requires a valid fee recipient.");
        if (!req.IncludeCollection || !req.Public || req.VisualOnly)
            Check(req.CollectionImageNumber is null && req.CollectionExternalLink is null && req.RoyaltyPercent is null && req.FeeRecipient is null);
        Check(req.Public || req.IncludeModels,"Trusted native records must retain all their referenced resources.");
        Check(service is null || req.Package==NativePackage.Marketplace,"Only public marketplace packages can be pinned.");
        Check(req.RevisedRates is null || req.Package==NativePackage.GamePack,
            "Revised game rates require a new private game pack.");
        bool sheet=req.SpriteSheet || req.Package==NativePackage.SpriteSheet;
        Check(req.SpriteSheetColumns is null or >0 && req.SpriteSheetRows is null or >0 &&
            (sheet || req.SpriteSheetColumns is null && req.SpriteSheetRows is null),"Choose positive grid dimensions only for a requested sheet.");
        Check(!sheet || service is null && req.Public && req.Package is not (NativePackage.SealedCritique or NativePackage.ModelsOnly),
            "Sheets require a local image-bearing public export; seals and pinning do not admit sheet members.");
        Check(Enum.IsDefined(req.WatermarkCorner) && (req.NumberWatermark || req.WatermarkCorner==Imaging.StampCorner.BottomRight));
        Check(!req.NumberWatermark || service is null && req.Public && req.Package!=NativePackage.ModelsOnly,
            "Number stamps require a reviewed local export containing derivative public images.");
        Check(req.Package!=NativePackage.ArtOnly || req.IncludeModels,"Art-only includes available models; use ImagesOnly to omit them.");
        Check(req.SealNote is null || req.Package==NativePackage.SealedCritique && PublicTokenLint.TextBytes(req.SealNote)<=4096,
            "A cleartext note of up to 4096 UTF-8 bytes is permitted only on a sealed critique.");
        req=req with { SealNote=string.IsNullOrWhiteSpace(req.SealNote)?null:req.SealNote.Trim(),
            CookBookPath=req.CookBookPath is {} book?Path.GetFullPath(book):null };
        source=Path.GetFullPath(source); Local(source);
        Check(!source.EndsWith(".tin",StringComparison.OrdinalIgnoreCase),"View-only seals cannot be re-exported.");
        bool manifestPath=string.Equals(Path.GetFileName(source),SetLayout.ManifestFile,
            OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
        bool single=File.Exists(source) && source.EndsWith(".json",StringComparison.OrdinalIgnoreCase) && !manifestPath;
        using var scratch=new NativeScratch();
        string root=Directory.Exists(source)?source:Path.GetDirectoryName(source)!;
        if(single && Path.GetFileName(root)=="nfty") root=Path.GetDirectoryName(root)!;
        bool archive=!single&&!Directory.Exists(source)&&!manifestPath;
        Check(archive || !Below(req.Destination,root),"Destination cannot be inside the working source.");
        SetManifest? manifest=null;
        IReadOnlyList<NftyMetadata> all;
        if(single)
        {
            Check(req.Public || req.Package==NativePackage.Standalone,"This preset requires a complete working Set.");
            all=[SetReader.ReadNativeItem(source)];
        }
        else
        {
            var frozen=scratch.Child("source");
            if(archive) FreezeZip(source,frozen,ct); else {Check(File.Exists(Path.Combine(root,"set.json")),"A working native Set requires set.json.");FreezeFolder(root,frozen,ct);}
            Check(File.Exists(Path.Combine(frozen,"set.json")),"A working native Set requires set.json.");
            root=frozen; manifest=NativeSetContract.Read(Path.Combine(root,"set.json"),nativeItems:true);
            all=await SetReader.ReadNativeAsync(root,ct).ConfigureAwait(false);
            var allowed=all.SelectMany(m=>m.Resources!.Select(r=>r.Path).Append("nfty/"+SetLayout.Stem(m.SetNumber)+".json"))
                .Append("set.json").ToHashSet(StringComparer.Ordinal);
            Check(allowed.SetEquals(Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)
                .Select(p=>Path.GetRelativePath(root,p).Replace(Path.DirectorySeparatorChar,'/'))),"Native archive contains undeclared resources.");
        }
        var rows=all.Where(m=>req.LogicalNumber is null||m.SetNumber==req.LogicalNumber).ToArray();
        Check(rows.Length>0 && (req.Package!=NativePackage.Standalone || rows.Length==1));
        Check(req.LogicalNumber is null || req.Public||req.Package is NativePackage.Standalone or NativePackage.GamePack);
        if (req.RevisedRates is { } revised)
        {
            // A book can describe definitions the generator never rolled. Without that
            // exact book the validated Set is the entire scope a new table can address.
            if (revised.BookDigest is { } digest)
                Check(digest == manifest!.CookbookSha256, "Game rates were bound to a different CookBook.");
            else
            {
                var available = all.Select(m => m.Item!.Key).ToHashSet();
                Check(revised.Targets.All(available.Contains), "Game rate target is absent from this Set.");
            }
        }
        var files=new SortedDictionary<string,byte[]>(StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total=0;
        var conversions=new List<PublicTraitConversion>();
        SpriteSheetLayout? reviewedGrid=null;
        int projected=0;
        void Projected(){progress?.Report(new(++projected,rows.Length+1,"Projecting items"));ct.ThrowIfCancellationRequested();}
        void Add(string key,byte[] bytes)
        {
            Name(key);Check(bytes.Length is >0 and <= FileLimit && seen.Add(key)&&seen.Count<=CountLimit&&(total+=bytes.Length)<=Budget);files.Add(key,bytes);
        }
        foreach(var m in rows)
        {
            ct.ThrowIfCancellationRequested();
            var resources=new Dictionary<string,byte[]>(StringComparer.Ordinal);long mediaBytes=0;
            foreach(var r in m.Resources!)
            {
                Name(r.Path); var data=Read(Path.Combine(root,r.Path)); Check(NativePublishPlan.Hash(data)==r.Sha256,"Media content does not match the native record.");
                Check((mediaBytes+=data.Length)<=Budget);resources.Add(r.Path,data);
            }
            string stem=SetLayout.Stem(m.SetNumber);
            string originalImage="images/"+stem+".png";
            if(req.Public)
            {
                var profile=req.Profile!;
                var addr=profile.Address(m.SetNumber);
                var image=NativePublicMedia.Image(resources[originalImage],m.Canvas!,req.NumberWatermark ? m.SetNumber : null,req.WatermarkCorner);
                if(req.Package!=NativePackage.ModelsOnly) Add(addr.ImageEntry,image);
                var wantsModel=req.Package is NativePackage.ModelsOnly or NativePackage.ArtOnly || (!req.VisualOnly&&profile.AllowsExtensions&&req.IncludeModels);
                var model=wantsModel ? NativePublicMedia.Model(resources,stem,addr.Stem,m.Canvas!,Add) : null;
                if(req.Package==NativePackage.ModelsOnly)Check(model is not null,"Requested model is absent for a selected item.");
                if(req.VisualOnly){Projected();continue;}
                var projection=PublicProjection.Create(profile,m.SetNumber,m.DisplayPrefix!,m.Description!,m.VisualTraits!,m.Item!,addr.ImageEntry,model);
                Add(addr.MetadataEntry,projection.Token.ToUtf8()); conversions.AddRange(projection.Conversions);
            }
            else
            {
                foreach(var pair in resources) Add(pair.Key,pair.Value);
                // Only materialize one replacement at a time. The ordinary package
                // byte budget must also bound a large table repeated across many rows.
                var output = m;
                if (req.RevisedRates is { } table)
                {
                    var key = m.Item!.Key ?? throw new InvalidDataException("Selected game definition has no explicit binding.");
                    var prior = m.DropRates!;
                    var game = table.For(key);
                    output = m with { DropRates = new(prior.Format, prior.Generation, prior.Observed, game,
                        game.Count == 0 ? "noMatchingGameRate" : null) };
                }
                Add("nfty/"+stem+".json",NativeItemCodec.Encode(output));
            }
            Projected();
        }
        if(sheet)
        {
            var dir=scratch.Child("sheet");var assets=new List<SetItem>();
            foreach(var m in rows)
            {
                var key=req.Profile!.Address(m.SetNumber).ImageEntry;
                var p=Path.Combine(dir,Path.GetFileName(key));await File.WriteAllBytesAsync(p,files[key],ct).ConfigureAwait(false);
                assets.Add(new(m.SetNumber,p,m.Dna,m.Recipe,[],[]));
            }
            var layout=SpriteSheet.Fit(rows.Length,rows.Max(m=>m.Canvas!.Width),rows.Max(m=>m.Canvas!.Height));
            int columns=req.SpriteSheetColumns??layout.Columns;
            int sheetRows=req.SpriteSheetRows??checked((int)(((long)rows.Length+columns-1)/columns));
            layout=layout with {Columns=columns, Rows=sheetRows};
            Check(layout.Width<=SpriteSheet.MaxSide && layout.Height<=SpriteSheet.MaxSide && layout.Capacity>=rows.Length &&
                layout.Pixels<=4_194_304,"Requested public sprite sheet exceeds the reviewed bounds or has too few cells.");
            if(rows.Select(m=>m.Canvas).Distinct().Skip(1).Any())layout=layout with {Anchor=SheetGrid.BottomCenter};
            reviewedGrid=layout;
            string sheetPath=Path.Combine(dir,"sheet.png");
            await SpriteSheet.WriteAsync(assets,layout,sheetPath,cancellationToken:ct).ConfigureAwait(false);
            if(req.Package==NativePackage.SpriteSheet){files.Clear();seen.Clear();total=0;}
            Add("spritesheet.png",Read(sheetPath));
        }
        if(req.Public && !req.VisualOnly && req.IncludeCollection)
        {
            var cover=req.CollectionImageNumber??rows[0].SetNumber;
            Check(rows.Any(m=>m.SetNumber==cover),"Collection image must be one of the selected, approved items.");
            var token=PublicToken.Read(files[req.Profile!.Address(cover).MetadataEntry],req.Profile.Target);
            if(manifest?.Symbol is {} symbol)PublicTokenLint.TextBytes(symbol);
            var collection=new CollectionFile(rows[0].DisplayPrefix!,rows[0].Description!,token.Image,req.CollectionExternalLink,
                req.RoyaltyPercent is {} pct?MarketplaceRules.BasisPoints(pct):null,req.FeeRecipient,manifest?.Symbol);
            Add(MarketplaceFiles.CollectionName,JsonSerializer.SerializeToUtf8Bytes(collection,Json.Options));
        }
        if(req.Package is NativePackage.AssetPack or NativePackage.FullProject)
            Add("set.json",Read(Path.Combine(root,"set.json")));
        if(req.CookBookPath is { } original)
        {
            Check(Path.GetExtension(original).Equals(".cbk",StringComparison.OrdinalIgnoreCase));
            var cb=Read(original);
            Check(NativePublishPlan.Hash(cb)==manifest!.CookbookSha256,"Selected book does not match recorded provenance.");
            Add("source.cbk",cb);
        }
        if(req.Package==NativePackage.GamePack) Add("game-index.json",GameIndex(rows,
            req.RevisedRates?.SnapshotDigest ?? manifest!.Lineage?.Runs[0].GameRatesDigest));
        var plan=new NativePublishPlan(req,files,rows[0].DisplayPrefix!,rows.Length,service,conversions,reviewedGrid);
        ct.ThrowIfCancellationRequested();
        progress?.Report(new(rows.Length+1,rows.Length+1,"Disclosure ready"));
        return plan;
    }
    private static byte[] GameIndex(NftyMetadata[] rows, string? gameRatesDigest)
    {
        var definitions=new SortedDictionary<string,JsonElement>(StringComparer.Ordinal);
        var links=new List<object>();
        foreach(var m in rows)
        {
            var item=m.Item!;var key=item.Key??throw new InvalidDataException("Selected game definition has no explicit binding.");
            var name=JsonSerializer.Serialize(key,Json.Options);
            var value=JsonSerializer.SerializeToElement(new {key,item.Components,item.Schemas},Json.Options);
            if(definitions.TryGetValue(name,out var old)) Check(JsonElement.DeepEquals(old,value),"Conflicting pinned game definitions.");
            definitions[name]=value;
            links.Add(new {m.SetNumber,key,m.Canvas,m.Resources});
        }
        return gameRatesDigest is null
            ? JsonSerializer.SerializeToUtf8Bytes(new {format=1,definitions=definitions.Values,items=links},Json.Options)
            : JsonSerializer.SerializeToUtf8Bytes(new {format=1,gameRatesDigest,definitions=definitions.Values,items=links},Json.Options);
    }
    internal static bool Below(string path,string root)
    {
        var rel=Path.GetRelativePath(NativeLocalPath.Canonicalize(root),NativeLocalPath.Canonicalize(path));
        return !Path.IsPathRooted(rel)&& rel!=".." && !rel.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal);
    }
}
internal sealed class NativeScratch : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("nfty-disclosure-").FullName;
    internal string Child(string name)=>Directory.CreateDirectory(Path.Combine(root,name)).FullName;
    public void Dispose(){try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
}
