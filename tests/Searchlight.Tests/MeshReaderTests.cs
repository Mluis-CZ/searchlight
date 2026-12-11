using System.Globalization;
using System.Text;
using System.Text.Json;
using Searchlight.Core.Models;
using Searchlight.Core.Preview;

namespace Searchlight.Tests;

public sealed class MeshReaderTests
{
    private static readonly float[][] Tri = [[0, 0, 0], [10, 0, 0], [0, 20, 0]];

    private static byte[] BinaryStl(int triangles, string header = "binary")
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        var h = new byte[80];
        Encoding.ASCII.GetBytes(header).CopyTo(h, 0);
        w.Write(h);
        w.Write((uint)triangles);
        for (int t = 0; t < triangles; t++)
        {
            w.Write(0f); w.Write(0f); w.Write(1f);
            foreach (var v in Tri) { w.Write(v[0] + t); w.Write(v[1]); w.Write(v[2]); }
            w.Write((ushort)0);
        }
        return ms.ToArray();
    }

    [Fact]
    public void BinaryStl_IsReadEvenWhenTheHeaderSaysSolid()
    {
        var mesh = MeshReader.ReadStl(BinaryStl(3, "solid exported by CAD"));
        Assert.Equal(3, mesh.TriangleCount);
        Assert.Equal(9, mesh.VertexCount);
        Assert.Equal(mesh.Positions.Length, mesh.Normals.Length);
    }

    [Fact]
    public void AsciiStl_IsRead_AndCentredInAUnitBox()
    {
        var sb = new StringBuilder("solid part\n facet normal 0 0 1\n  outer loop\n");
        foreach (var v in Tri) sb.Append(CultureInfo.InvariantCulture, $"   vertex {v[0]} {v[1]} {v[2]}\n");
        sb.Append("  endloop\n endfacet\nendsolid part\n");
        var mesh = MeshReader.ReadStl(Encoding.ASCII.GetBytes(sb.ToString()));

        Assert.Equal(1, mesh.TriangleCount);
        var xs = Enumerable.Range(0, mesh.VertexCount).Select(i => mesh.Positions[i * 3]).ToArray();
        var ys = Enumerable.Range(0, mesh.VertexCount).Select(i => mesh.Positions[i * 3 + 1]).ToArray();
        var zs = Enumerable.Range(0, mesh.VertexCount).Select(i => mesh.Positions[i * 3 + 2]).ToArray();
        // Largest side (20 along STL Y, which becomes depth: Z up → Y up) is 1 after scaling
        float largest = new[] { xs.Max() - xs.Min(), ys.Max() - ys.Min(), zs.Max() - zs.Min() }.Max();
        Assert.Equal(1f, largest, 3);
        Assert.Equal(0f, (xs.Max() + xs.Min()) / 2, 3);
    }

    [Fact]
    public void DamagedStl_IsRejected()
    {
        Assert.Throws<MeshNotSupportedException>(() => MeshReader.ReadStl(new byte[100]));
    }

    private static byte[] Glb(object json, byte[] bin)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(json);
        int jsonPad = (4 - jsonBytes.Length % 4) % 4, binPad = (4 - bin.Length % 4) % 4;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x46546C67u); w.Write(2u); w.Write(0u);
        w.Write((uint)(jsonBytes.Length + jsonPad)); w.Write(0x4E4F534Au); w.Write(jsonBytes); for (int i = 0; i < jsonPad; i++) w.Write((byte)' ');
        w.Write((uint)(bin.Length + binPad)); w.Write(0x004E4942u); w.Write(bin); for (int i = 0; i < binPad; i++) w.Write((byte)0);
        ms.Position = 8; w.Write((uint)ms.Length);
        return ms.ToArray();
    }

    private static (object json, byte[] bin) Triangle(int indexComponentType, object? extra = null)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        foreach (var v in Tri) { w.Write(v[0]); w.Write(v[1]); w.Write(v[2]); }
        int idxOffset = (int)ms.Length;
        foreach (var i in new[] { 0, 1, 2 })
        {
            if (indexComponentType == 5123) w.Write((ushort)i); else w.Write((uint)i);
        }
        int idxLen = (int)ms.Length - idxOffset;
        var json = new Dictionary<string, object>
        {
            ["asset"] = new { version = "2.0" },
            ["scenes"] = new[] { new { nodes = new[] { 0 } } },
            ["nodes"] = new[] { new { mesh = 0, translation = new[] { 5f, 0f, 0f } } },
            ["meshes"] = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 }, indices = 1, material = 0 } } } },
            ["materials"] = new[] { new { pbrMetallicRoughness = new { baseColorFactor = new[] { 1f, 0f, 0f, 1f } } } },
            ["accessors"] = new object[]
            {
                new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3" },
                new { bufferView = 1, componentType = indexComponentType, count = 3, type = "SCALAR" }
            },
            ["bufferViews"] = new object[]
            {
                new { buffer = 0, byteOffset = 0, byteLength = 36 },
                new { buffer = 0, byteOffset = idxOffset, byteLength = idxLen }
            },
            ["buffers"] = new[] { new { byteLength = (int)ms.Length } }
        };
        if (extra is not null) json["extensionsRequired"] = extra;
        return (json, ms.ToArray());
    }

    [Theory]
    [InlineData(5123)] // uint16 indices
    [InlineData(5125)] // uint32 indices
    public void Glb_ReadsIndexedTriangles_AndTheMaterialColour(int indexType)
    {
        var (json, bin) = Triangle(indexType);
        var mesh = MeshReader.ReadGlb(Glb(json, bin));

        Assert.Equal(1, mesh.TriangleCount);
        Assert.Equal(new System.Numerics.Vector4(1, 0, 0, 1), mesh.BaseColor);
        // No normals in the file → flat normals pointing along +Z for this triangle
        Assert.Equal(1f, mesh.Normals[2], 3);
    }

    [Fact]
    public void Glb_WithCompressionExtension_GoesToTheFullPreview()
    {
        var (json, bin) = Triangle(5123, new[] { "KHR_draco_mesh_compression" });
        var ex = Assert.Throws<MeshNotSupportedException>(() => MeshReader.ReadGlb(Glb(json, bin)));
        Assert.Contains("compression", ex.Message);
    }

    [Theory]
    [InlineData(".stl", 1_000_000L, false, true)]
    [InlineData(".GLB", 5_000_000L, false, true)]
    [InlineData(".stl", 25L * 1024 * 1024, false, false)] // too big: full preview only
    [InlineData(".step", 1_000L, false, false)]
    [InlineData(".gltf", 1_000L, false, true)]
    [InlineData(".obj", 1_000L, false, true)]
    [InlineData(".3mf", 1_000L, false, true)]
    [InlineData(".stl", null, false, false)]
    [InlineData(".stl", 1_000L, true, false)]
    public void PeekButton_ShowsOnlyForSmallMeshFiles(string ext, long? size, bool isDir, bool expected)
    {
        var result = new SearchResult { Name = "x" + ext, Extension = ext, Size = size, IsDirectory = isDir };
        Assert.Equal(expected, result.CanPeek3D);
    }
}
