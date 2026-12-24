using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nfty.Core.Formats;
using Nfty.Core.Imaging;
using Nfty.Core.Model;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Publish;

// A positive, deliberately narrow media grammar for NFTY's emitted public PNG/glTF. Never forward
// input metadata by default. Unrecognized encodings require a separately reviewed transform.
internal static class NativePublicMedia
{
    // ModelWriter emits inline base64 literally. Escaping '+' as a six-byte Unicode escape here
    // would turn our own sanitized model into a different (unadmitted) large-buffer grammar.
    // Only used after every JSON field and byte range has passed the positive NFTY model grammar.
    private static readonly JsonSerializerOptions InlineModelJson = new(Json.Options)
        { Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static void Ok(bool b)=>NativePublication.Check(b,"Media is not an admitted NFTY public resource.");
    internal static byte[] Image(byte[] data,Dimensions? expected,int? stamp=null,StampCorner corner=StampCorner.BottomRight)
    {
        ReadOnlySpan<byte> s=data;
        Ok(s.Length>=33 && s[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}));
        int pos=8,w=0,h=0;bool end=false;
        while(pos<data.Length)
        {
            Ok(!end && s.Length-pos>=12);int len=BinaryPrimitives.ReadInt32BigEndian(s[pos..]);Ok(len>=0&&len<=s.Length-pos-12);
            var id=Encoding.ASCII.GetString(s.Slice(pos+4,4));var chunk=s.Slice(pos+8,len);
            if(pos==8){Ok(id=="IHDR"&&len==13);w=BinaryPrimitives.ReadInt32BigEndian(chunk);h=BinaryPrimitives.ReadInt32BigEndian(chunk[4..]);
                Ok(w>0&&h>0&&(long)w*h<=4_194_304 && (expected is null || expected.Width==w&&expected.Height==h));}
            else Ok(id is "IDAT" or "PLTE" or "tRNS" or "pHYs" or "IEND");
            if(id=="IEND"){Ok(len==0);end=true;}
            pos+=len+12;
        }
        Ok(end);
        using var image=ImageFormats.Load(data); Ok(image.Frames.Count==1 && image.Width==w&&image.Height==h);
        // Pixel-only canonical output drops ancillary channels, compression padding and any bytes
        // a tolerant decoder ignored. Preserve full RGBA including partially transparent pixels.
        var pixels=new Rgba32[checked(w*h)];image.CopyPixelDataTo(pixels);
        using var clean=SixLabors.ImageSharp.Image.LoadPixelData(pixels,w,h);
        if(stamp is {} number)NumberStamp.Draw(clean,number,corner);
        using var m=new MemoryStream();clean.Save(m,new PngEncoder { ColorType=PngColorType.RgbWithAlpha,BitDepth=PngBitDepth.Bit8,SkipMetadata=true });
        return m.ToArray();
    }

    internal static string? Model(Dictionary<string,byte[]> source,string stem,string target,Dimensions canvas,Action<string,byte[]> add,
        Action<VerifiedDisplayBuffer>? display=null)
    {
        try { return InspectModel(source,stem,target,canvas,add,display); }
        catch(Exception e) when(e is JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException or KeyNotFoundException or NullReferenceException)
        { throw new InvalidDataException("Unsupported or malformed public model.",e); }
    }

