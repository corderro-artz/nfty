using System.IO.Compression;
using Nfty.Core.Output;

namespace Nfty.Core.Publish;

internal static partial class NativePublication
{
    private static bool SourceKey(string name)
    {
        if(name=="set.json") return true;
        var a=name.Split('/');
        if(a.Length!=2 || !int.TryParse(Path.GetFileNameWithoutExtension(a[1]),
            System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int n) || n<=0 ||
            SetLayout.Stem(n)!=Path.GetFileNameWithoutExtension(a[1])) return false;
        return a[0] switch {"images"=>a[1].EndsWith(".png",StringComparison.Ordinal),
            "nfty"=>a[1].EndsWith(".json",StringComparison.Ordinal),
            "models"=>NativeItemCodec.ModelPath(name,SetLayout.Stem(n)),_=>false};
    }
    private static void FreezeFolder(string root,string frozen,CancellationToken ct)
    {
        // Working folders may also be the user's Kitchen. Walk only the native contract's
        // manifest, contiguous records and their named resources. A second open for copying
        // must match the receipt from the stream actually verified, not a new claim on disk.
        long used=0;int members=0;
        void Receipt(string key,string digest)
        {
            ct.ThrowIfCancellationRequested();
            Check(SourceKey(key) && ++members<=CountLimit);
            string src=Path.Combine(root,key), dest=Path.Combine(frozen,key);
            SetLayout.NoLinks(src);
            using var input=File.OpenRead(src);
            long n=input.Length;Check(n is >0 and <=FileLimit && n<=Budget-used);used+=n;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                SetLayout.CopyExactly(input,output,n,ct,digest).GetAwaiter().GetResult();
            if(key=="set.json") BoundRecords(NativeSetContract.Read(dest,nativeItems:true));
        }
        void BoundRecords(SetManifest manifest)
        {
            // The authoritative walk counts all events before issuing item receipts. Preflight
            // only its numbered rows so publication's stricter input budget applies up front.
            Check(manifest.Count<=(CountLimit-1)/2);
            long remaining=Budget-used;
            for(int i=1;i<=manifest.Count;i++)
            {
                ct.ThrowIfCancellationRequested();
                string path=Path.Combine(root,"nfty",SetLayout.Stem(i)+".json");
                SetLayout.NoLinks(path);
                long n;
                try { n=new FileInfo(path).Length; }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException)
                {throw new InvalidDataException("Cannot verify required native Set record nfty/"+SetLayout.Stem(i)+".json.");}
                Check(n is >0 and <=NativeItemCodec.MaxBytes && n<=remaining);remaining-=n;
            }
        }
        async Task Capture()
        {
            await foreach(var _ in SetReader.WalkNative(root,Receipt,ct).ConfigureAwait(false)) { }
        }
        Capture().GetAwaiter().GetResult();
    }
    private static void FreezeZip(string path,string frozen,CancellationToken ct)
    {
        var fi=new FileInfo(path);Check(fi.Length<=Budget);
        using var file=File.OpenRead(path);
        using var zip=new Formats.ArchiveInputBudget(path,new Formats.ArchiveReadLimits(Entries:CountLimit)).Open(file,ct,leaveOpen:true);
        Check(zip.Entries.Count<=CountLimit);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long used=0,declared=0;
        Check(zip.GetEntry("set.json") is not null,"A working native Set requires set.json.");
        foreach(var e in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if(e.Name.Length==0){Check(e.Length==0&&e.FullName is "images/" or "nfty/" or "models/" or "metadata/");continue;}
            Name(e.FullName);Check(names.Add(e.FullName));Check((e.ExternalAttributes>>16&0xf000)!=0xa000);
            Check(e.Length is >=0 and <=FileLimit && (declared+=e.Length)<=Budget);
            if(e.FullName.StartsWith("metadata/",StringComparison.Ordinal))
            {
                var parts=e.FullName.Split('/');
                var stem=Path.GetFileNameWithoutExtension(e.Name);
                Check(parts.Length==2 && (Path.GetExtension(e.Name) is ".json" or "") && stem.Length is >0 and <=64 &&
                    (stem.All(char.IsAsciiDigit) || stem.Length==64 && stem.All(char.IsAsciiHexDigit)));
                continue; // recognized stale token name, never opened
            }
            // A ZIP of a working folder can include its disposable index. As with
            // folder input, derive the plan from verified rows and never copy the cache.
            if(e.FullName is SetIndex.FileName or "source.cbk") continue;
            Check(SourceKey(e.FullName));
            using var stream=e.Open();Materialize(stream,e.Length,e.FullName,frozen,ref used,ct);
        }
    }
    internal static void Materialize(Stream stream,long length,string key,string root,ref long used,CancellationToken ct)
    {
        Name(key);Check(length is >0 and <= FileLimit && (used+=length)<=Budget);
        string path=Path.Combine(root,key);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var dst=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        var buffer=new byte[16384];long left=length;
        while(left>0)
        {
            ct.ThrowIfCancellationRequested();var n=stream.Read(buffer,0,(int)Math.Min(left,buffer.Length));
            Check(n>0);dst.Write(buffer,0,n);left-=n;
        }
        Check(stream.ReadByte()==-1);
    }
    internal static async Task<string> Commit(NativePublishPlan plan,string? password,CancellationToken ct,IProgress<ExportProgress>? progress=null)
    {
        bool seal=plan.Request.Package==NativePackage.SealedCritique;
        Check(seal?Seal.IsUsablePassphrase(password):password is null);
        string path=plan.Request.Destination;Destination(path);ct.ThrowIfCancellationRequested();
        int staged=0,total=checked(plan.Entries.Count+1);
        void Staged(){progress?.Report(new(++staged,total,"Staging members"));ct.ThrowIfCancellationRequested();}
        var temp=Directory.CreateTempSubdirectory("nfty-native-publish-");
        // Stage on the destination volume so committing is one rename, not a copy across devices.
        string stage=Path.Combine(Path.GetDirectoryName(path)!,".nfty-stage-"+Guid.NewGuid().ToString("N"));
        bool directory=!seal&&!plan.Request.Packed;
        try
        {
            if(directory)
            {
                Directory.CreateDirectory(stage);
                foreach(var e in plan.Entries)
                {
                    ct.ThrowIfCancellationRequested();var p=Path.Combine(stage,e.Name);Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                    await File.WriteAllBytesAsync(p,plan.ReadEntry(e.Name),ct).ConfigureAwait(false);
                    Staged();
                }
                VerifyFolder(stage,plan);
            }
            else
            {
                var zipPath=seal?Path.Combine(temp.FullName,"payload.zip"):stage;
                using(var fs=new FileStream(zipPath,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var z=new ZipArchive(fs,ZipArchiveMode.Create))
                foreach(var e in plan.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var zipEntry=z.CreateEntry(e.Name,CompressionLevel.NoCompression);zipEntry.LastWriteTime=new DateTimeOffset(1980,1,1,0,0,0,TimeSpan.Zero);
                    using(var s=zipEntry.Open()) await s.WriteAsync(plan.ReadEntry(e.Name),ct).ConfigureAwait(false);
                    Staged();
                }
                using(var z=ZipFile.OpenRead(zipPath))
                {
                    Check(z.Entries.Count==plan.Entries.Count);
                    foreach(var e in plan.Entries)
                    {
                        var entry=z.GetEntry(e.Name);Check(entry?.Length==e.Length);using var stream=entry!.Open();
                        Check(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream))==e.Sha256);
                    }
                }
                if(seal)
                {
                    using var payload=File.OpenRead(zipPath);Seal.Write(stage,payload,plan.Collection,plan.Count,plan.Request.SealNote,SealPolicy.ViewOnly,password!);
                    var inspected=SealedSetReader.OpenNativePublic(stage,password!,plan.Request.Profile.Target);
                    Check(inspected.Tokens.Count==plan.Count&&inspected.Header.Policy==SealPolicy.ViewOnly && inspected.Header.Note==plan.Request.SealNote);
                }
            }
            ct.ThrowIfCancellationRequested();Destination(path);
            if(directory)Directory.Move(stage,path);else File.Move(stage,path);
            // Commit is irreversible at this point: an observer's exception cannot make it a failed write.
            try { progress?.Report(new(total,total,"Committed")); }
            catch(Exception error) when(error is not OutOfMemoryException) { }
            return path;
        }
        finally
        {
            try{if(Directory.Exists(stage))Directory.Delete(stage,true);else if(File.Exists(stage))File.Delete(stage);}catch(IOException){}
            try{temp.Delete(true);}catch(IOException){}
        }
    }
    private static void VerifyFolder(string dir,NativePublishPlan plan)
    {
        var entries=Directory.EnumerateFiles(dir,"*",SearchOption.AllDirectories).ToArray();Check(entries.Length==plan.Entries.Count);
        foreach(var e in plan.Entries)Check(NativePublishPlan.Hash(Read(Path.Combine(dir,e.Name)))==e.Sha256,"Staged bytes differ from approved content.");
    }
}
