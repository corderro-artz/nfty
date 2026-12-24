using System.Buffers.Binary;
using Nfty.Core.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Nfty.Core.Publish;

// A caller owns each result, including the decoded image. No file bytes, names, working
// document, archive, source path or save operation cross the display boundary.
internal sealed record NativeDisplayGeometry(float[] Positions,float[] Normals,float[] TexCoords,
    uint[] Indices,Image<Rgba32> Texture) : IDisposable
{
    public void Dispose()=>Texture.Dispose();
}

// The sealed collection retains just this canonical, already-verified data, not decoded meshes for
// every tile. Decode one on demand, giving each viewer independent arrays and texture lifetime.
internal sealed class VerifiedDisplayBuffer(byte[] canonical,int vertices,int indices,int pngAt,int pngLength)
{
    internal int Length=>canonical.Length;
    internal NativeDisplayGeometry Open()
    {
        int at=0;
        float[] Floats(int count)
        {
            var a=new float[count];
            for(int i=0;i<a.Length;i++,at+=4)a[i]=BinaryPrimitives.ReadSingleLittleEndian(canonical.AsSpan(at,4));
            return a;
        }
        var xyz=Floats(checked(vertices*3));
        var normals=Floats(xyz.Length);
        var uv=Floats(checked(vertices*2));
        var triangles=new uint[indices];
        for(int i=0;i<indices;i++,at+=4)triangles[i]=BinaryPrimitives.ReadUInt32LittleEndian(canonical.AsSpan(at,4));
        NativePublication.Check(at==pngAt);
        using var input=new MemoryStream(canonical,pngAt,pngLength,writable:false);
        return new(xyz,normals,uv,triangles,ImageFormats.Load(input));
    }
}