    private static string? InspectModel(Dictionary<string,byte[]> source,string stem,string target,Dimensions canvas,Action<string,byte[]> add,
        Action<VerifiedDisplayBuffer>? display)
    {
        var keys=source.Keys.Where(p=>p.StartsWith("models/",StringComparison.Ordinal)).ToArray();
        if(keys.Length==0)return null;
        string path=keys.SingleOrDefault(p=>p.EndsWith(".gltf",StringComparison.Ordinal)||p.EndsWith(".glb",StringComparison.Ordinal))
            ?? throw new InvalidDataException("Requested public model format is unsupported. Exclude models for an image-only projection.");
        bool glb=path.EndsWith(".glb",StringComparison.Ordinal);
        byte[] json,bin;
        if(glb)
        {
            Ok(keys.Length==1);
            var data=source[path]; Ok(data.Length>=28 && U32(data,0)==0x46546c67 && U32(data,4)==2 && U32(data,8)==data.Length);
            int j=(int)U32(data,12);Ok(j>0&&j%4==0&&j<=data.Length-28&&U32(data,16)==0x4e4f534a);
            json=data.AsSpan(20,j).ToArray();int i=20+j;
            Ok(U32(data,i)==data.Length-i-8&&U32(data,i+4)==0x004e4942);bin=data.AsSpan(i+8).ToArray();
        }
        else{json=source[path];bin=[];}
        CheckJsonBudget(json,allowInlineBuffer:!glb);
        var doc=JsonNode.Parse(json,null,new JsonDocumentOptions{MaxDepth=16})?.AsObject()??throw new InvalidDataException("Invalid model document.");
        Keys(doc,"asset scene scenes nodes meshes materials textures samplers images accessors bufferViews buffers");
        // Compare all invariant topology/labels as JSON, not as a list of risky property names.
        const string shape="""{"asset":{"version":"2.0","generator":"nfty"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0,"name":"nfty"}],"meshes":[{"name":"nfty","primitives":[{"attributes":{"POSITION":0,"NORMAL":1,"TEXCOORD_0":2},"indices":3,"material":0,"mode":4}]}],"materials":[{"name":"nfty","pbrMetallicRoughness":{"baseColorTexture":{"index":0},"metallicFactor":0,"roughnessFactor":1},"alphaMode":"MASK","alphaCutoff":0.5}],"textures":[{"sampler":0,"source":0}],"samplers":[{"magFilter":9728,"minFilter":9728,"wrapS":33071,"wrapT":33071}],"images":[{"bufferView":4,"mimeType":"image/png"}]}""";
        foreach(var kv in JsonNode.Parse(shape)!.AsObject())Ok(JsonNode.DeepEquals(kv.Value,doc[kv.Key]));
        var buffers=doc["buffers"]!.AsArray();Ok(buffers.Count==1);var buffer=buffers[0]!.AsObject();
        Keys(buffer,glb?"byteLength":"byteLength uri");
        bool embedded=false;
        if(!glb)
        {
            var uri=buffer["uri"]!.GetValue<string>();
            if(uri.StartsWith("data:application/octet-stream;base64,",StringComparison.Ordinal))
            {
                Ok(keys.Length==1&&uri.Length-37L<=4*((NativePublication.FileLimit+2L)/3));
                bin=Convert.FromBase64String(uri[37..]);Ok(bin.Length<=NativePublication.FileLimit);embedded=true;
            }
            else {Ok(uri==stem+".bin"&&keys.Length==2&&source.ContainsKey("models/"+stem+".bin"));bin=source["models/"+stem+".bin"];buffer["uri"]=target+".bin";}
        }
        Ok(buffer["byteLength"]!.GetValue<int>()==bin.Length);
        var views=doc["bufferViews"]!.AsArray();var access=doc["accessors"]!.AsArray();Ok(views.Count==5&&access.Count==4);
        int offset=0,vertices=0,indices=0,pngAt=0,textureLength=0;
        for(int i=0;i<5;i++)
        {
            var view=views[i]!.AsObject();Keys(view,i==4?"buffer byteOffset byteLength":"buffer byteOffset byteLength target");
            int n=view["byteLength"]!.GetValue<int>();Ok(n>0&&n<=bin.Length-offset&&view["buffer"]!.GetValue<int>()==0&&view["byteOffset"]!.GetValue<int>()==offset);
            if(i<4)
            {
                Ok(view["target"]!.GetValue<int>()==(i==3?34963:34962));var a=access[i]!.AsObject();
                Keys(a,i==0?"bufferView componentType count type min max":"bufferView componentType count type");
                int count=a["count"]!.GetValue<int>();int lanes=i<2?3:i==2?2:1;
                Ok(count>0&&(long)count*lanes*4==n&&a["bufferView"]!.GetValue<int>()==i&&
                    a["componentType"]!.GetValue<int>()==(i==3?5125:5126)&&a["type"]!.GetValue<string>()==(i<2?"VEC3":i==2?"VEC2":"SCALAR"));
                if(i==0){vertices=count;foreach(var bound in new[]{"min","max"}){var arr=a[bound]!.AsArray();Ok(arr.Count==3&&arr.All(v=>float.IsFinite(v!.GetValue<float>())));}}
                else Ok(i==3?count%3==0:count==vertices);
                if(i==3)indices=count;
                for(int j=offset;j<offset+n;j+=4)
                    Ok(i==3 ? U32(bin,j)<vertices : float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(j,4))));
            }
            else
            {
                pngAt=offset;int trailing=bin.Length-offset-n;Ok(trailing is >=0 and <=3&&bin.AsSpan(offset+n).IndexOfAnyExcept((byte)0)<0);
                byte[] clean=Image(bin.AsSpan(offset,n).ToArray(),new Dimensions(checked(2*canvas.Width+1),canvas.Height));
                var rewritten=new byte[checked((offset+clean.Length+3)&~3)];
                bin.AsSpan(0,offset).CopyTo(rewritten);clean.CopyTo(rewritten,offset);bin=rewritten;
                textureLength=clean.Length;view["byteLength"]=clean.Length;buffer["byteLength"]=bin.Length;
            }
            offset+=n;
        }
        Ok(pngAt>0 && bin.Length<=NativePublication.FileLimit);
        // Only this positive grammar may construct the view buffer. It has removed all metadata
        // and checked topology, byte ranges, finite vertices, indices and the exact texture dimensions.
        display?.Invoke(new VerifiedDisplayBuffer(bin,vertices,indices,pngAt,textureLength));
        if(embedded)buffer["uri"]="data:application/octet-stream;base64,"+Convert.ToBase64String(bin);
        var encoded=JsonSerializer.SerializeToUtf8Bytes(doc,embedded?InlineModelJson:Json.Options);
        string dest="models/"+target+(glb?".glb":".gltf");
        if(glb)
        {
            int len=(encoded.Length+3)&~3;var output=new byte[checked(28+len+bin.Length)];
            Put(output,0,0x46546c67);Put(output,4,2);Put(output,8,output.Length);Put(output,12,len);Put(output,16,0x4e4f534a);
            output.AsSpan(20,len).Fill(32);encoded.CopyTo(output,20);Put(output,20+len,bin.Length);Put(output,24+len,0x004e4942);bin.CopyTo(output,28+len);add(dest,output);
        }
        else {add(dest,encoded);if(!embedded)add("models/"+target+".bin",bin);}
        return dest;
    }
    // Bound structure separately from NFTY's one inline binary buffer. The structural grammar
    // below still verifies its exact owner/location, every byte range and embedded image.
    private static void CheckJsonBudget(byte[] json,bool allowInlineBuffer)
    {
        const int structureLimit=128*1024;
        Ok(json.Length<=NativePublication.FileLimit);
        if(json.Length<=structureLimit)return;
        Ok(allowInlineBuffer);
        var reader=new Utf8JsonReader(json,new JsonReaderOptions{MaxDepth=16});
        int payload=0;
        while(reader.Read())
        {
            if(reader.TokenType!=JsonTokenType.PropertyName||!reader.ValueTextEquals("uri"u8))continue;
            Ok(reader.Read());
            if(reader.TokenType!=JsonTokenType.String||reader.ValueIsEscaped||
                !reader.ValueSpan.StartsWith("data:application/octet-stream;base64,"u8))continue;
            Ok(payload==0);
            var encoded=reader.ValueSpan[37..];
            Ok(encoded.Length<=4*((NativePublication.FileLimit+2L)/3));
            foreach(byte b in encoded)Ok(b is >=(byte)'A' and <=(byte)'Z' or >=(byte)'a' and <=(byte)'z' or >=(byte)'0' and <=(byte)'9' or (byte)'+' or (byte)'/' or (byte)'=');
            payload=encoded.Length;
        }
        Ok(json.Length-payload<=structureLimit);
    }
    private static void Keys(JsonObject obj,string keys)=>Ok(obj.Select(k=>k.Key).ToHashSet(StringComparer.Ordinal).SetEquals(keys.Split(' ')));
    private static uint U32(byte[] data,int pos)=>BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos,4));
    private static void Put(byte[] data,int pos,int value)=>BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(pos,4),value);
}
