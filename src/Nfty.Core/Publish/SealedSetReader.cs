using System.IO.Compression;
using Nfty.Core.Formats;
using Nfty.Core.Output;

namespace Nfty.Core.Publish;

/// <summary>
/// Opens a sealed export for looking at.
/// </summary>
/// <remarks>
/// <para><b>There is deliberately no counterpart that writes one back out.</b> A sealed export is
/// the answer to "let them read it, not take it", and an <c>unseal</c> next to it would make the
/// whole thing theater — the author who sealed it still has the Set it was sealed from, so nothing
/// legitimate needs the operation. <see cref="SetExporter"/> refuses a <c>.tin</c> as a source for
/// the same reason, and that refusal lives in Core so a front-end cannot be the only thing enforcing
/// it.</para>
///
/// <para><b>What this does not claim.</b> Everything here runs on the recipient's machine with the
/// recipient's passphrase, so the refusal above is nfty declining, not mathematics forbidding.
/// Someone holding the passphrase who wants the PNGs will get them. The encryption is real against
/// anyone WITHOUT the passphrase; the view-only mark is a lock on a door, and the door is in a wall
/// the key-holder is already standing inside.</para>
/// </remarks>
public static class SealedSetReader
{
    // New payload is deliberately not a native editable Set and has no set.json or source record.
    internal static NativeSealedView OpenNativePublic(string path,string passphrase,Profiles.PublicTarget target)
    {
        NativePublication.Local(path);
        const long envelopeLimit=NativePublication.Budget+4*1024*1024;
        // The existing seal implementation opens by path. Own one bounded ciphertext snapshot
        // before examining its clear header and before decrypting that same file.
        using var scratch=new NativeScratch();
        string held=Path.Combine(scratch.Child("seal"),"held.tin");
        using(var source=File.OpenRead(path))
        using(var snapshot=new FileStream(held,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            NativePublication.Check(source.Length is >0 and <=envelopeLimit);
            byte[] chunk=new byte[65536];long total=0;
            while(true)
            {
                int n=source.Read(chunk);if(n==0)break;
                NativePublication.Check((total+=n)<=envelopeLimit);snapshot.Write(chunk,0,n);
            }
        }
        using(var file=File.OpenRead(held))
        using(var envelope=new ArchiveInputBudget(held,new ArchiveReadLimits(Entries:2,DirectoryBytes:128*1024)).Open(file,default,leaveOpen:true))
        {
            NativePublication.Check(envelope.Entries.Count==2 && envelope.GetEntry(Seal.ManifestEntry)?.Length is >0 and <=128*1024 &&
                envelope.GetEntry(Seal.PayloadEntry)?.Length is >0 and <=envelopeLimit);
        }
        var peek=Seal.Peek(held);
        NativePublication.Check(peek.Cipher.PlainBytes is >0 and <=envelopeLimit && peek.Count is >0 and <=NativePublication.CountLimit);
        using var plain=new MemoryStream();
        SealManifest header;
        using(var bounded=new BoundedPlaintext(plain,peek.Cipher.PlainBytes))
            header=Seal.ExtractTo(held,passphrase,bounded);
        NativePublication.Check(header.Policy==SealPolicy.ViewOnly && plain.Length==peek.Cipher.PlainBytes && header.Count==peek.Count);
        using var zip=new ArchiveInputBudget(held,new ArchiveReadLimits(Entries:NativePublication.CountLimit,
            DirectoryBytes:4*1024*1024,ExpandedBytes:NativePublication.Budget)).Open(plain,default,leaveOpen:true);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files=new SortedDictionary<string,byte[]>(StringComparer.Ordinal);long used=0;
        foreach(var e in zip.Entries)
        {
            NativePublication.Name(e.FullName);
            NativePublication.Check(names.Add(e.FullName) && (e.ExternalAttributes>>16&0xf000)!=0xa000 &&
                e.Length is >0 and <=NativePublication.FileLimit && (used+=e.Length)<=NativePublication.Budget);
            var parts=e.FullName.Split('/');
            var leaf=e.Name;
            var stem=Path.GetFileNameWithoutExtension(leaf);
            bool logical=stem.Length is >0 and <=10 && stem.All(char.IsAsciiDigit);
            // SetFiles writes a bare decimal id for token-id naming. ERC-1155
            // uses a fixed-width hex stem with an optional JSON extension.
            bool token=parts.Length==2 && parts[0]=="metadata" &&
                (leaf==stem || leaf==stem+".json") &&
                (target==Profiles.PublicTarget.Erc1155
                    ? stem.Length==64&&stem.All(c=>char.IsAsciiDigit(c)||c is >= 'a' and <= 'f')
                    : logical);
            bool png=parts.Length==2&&parts[0]=="images"&&logical&&leaf.EndsWith(".png",StringComparison.Ordinal);
            bool model=parts.Length==2&&parts[0]=="models"&&logical&&Path.GetExtension(leaf) is ".glb" or ".gltf" or ".bin";
            NativePublication.Check(token||png||model||e.FullName==MarketplaceFiles.CollectionName);
            if(token||e.FullName==MarketplaceFiles.CollectionName)NativePublication.Check(e.Length<=Profiles.PublicToken.MaxBytes);
            using var stream=e.Open();var bytes=new byte[(int)e.Length];stream.ReadExactly(bytes);NativePublication.Check(stream.ReadByte()==-1);
            files.Add(e.FullName,bytes);
        }
        var tokens=new List<Profiles.PublicToken>();var art=new Dictionary<string,byte[]>(StringComparer.Ordinal);
        var models=new List<VerifiedDisplayBuffer?>();long retained=0;
        var consumed=new HashSet<string>(StringComparer.Ordinal);
        foreach(var pair in files.Where(x=>x.Key.StartsWith("metadata/",StringComparison.Ordinal)))
        {
            var token=Profiles.PublicToken.Read(pair.Value,target);
            string image="images/"+Path.GetFileName(token.Image);
            if(target != Profiles.PublicTarget.Erc1155)
                NativePublication.Check(Path.GetFileNameWithoutExtension(pair.Key)==Path.GetFileNameWithoutExtension(image));
            NativePublication.Check(files.TryGetValue(image,out var imageBytes)&&consumed.Add(image));
            var clean=NativePublicMedia.Image(imageBytes!,null);
            NativePublication.Check((retained+=clean.Length)<=NativePublication.Budget);
            art.Add(image,clean);VerifiedDisplayBuffer? display=null;
            if(token is Profiles.OpenSeaToken {AnimationUrl: {} animation})
            {
                string stem=Path.GetFileNameWithoutExtension(image),model="models/"+Path.GetFileName(animation);
                NativePublication.Check(Path.GetFileNameWithoutExtension(model)==stem && files.ContainsKey(model));
                var related=new Dictionary<string,byte[]>(StringComparer.Ordinal);
                foreach(string ext in new[]{".glb",".gltf",".bin"})
                    if(files.TryGetValue("models/"+stem+ext,out var modelBytes))related.Add("models/"+stem+ext,modelBytes);
                using var decoded=Imaging.ImageFormats.Load(clean);
                var verified=NativePublicMedia.Model(related,stem,stem,new Model.Dimensions(decoded.Width,decoded.Height),
                    (name,bytes)=>{NativePublication.Check(related.ContainsKey(name)&&consumed.Add(name));}, buffer=>
                    { NativePublication.Check((retained+=buffer.Length)<=NativePublication.Budget);display=buffer; });
                NativePublication.Check(verified==model && display is not null && related.Keys.All(consumed.Contains));
            }
            consumed.Add(pair.Key);tokens.Add(token);models.Add(display);
        }
        NativePublication.Check(tokens.Count==header.Count);
        if(files.TryGetValue(MarketplaceFiles.CollectionName,out var collection))
        {
            try { CheckCollection(collection,header,tokens); }
            catch (System.Text.Json.JsonException)
            {
                throw new InvalidDataException("The sealed collection record is incomplete or malformed.");
            }
            consumed.Add(MarketplaceFiles.CollectionName);
        }
        NativePublication.Check(consumed.SetEquals(files.Keys),"Sealed display includes an orphan or undisclosed member.");
        return new(header,tokens.AsReadOnly(),art,models.AsReadOnly());
    }

    private static void CheckCollection(byte[] data,SealManifest header,IReadOnlyList<Profiles.PublicToken> tokens)
    {
        using var doc=System.Text.Json.JsonDocument.Parse(data);
        var root=doc.RootElement;
        NativePublication.Check(root.ValueKind==System.Text.Json.JsonValueKind.Object);
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in root.EnumerateObject())
            NativePublication.Check(names.Add(property.Name));
        var collection=System.Text.Json.JsonSerializer.Deserialize<CollectionFile>(data,Json.Options)!;
        NativePublication.Check(System.Text.Json.JsonElement.DeepEquals(root,System.Text.Json.JsonSerializer.SerializeToElement(collection,Json.Options)) &&
            collection.Name==header.Collection && collection.Image is not null && tokens.Any(t=>t.Image==collection.Image) &&
            collection.SellerFeeBasisPoints is null or >=0 and <=10000 && MarketplaceRules.FeeRecipientProblem(collection.FeeRecipient) is null &&
            (collection.ExternalLink is null || Profiles.PublicProfile.SafeAbsolute(collection.ExternalLink) &&
                MarketplaceRules.WebUrlProblem(collection.ExternalLink,"Collection link") is null));
        Profiles.PublicTokenLint.TextBytes(collection.Name);
        Profiles.PublicTokenLint.TextBytes(collection.Description);
        if(collection.Symbol is {} symbol)Profiles.PublicTokenLint.TextBytes(symbol);
    }

