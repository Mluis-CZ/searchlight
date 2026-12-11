using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Searchlight.Core.Preview;

/// <summary>
/// A triangle mesh ready for the native 3D peek: interleaved-free arrays, centred on the origin
/// and scaled so its largest side is 1. Indices always 32-bit.
/// </summary>
public sealed class MeshData
{
    public required float[] Positions { get; init; }
    public required float[] Normals { get; init; }
    public required uint[] Indices { get; init; }
    /// <summary>Base colour (linear RGBA) from the file, when it has one.</summary>
    public Vector4? BaseColor { get; init; }

    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
}

/// <summary>Why a file can't go in the quick peek (the full preview still opens it).</summary>
public sealed class MeshNotSupportedException(string message) : Exception(message);

/// <summary>
/// Small, dependency-free readers for the quick 3D peek: STL (binary and ASCII) and GLB
/// (embedded binary buffer only). Anything else — glTF with external files, Draco or meshopt
/// compression, STEP — stays in the full three.js preview.
/// </summary>
public static class MeshReader
{
    /// <summary>Files above this are never read for the peek (checked from the index before opening).</summary>
    public const long MaxPeekBytes = 20L * 1024 * 1024;

    /// <summary>Keeps the composition mesh light; bigger models go to the full preview.</summary>
    public const int MaxTriangles = 1_500_000;

    public static bool IsPeekableExtension(string? extension) =>
        (extension?.ToLowerInvariant()) is ".stl" or ".glb";

    public static bool CanPeek(string? extension, long? size, bool isDirectory) =>
        !isDirectory && IsPeekableExtension(extension) && size is > 0 and <= MaxPeekBytes;

