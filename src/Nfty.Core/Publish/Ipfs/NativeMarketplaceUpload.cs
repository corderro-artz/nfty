using System.Text.Json;
using Nfty.Core.Formats;
using Nfty.Core.Publish.Profiles;

namespace Nfty.Core.Publish.Ipfs;

public static partial class MarketplaceUpload
{
    private const string ImagesSlot="ipfs://approved-image-directory/";
    private const string ModelsSlot="ipfs://approved-model-directory/";

    internal static Task<NativePublishPlan> PlanNativeAsync(string source,NativePublishRequest request,IPinningService service,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(service);
        var p=request.Profile;
        NativePublication.Check(request.Package==NativePackage.Marketplace&&p.ImageBaseUri is null&&
            p.ModelBaseUri is null&&p.TokenBaseUri is null&&!p.AwaitingTokenDirectoryPin,"IPFS supplies the three approved directory addresses.");
        return NativePublication.Plan(source,request with {Profile=p with {ForRelease=true,AwaitingTokenDirectoryPin=true,
            ImageBaseUri=ImagesSlot,ModelBaseUri=ModelsSlot}},service,ct);
    }

    internal static async Task<UploadResult> UploadNativeAsync(NativePublishPlan plan,NativeDisclosureApproval approval,
        IPinningService service,CancellationToken ct=default)
    {
        plan.Require(approval);NativePublication.Check(ReferenceEquals(plan.Service,service),"Approval is for a different pinning destination.");
        NativePublication.Destination(plan.Request.Destination);ct.ThrowIfCancellationRequested();
        // Dry runs and invalid approvals never contact a provider. Check reachability before
        // acquiring the first pin; remote diagnostics may contain endpoints or credentials.
        bool reachable;
        try { reachable=(await service.StatusAsync(ct).ConfigureAwait(false)).Reachable; }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception error) when(error is not OutOfMemoryException) { throw new PinningException("The approved pinning service is unreachable."); }
        ct.ThrowIfCancellationRequested();
        if(!reachable)throw new PinningException("The approved pinning service is unreachable.");
        using var temp=new NativeScratch();
        var acquired=new List<string>();var exclusions=new List<string>();
        async Task<string> Pin(string group,Dictionary<string,byte[]> staged)
        {
            ct.ThrowIfCancellationRequested();var directory=temp.Child(group);
            foreach(var pair in staged)
            {
                NativePublication.Name(pair.Key);NativePublication.Check(!pair.Key.Contains('/'));
                await File.WriteAllBytesAsync(Path.Combine(directory,pair.Key),pair.Value,ct).ConfigureAwait(false);
            }
            var held=new List<FileStream>();
            try
            {
                NativePublication.Check(Directory.GetFileSystemEntries(directory).Length==staged.Count);
                foreach(var pair in staged)
                {
                    var path=Path.Combine(directory,pair.Key);NativePublication.Local(path);
                    var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);held.Add(f);
                    var hash=await System.Security.Cryptography.SHA256.HashDataAsync(f,ct).ConfigureAwait(false);
                    NativePublication.Check(Convert.ToHexStringLower(hash)==NativePublishPlan.Hash(pair.Value));
                }
                var pin=await service.AddFolderOwnedAsync(directory,group,null,ct).ConfigureAwait(false);
                string id;
                try{id=Cid.Require(pin.Cid,service.Provider);}
                catch(Exception) when(pin.Acquired)
                {
                    throw new IOException("The provider reported an acquired "+group+" pin but did not return a usable CID. Remote cleanup could not be confirmed.");
                }
                if(pin.Acquired)acquired.Add(id);
                return id;
            }
            finally {foreach(var f in held)f.Dispose();}
        }
        Dictionary<string,byte[]> Group(string prefix)=>plan.Entries.Where(e=>e.Name.StartsWith(prefix,StringComparison.Ordinal))
            .ToDictionary(e=>Path.GetFileName(e.Name),e=>plan.ReadEntry(e.Name),StringComparer.Ordinal);
        try
        {
            var images=Group("images/");var models=Group("models/");
            var imageCid=await Pin("images",images).ConfigureAwait(false);
            var modelCid=models.Count==0?null:await Pin("models",models).ConfigureAwait(false);
            var output=new SortedDictionary<string,byte[]>(StringComparer.Ordinal);
            var metadata=new Dictionary<string,byte[]>(StringComparer.Ordinal);
            string UriFor(string field,string slot,string cid,Dictionary<string,byte[]> inventory)
            {
                NativePublication.Check(field.StartsWith(slot,StringComparison.Ordinal)&&inventory.ContainsKey(field[slot.Length..]));
                return "ipfs://"+cid+"/"+field[slot.Length..];
            }
            foreach(var e in plan.Entries)
            {
                var data=plan.ReadEntry(e.Name);
                if(e.Name.StartsWith("metadata/",StringComparison.Ordinal))
                {
                    var old=PublicToken.Read(data,plan.Request.Profile.Target);
                    var image=UriFor(old.Image,ImagesSlot,imageCid,images);
                    PublicToken token=old switch
                    {
                        OpenSeaToken t=>t with {Image=image,AnimationUrl=t.AnimationUrl is null?null:UriFor(t.AnimationUrl,ModelsSlot,modelCid!,models)},
                        Erc721Token t=>t with {Image=image},
                        Erc1155Token t=>t with {Image=image},
                        _=>throw new InvalidDataException("Unsupported public token.")
                    };
                    data=token.ToUtf8();_=PublicToken.Read(data,plan.Request.Profile.Target);metadata.Add(Path.GetFileName(e.Name),data);
                }
                if(e.Name==MarketplaceFiles.CollectionName)
                {
                    var c=JsonSerializer.Deserialize<CollectionFile>(data,Json.Options)!;
                    data=JsonSerializer.SerializeToUtf8Bytes(c with {Image=UriFor(c.Image!,ImagesSlot,imageCid,images)},Json.Options);
                    metadata.Add(e.Name,data);
                }
                output.Add(e.Name,data);
            }
            var metadataCid=await Pin("metadata",metadata).ConfigureAwait(false);
            var final=new NativePublishPlan(plan.Request with {Profile=plan.Request.Profile with {
                AwaitingTokenDirectoryPin=false,ImageBaseUri="ipfs://"+imageCid+"/",ModelBaseUri=modelCid is null?null:"ipfs://"+modelCid+"/",
                TokenBaseUri="ipfs://"+metadataCid+"/"}},output,plan.Collection,plan.Count,null,plan.Conversions.ToList());
            await NativePublication.Commit(final,null,ct).ConfigureAwait(false);
            string uri="ipfs://"+metadataCid+"/";
            return new(service.Provider,imageCid,modelCid,metadataCid,uri,metadata.ContainsKey(MarketplaceFiles.CollectionName)?uri+MarketplaceFiles.CollectionName:null,final.Result(),plan.PublicationNotices);
        }
        catch(Exception original)
        {
            foreach(var cid in acquired.Distinct(StringComparer.Ordinal).Reverse())
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try{if(!await service.RemoveAsync(cid,timeout.Token).ConfigureAwait(false))exclusions.Add(cid);}
                catch(Exception){exclusions.Add(cid);}
            }
            if(exclusions.Count!=0)throw new IOException("Upload failed; these acquired pins could not be confirmed removed: "+string.Join(", ",exclusions),original);
            throw;
        }
    }
}