    // Write-only view; the caller retains the in-memory plaintext and owns its lifetime.
    private sealed class BoundedPlaintext(Stream destination,long limit) : Stream
    {
        public override bool CanRead=>false;
        public override bool CanSeek=>false;
        public override bool CanWrite=>true;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush()=>destination.Flush();
        public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            NativePublication.Check(bytes.Length<=limit-destination.Length,"Sealed plaintext exceeds its declared budget.");
            destination.Write(bytes);
        }
    }

    /// <summary>
    /// Decrypts a sealed export and reads the Set inside it.
    /// </summary>
    /// <param name="path">The <c>.tin</c>.</param>
    /// <param name="passphrase">The passphrase it was sealed with.</param>
    /// <returns>The Set, plus the seal's header. The caller owns it and must dispose it — doing so
    /// deletes the decrypted copy from the temporary directory it was unpacked into.</returns>
    /// <exception cref="SealedSetException">The passphrase is wrong, the file was altered, or what
    /// came out is not a Set.</exception>
    public static SealedSet Open(string path, string passphrase)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);

        var temp = Directory.CreateTempSubdirectory("nfty-tin-").FullName;
        string inner = Path.Combine(temp, "payload.set");
        try
        {
            SealManifest header;
            using (var plaintext = File.Create(inner))
                header = Seal.ExtractTo(path, passphrase, plaintext);

            ZipFile.ExtractToDirectory(inner, temp);

            // Deleted the moment it is unpacked. Leaving it would put a complete, unencrypted,
            // ready-to-copy .set in the temp directory for as long as the Set stayed open - which is
            // the export the seal exists to withhold, sitting on disk under a predictable name.
            File.Delete(inner);

            if (!SetReader.IsSetFolder(temp))
                throw new SealedSetException(
                    $"'{path}' opened, but what is inside is not a cooked Set.");

            var loaded = SetReader.Read(temp);
            return new SealedSet
            {
                Header = header,
                Manifest = loaded.Manifest,
                Items = loaded.Items,
                SourceDirectory = temp,
                TempDir = temp,
            };
        }
        catch
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best effort */ }
            throw;
        }
    }
}

internal sealed class NativeSealedView(SealManifest header,IReadOnlyList<Profiles.PublicToken> tokens,IReadOnlyDictionary<string,byte[]> images,
    IReadOnlyList<VerifiedDisplayBuffer?> models)
{
    internal NativeDisplayGeometry? OpenModelForDisplay(int index)=>models[index]?.Open();
    internal SealManifest Header { get; }=header;
    internal IReadOnlyList<Profiles.PublicToken> Tokens { get; }=tokens;
    internal SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32> OpenImage(int index)=>
        Imaging.ImageFormats.Load(images["images/"+Path.GetFileName(Tokens[index].Image)]);
}

/// <summary>A Set that came out of a seal, carrying the seal's own header alongside it.</summary>
/// <remarks>
/// A <see cref="LoadedSet"/> with the header attached rather than a separate return value, because
/// every screen that shows a sealed Set has to show what it is allowed to do with it — and a policy
/// the caller has to remember to carry alongside the data is a policy that will eventually be
/// dropped on the way to the one place that checks it.
/// </remarks>
public sealed class SealedSet : LoadedSet
{
    /// <summary>What the seal says: who it was for, and what nfty will let them do.</summary>
    public required SealManifest Header { get; init; }
}
