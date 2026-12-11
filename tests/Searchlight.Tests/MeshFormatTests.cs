using System.IO.Compression;
using System.Text;
using Searchlight.Core.Preview;

namespace Searchlight.Tests;

/// <summary>The extra quick-peek formats: OBJ, PLY, 3MF and glTF.</summary>
public sealed class MeshFormatTests
{
    private static MemoryStream Text(string s) => new(Encoding.ASCII.GetBytes(s));

    [Fact]
    public void Obj_QuadsBecomeTwoTriangles_AndNegativeIndicesWork()
    {
        var obj = "# square\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nvt 0 0\nf 1/1 2/1 3/1 4/1\nf -4 -3 -2\n";
        Assert.Equal(3, MeshReader.Read(Text(obj), ".obj").TriangleCount);
    }

    [Fact]
    public void Obj_IndexOutOfRange_IsRejected()
    {
        Assert.Throws<MeshNotSupportedException>(() => MeshReader.Read(Text("v 0 0 0\nv 1 0 0\nf 1 2 3\n"), ".obj"));
    }

    [Fact]
    public void AsciiPly_IsRead()
    {
        var ply = "ply\nformat ascii 1.0\nelement vertex 4\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\n"
                + "element face 1\nproperty list uchar int vertex_indices\nend_header\n"
                + "0 0 0 255\n1 0 0 255\n1 1 0 255\n0 1 0 255\n4 0 1 2 3\n";
        Assert.Equal(2, MeshReader.Read(Text(ply), ".ply").TriangleCount);
    }

    [Fact]
    public void BinaryPly_IsRead()
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("ply\nformat binary_little_endian 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\n"
                                         + "element face 1\nproperty list uchar uint vertex_indices\nend_header\n"));
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            w.Write(0f); w.Write(0f); w.Write(0f);
            w.Write(1f); w.Write(0f); w.Write(0f);
            w.Write(0f); w.Write(1f); w.Write(0f);
            w.Write((byte)3); w.Write(0u); w.Write(1u); w.Write(2u);
        }
        ms.Position = 0;
        Assert.Equal(1, MeshReader.Read(ms, ".ply").TriangleCount);
    }

    [Fact]
    public void PointCloudPly_IsRejected()
    {
        var ply = "ply\nformat ascii 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n";
        Assert.Throws<MeshNotSupportedException>(() => MeshReader.Read(Text(ply), ".ply"));
    }

    [Fact]
    public void ThreeMf_PlacesComponentsAndBuildItems()
    {
        const string model = """
            <?xml version="1.0" encoding="UTF-8"?>
            <model unit="millimeter" xmlns="http://schemas.microsoft.com/3dmanufacturing/core/2015/02">
              <resources>
                <object id="1" type="model"><mesh>
                  <vertices><vertex x="0" y="0" z="0"/><vertex x="10" y="0" z="0"/><vertex x="0" y="10" z="0"/></vertices>
                  <triangles><triangle v1="0" v2="1" v3="2"/></triangles>
                </mesh></object>
                <object id="2" type="model"><components>
                  <component objectid="1"/><component objectid="1" transform="1 0 0 0 1 0 0 0 1 0 0 5"/>
                </components></object>
              </resources>
              <build><item objectid="2"/></build>
            </model>
            """;
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(zip.CreateEntry("3D/3dmodel.model").Open()))
        {
            w.Write(model);
        }
        ms.Position = 0;
        Assert.Equal(2, MeshReader.Read(ms, ".3mf").TriangleCount);
    }

    private static string Gltf(string uri) =>
        "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"byteLength\":36,\"uri\":\"" + uri + "\"}],"
        + "\"bufferViews\":[{\"buffer\":0,\"byteLength\":36}],"
        + "\"accessors\":[{\"bufferView\":0,\"componentType\":5126,\"count\":3,\"type\":\"VEC3\"}],"
        + "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0}}]}],\"nodes\":[{\"mesh\":0}]}";

    private static byte[] TriangleBuffer()
    {
        var bin = new byte[36];
        Buffer.BlockCopy(new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, 0, bin, 0, 36);
        return bin;
    }

    [Fact]
    public void Gltf_WithDataUri_IsRead()
    {
        var json = Gltf("data:application/octet-stream;base64," + Convert.ToBase64String(TriangleBuffer()));
        var mesh = MeshReader.Read(Text(json), ".gltf", Path.Combine(Path.GetTempPath(), "m.gltf"));
        Assert.Equal(1, mesh.TriangleCount);
    }

    [Fact]
    public void Gltf_ReadsTheBinBesideIt_ButNeverAnotherFolder()
    {
        var dir = Directory.CreateTempSubdirectory("searchlight-gltf").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "m.bin"), TriangleBuffer());
            var path = Path.Combine(dir, "m.gltf");
            Assert.Equal(1, MeshReader.Read(Text(Gltf("m.bin")), ".gltf", path).TriangleCount);
            Assert.Throws<MeshNotSupportedException>(() => MeshReader.Read(Text(Gltf("../m.bin")), ".gltf", path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