    public static MeshData Read(Stream stream, string extension)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        return extension.ToLowerInvariant() switch
        {
            ".stl" => ReadStl(bytes),
            ".glb" => ReadGlb(bytes),
            _ => throw new MeshNotSupportedException("Not a 3D format the quick peek reads")
        };
    }

    // ---------------- STL ----------------

    public static MeshData ReadStl(ReadOnlySpan<byte> data)
    {
        // Binary STL: 80-byte header, uint32 count, 50 bytes per triangle. Some binary files start
        // with "solid" too, so trust the size check first.
        if (data.Length >= 84)
        {
            uint count = BitConverter.ToUInt32(data.Slice(80, 4));
            if (count > 0 && 84L + count * 50L == data.Length)
            {
                return ReadBinaryStl(data, (int)count);
            }
        }

        var head = Encoding.ASCII.GetString(data[..Math.Min(data.Length, 256)]).TrimStart();
        if (head.StartsWith("solid", StringComparison.OrdinalIgnoreCase))
        {
            return ReadAsciiStl(Encoding.ASCII.GetString(data));
        }
        throw new MeshNotSupportedException("The STL file is damaged or empty");
    }

    private static MeshData ReadBinaryStl(ReadOnlySpan<byte> data, int count)
    {
        if (count > MaxTriangles)
        {
            throw new MeshNotSupportedException("Too many triangles for the quick peek");
        }
        var pos = new float[count * 9];
        int o = 0;
        for (int t = 0; t < count; t++)
        {
            var tri = data.Slice(84 + t * 50, 50);
            for (int k = 0; k < 9; k++)
            {
                pos[o++] = BitConverter.ToSingle(tri.Slice(12 + k * 4, 4));
            }
        }
        return Finish(ZUpToYUp(pos), null, null, null);
    }

    private static MeshData ReadAsciiStl(string text)
    {
        var pos = new List<float>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                continue;
            }
            for (int k = 1; k <= 3; k++)
            {
                pos.Add(float.Parse(parts[k], NumberStyles.Float, CultureInfo.InvariantCulture));
            }
        }
        if (pos.Count < 9 || pos.Count % 9 != 0)
        {
            throw new MeshNotSupportedException("The STL file is damaged or empty");
        }
        if (pos.Count / 9 > MaxTriangles)
        {
            throw new MeshNotSupportedException("Too many triangles for the quick peek");
        }
        return Finish(ZUpToYUp(pos.ToArray()), null, null, null);
    }

    /// <summary>CAD exports STL with Z up; the peek (like glTF) uses Y up.</summary>
    private static float[] ZUpToYUp(float[] p)
    {
        for (int i = 0; i < p.Length; i += 3)
        {
            float y = p[i + 1];
            p[i + 1] = p[i + 2];
            p[i + 2] = -y;
        }
        return p;
    }

    // ---------------- GLB ----------------

    public static MeshData ReadGlb(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20 || BitConverter.ToUInt32(data[..4]) != 0x46546C67) // "glTF"
        {
            throw new MeshNotSupportedException("Not a GLB file");
        }
        int offset = 12;
        ReadOnlySpan<byte> json = default, bin = default;
        while (offset + 8 <= data.Length)
        {
            int len = (int)BitConverter.ToUInt32(data.Slice(offset, 4));
            uint type = BitConverter.ToUInt32(data.Slice(offset + 4, 4));
            if (offset + 8 + len > data.Length)
            {
                break;
            }
            var chunk = data.Slice(offset + 8, len);
            if (type == 0x4E4F534A) json = chunk;        // JSON
            else if (type == 0x004E4942) bin = chunk;    // BIN
            offset += 8 + len;
        }
        if (json.IsEmpty)
        {
            throw new MeshNotSupportedException("Not a GLB file");
        }

        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;
        foreach (var listName in new[] { "extensionsRequired" })
        {
            if (root.TryGetProperty(listName, out var req) && req.GetArrayLength() > 0)
            {
                // Draco / meshopt / quantized geometry need decoders the peek doesn't carry
                throw new MeshNotSupportedException("This model uses compression the quick peek can't read");
            }
        }

        var gltf = new Gltf(root, bin.ToArray());
        var positions = new List<float>();
        var normals = new List<float>();
        var indices = new List<uint>();
        bool allNormals = true;
        Vector4? color = null;

        void Visit(int nodeIndex, Matrix4x4 parent, int depth)
        {
            if (depth > 64) return;
            var node = gltf.Nodes[nodeIndex];
            var world = Gltf.LocalMatrix(node) * parent;
            if (node.TryGetProperty("mesh", out var meshIdx))
            {
                var mesh = gltf.Meshes[meshIdx.GetInt32()];
                foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
                {
                    if (prim.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4)
                    {
                        continue; // lines / points: nothing to shade
                    }
                    var attrs = prim.GetProperty("attributes");
                    if (!attrs.TryGetProperty("POSITION", out var posAcc))
                    {
                        continue;
                    }
                    uint baseVertex = (uint)(positions.Count / 3);
                    var p = gltf.ReadVec3(posAcc.GetInt32());
                    var n = attrs.TryGetProperty("NORMAL", out var nAcc) ? gltf.ReadVec3(nAcc.GetInt32()) : null;
                    if (n is null) allNormals = false;
                    Matrix4x4.Invert(world, out var inv);
                    var normalMatrix = Matrix4x4.Transpose(inv);
                    for (int i = 0; i < p.Length; i++)
                    {
                        var v = Vector3.Transform(p[i], world);
                        positions.Add(v.X); positions.Add(v.Y); positions.Add(v.Z);
                        var nn = n is null ? Vector3.Zero : Vector3.Normalize(Vector3.TransformNormal(n[i], normalMatrix));
                        normals.Add(nn.X); normals.Add(nn.Y); normals.Add(nn.Z);
                    }
                    if (prim.TryGetProperty("indices", out var idxAcc))
                    {
                        foreach (var ix in gltf.ReadIndices(idxAcc.GetInt32()))
                        {
                            indices.Add(baseVertex + ix);
                        }
                    }
                    else
                    {
                        for (uint i = 0; i < p.Length; i++) indices.Add(baseVertex + i);
                    }
                    color ??= gltf.BaseColor(prim);
                    if (indices.Count / 3 > MaxTriangles)
                    {
                        throw new MeshNotSupportedException("Too many triangles for the quick peek");
                    }
                }
            }
            if (node.TryGetProperty("children", out var children))
            {
                foreach (var c in children.EnumerateArray()) Visit(c.GetInt32(), world, depth + 1);
            }
        }

        foreach (var n in gltf.SceneRoots()) Visit(n, Matrix4x4.Identity, 0);
        if (indices.Count < 3)
        {
            throw new MeshNotSupportedException("The model has no triangles");
        }
        return Finish(positions.ToArray(), allNormals ? normals.ToArray() : null, indices.ToArray(), color);
    }

    private sealed class Gltf(JsonElement root, byte[] bin)
    {
        public JsonElement[] Nodes { get; } = Array(root, "nodes");
        public JsonElement[] Meshes { get; } = Array(root, "meshes");
        private readonly JsonElement[] _accessors = Array(root, "accessors");
        private readonly JsonElement[] _views = Array(root, "bufferViews");
        private readonly JsonElement[] _materials = Array(root, "materials");

        private static JsonElement[] Array(JsonElement root, string name) =>
            root.TryGetProperty(name, out var a) ? a.EnumerateArray().ToArray() : [];

        public IEnumerable<int> SceneRoots()
        {
            if (root.TryGetProperty("scenes", out var scenes) && scenes.GetArrayLength() > 0)
            {
                int s = root.TryGetProperty("scene", out var si) ? si.GetInt32() : 0;
                if (scenes[s].TryGetProperty("nodes", out var nodes))
                {
                    return nodes.EnumerateArray().Select(n => n.GetInt32()).ToList();
                }
            }
            // No scene: every node that is nobody's child
            var children = Nodes.SelectMany(n => n.TryGetProperty("children", out var c) ? c.EnumerateArray().Select(x => x.GetInt32()) : []).ToHashSet();
            return Enumerable.Range(0, Nodes.Length).Where(i => !children.Contains(i)).ToList();
        }

        public static Matrix4x4 LocalMatrix(JsonElement node)
        {
            if (node.TryGetProperty("matrix", out var m))
            {
                var f = m.EnumerateArray().Select(x => x.GetSingle()).ToArray();
                // glTF is column-major with column vectors; System.Numerics uses row vectors → same memory order
                return new Matrix4x4(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12], f[13], f[14], f[15]);
            }
            var s = node.TryGetProperty("scale", out var sc) ? Vec3(sc) : Vector3.One;
            var r = node.TryGetProperty("rotation", out var ro)
                ? new Quaternion(ro[0].GetSingle(), ro[1].GetSingle(), ro[2].GetSingle(), ro[3].GetSingle())
                : Quaternion.Identity;
            var t = node.TryGetProperty("translation", out var tr) ? Vec3(tr) : Vector3.Zero;
            return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
        }

        private static Vector3 Vec3(JsonElement a) => new(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle());

        private (byte[] data, int start, int stride, int count, int componentType, string type) Accessor(int index)
        {
            var acc = _accessors[index];
            if (!acc.TryGetProperty("bufferView", out var bvIdx))
            {
                throw new MeshNotSupportedException("The model uses sparse data the quick peek can't read");
            }
            var bv = _views[bvIdx.GetInt32()];
            if (bv.TryGetProperty("buffer", out var b) && b.GetInt32() != 0)
            {
                throw new MeshNotSupportedException("The model keeps its data in other files");
            }
            int start = (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0)
                      + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            int stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 0;
            return (bin, start, stride, acc.GetProperty("count").GetInt32(),
                    acc.GetProperty("componentType").GetInt32(), acc.GetProperty("type").GetString() ?? "");
        }

        public Vector3[] ReadVec3(int index)
        {
            var (data, start, stride, count, ct, type) = Accessor(index);
            if (type != "VEC3" || ct != 5126)
            {
                throw new MeshNotSupportedException("The model uses compressed geometry");
            }
            if (stride == 0) stride = 12;
            if (start + (long)stride * (count - 1) + 12 > data.Length)
            {
                throw new MeshNotSupportedException("The GLB file is damaged");
            }
            var result = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                int o = start + i * stride;
                result[i] = new Vector3(BitConverter.ToSingle(data, o), BitConverter.ToSingle(data, o + 4), BitConverter.ToSingle(data, o + 8));
            }
            return result;
        }

        public uint[] ReadIndices(int index)
        {
            var (data, start, stride, count, ct, _) = Accessor(index);
            int size = ct switch { 5121 => 1, 5123 => 2, 5125 => 4, _ => throw new MeshNotSupportedException("The GLB file is damaged") };
            if (stride == 0) stride = size;
            if (start + (long)stride * (count - 1) + size > data.Length)
            {
                throw new MeshNotSupportedException("The GLB file is damaged");
            }
            var result = new uint[count];
            for (int i = 0; i < count; i++)
            {
                int o = start + i * stride;
                result[i] = size switch { 1 => data[o], 2 => BitConverter.ToUInt16(data, o), _ => BitConverter.ToUInt32(data, o) };
            }
            return result;
        }

        public Vector4? BaseColor(JsonElement prim)
        {
            if (!prim.TryGetProperty("material", out var mi) || mi.GetInt32() >= _materials.Length) return null;
            var mat = _materials[mi.GetInt32()];
            if (mat.TryGetProperty("pbrMetallicRoughness", out var pbr) && pbr.TryGetProperty("baseColorFactor", out var c))
            {
                return new Vector4(c[0].GetSingle(), c[1].GetSingle(), c[2].GetSingle(), c[3].GetSingle());
            }
            return null;
        }
    }

    // ---------------- shared ----------------

    /// <summary>
    /// Centre and scale to a unit box; build indices for triangle soup and flat normals where the file has none.
    /// </summary>
    private static MeshData Finish(float[] positions, float[]? normals, uint[]? indices, Vector4? color)
    {
        if (indices is null)
        {
            indices = new uint[positions.Length / 3];
            for (uint i = 0; i < indices.Length; i++) indices[i] = i;
        }
        uint vertexCount = (uint)(positions.Length / 3);
        foreach (var ix in indices)
        {
            if (ix >= vertexCount) throw new MeshNotSupportedException("The 3D file is damaged");
        }

        if (normals is null)
        {
            // Flat shading: split vertices per triangle so each face gets its own normal
            var flatPos = new float[indices.Length * 3];
            var flatNorm = new float[indices.Length * 3];
            for (int t = 0; t < indices.Length; t += 3)
            {
                var a = V(positions, indices[t]); var b = V(positions, indices[t + 1]); var c = V(positions, indices[t + 2]);
                var n = Vector3.Cross(b - a, c - a);
                n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitZ;
                Put(flatPos, t, a); Put(flatPos, t + 1, b); Put(flatPos, t + 2, c);
                Put(flatNorm, t, n); Put(flatNorm, t + 1, n); Put(flatNorm, t + 2, n);
            }
            positions = flatPos;
            normals = flatNorm;
            indices = new uint[indices.Length];
            for (uint i = 0; i < indices.Length; i++) indices[i] = i;
        }

        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        for (int i = 0; i < positions.Length; i += 3)
        {
            var v = new Vector3(positions[i], positions[i + 1], positions[i + 2]);
            min = Vector3.Min(min, v); max = Vector3.Max(max, v);
        }
        var center = (min + max) / 2;
        var extent = max - min;
        float largest = MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z));
        float scale = largest > 0 && float.IsFinite(largest) ? 1f / largest : 1f;
        for (int i = 0; i < positions.Length; i += 3)
        {
            positions[i] = (positions[i] - center.X) * scale;
            positions[i + 1] = (positions[i + 1] - center.Y) * scale;
            positions[i + 2] = (positions[i + 2] - center.Z) * scale;
        }

        return new MeshData { Positions = positions, Normals = normals, Indices = indices, BaseColor = color };

        static Vector3 V(float[] p, uint i) => new(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
        static void Put(float[] arr, int i, Vector3 v) { arr[i * 3] = v.X; arr[i * 3 + 1] = v.Y; arr[i * 3 + 2] = v.Z; }
    }
}
