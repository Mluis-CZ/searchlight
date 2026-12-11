using System.Globalization;
using System.IO.Compression;
using System.Xml;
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
/// Small, dependency-free readers for the quick 3D peek: STL (binary and ASCII), GLB, glTF (data
/// URI or one .bin beside it), OBJ, PLY and 3MF. Draco or meshopt compression and STEP stay in the
/// full three.js preview.
/// </summary>
public static class MeshReader
{
    /// <summary>Files above this are never read for the peek (checked from the index before opening).</summary>
    public const long MaxPeekBytes = 20L * 1024 * 1024;

    /// <summary>Keeps the composition mesh light; bigger models go to the full preview.</summary>
    public const int MaxTriangles = 1_500_000;

    public static bool IsPeekableExtension(string? extension) =>
        (extension?.ToLowerInvariant()) is ".stl" or ".glb" or ".gltf" or ".obj" or ".ply" or ".3mf";

    public static bool CanPeek(string? extension, long? size, bool isDirectory) =>
        !isDirectory && IsPeekableExtension(extension) && size is > 0 and <= MaxPeekBytes;

    /// <param name="sourcePath">The file's path, so a .gltf can find the .bin next to it.</param>
    public static MeshData Read(Stream stream, string extension, string? sourcePath = null)
    {
        if (string.Equals(extension, ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return Read3mf(stream);
        }
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        return extension.ToLowerInvariant() switch
        {
            ".stl" => ReadStl(bytes),
            ".glb" => ReadGlb(bytes),
            ".gltf" => ReadGltf(bytes, sourcePath is null ? null : Path.GetDirectoryName(sourcePath)),
            ".obj" => ReadObj(bytes),
            ".ply" => ReadPly(bytes),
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

        var binBytes = bin.ToArray();
        return ReadGltfScene(json.ToArray(), _ => binBytes);
    }

    // ---------------- glTF (JSON) ----------------

    /// <summary>A .gltf: buffer 0 is a base64 data URI or one file in the same folder (never elsewhere).</summary>
    public static MeshData ReadGltf(ReadOnlySpan<byte> data, string? folder)
    {
        return ReadGltfScene(data.ToArray(), root =>
        {
            if (!root.TryGetProperty("buffers", out var buffers) || buffers.GetArrayLength() == 0
                || !buffers[0].TryGetProperty("uri", out var uriEl) || uriEl.GetString() is not { Length: > 0 } uri)
            {
                return [];
            }
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = uri.IndexOf(',');
                if (comma < 0 || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                {
                    throw new MeshNotSupportedException("The model keeps its data in other files");
                }
                return Convert.FromBase64String(uri[(comma + 1)..]);
            }
            var name = Uri.UnescapeDataString(uri);
            if (folder is null || name.IndexOfAny(['/', '\\', ':']) >= 0 || name is "." or "..")
            {
                throw new MeshNotSupportedException("The model keeps its data in other files");
            }
            var file = new FileInfo(Path.Combine(folder, name));
            if (!file.Exists || file.Length > MaxPeekBytes)
            {
                throw new MeshNotSupportedException("The model keeps its data in other files");
            }
            return File.ReadAllBytes(file.FullName);
        });
    }

    private static MeshData ReadGltfScene(byte[] json, Func<JsonElement, byte[]> loadBuffer)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        foreach (var listName in new[] { "extensionsRequired" })
        {
            if (root.TryGetProperty(listName, out var req) && req.GetArrayLength() > 0)
            {
                // Draco / meshopt / quantized geometry need decoders the peek doesn't carry
                throw new MeshNotSupportedException("This model uses compression the quick peek can't read");
            }
        }

        var gltf = new Gltf(root, loadBuffer(root));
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

    // ---------------- OBJ ----------------

    /// <summary>Wavefront OBJ: "v" and "f" lines (polygons as fans, negative indices allowed).</summary>
    public static MeshData ReadObj(ReadOnlySpan<byte> data)
    {
        var text = Encoding.UTF8.GetString(data);
        var verts = new List<float>();
        var faces = new List<uint>();
        var poly = new List<uint>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.AsSpan().Trim();
            if (line.Length < 2)
            {
                continue;
            }
            if (line[0] == 'v' && line[1] is ' ' or '\t')
            {
                var parts = line[2..].ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3)
                {
                    throw new MeshNotSupportedException("The OBJ file is damaged");
                }
                for (int k = 0; k < 3; k++)
                {
                    verts.Add(float.Parse(parts[k], NumberStyles.Float, CultureInfo.InvariantCulture));
                }
            }
            else if (line[0] == 'f' && line[1] is ' ' or '\t')
            {
                poly.Clear();
                int count = verts.Count / 3;
                foreach (var token in line[2..].ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    var slash = token.IndexOf('/');
                    int i = int.Parse(slash < 0 ? token : token[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture);
                    int ix = i > 0 ? i - 1 : count + i;
                    if (ix < 0 || ix >= count)
                    {
                        throw new MeshNotSupportedException("The OBJ file is damaged");
                    }
                    poly.Add((uint)ix);
                }
                for (int k = 1; k + 1 < poly.Count; k++)
                {
                    faces.Add(poly[0]); faces.Add(poly[k]); faces.Add(poly[k + 1]);
                }
                if (faces.Count / 3 > MaxTriangles)
                {
                    throw new MeshNotSupportedException("Too many triangles for the quick peek");
                }
            }
        }
        if (faces.Count < 3)
        {
            throw new MeshNotSupportedException("The model has no triangles");
        }
        return Finish(verts.ToArray(), null, faces.ToArray(), null);
    }

    // ---------------- PLY ----------------

    /// <summary>PLY (ASCII or binary): vertex x/y/z and the face index lists; other elements skipped.</summary>
    public static MeshData ReadPly(ReadOnlySpan<byte> data)
    {
        int headerEnd = data.IndexOf("end_header"u8);
        if (data.Length < 3 || !data[..3].SequenceEqual("ply"u8) || headerEnd < 0)
        {
            throw new MeshNotSupportedException("Not a PLY file");
        }
        int bodyStart = data[headerEnd..].IndexOf((byte)'\n');
        if (bodyStart < 0)
        {
            throw new MeshNotSupportedException("The PLY file is damaged");
        }
        bodyStart += headerEnd + 1;

        string format = "";
        var elements = new List<(string Name, int Count, List<(string Name, string Type, string? CountType)> Props)>();
        foreach (var raw in Encoding.ASCII.GetString(data[..headerEnd]).Split('\n'))
        {
            var p = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            switch (p[0])
            {
                case "format" when p.Length > 1:
                    format = p[1];
                    break;
                case "element" when p.Length > 2:
                    elements.Add((p[1], int.Parse(p[2], CultureInfo.InvariantCulture), []));
                    break;
                case "property" when elements.Count > 0 && p.Length > 2:
                    if (p[1] == "list" && p.Length > 4)
                        elements[^1].Props.Add((p[4], p[3], p[2]));
                    else
                        elements[^1].Props.Add((p[2], p[1], null));
                    break;
            }
        }

        var verts = new List<float>();
        var faces = new List<uint>();
        if (format == "ascii")
        {
            var tokens = Encoding.ASCII.GetString(data[bodyStart..]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int t = 0;
            double Next() => t < tokens.Length ? double.Parse(tokens[t++], NumberStyles.Float, CultureInfo.InvariantCulture)
                                               : throw new MeshNotSupportedException("The PLY file is damaged");
            foreach (var el in elements)
            {
                for (int i = 0; i < el.Count; i++)
                {
                    ReadPlyItem(el, Next, verts, faces);
                }
            }
        }
        else if (format is "binary_little_endian" or "binary_big_endian")
        {
            bool big = format == "binary_big_endian";
            var body = data[bodyStart..].ToArray();
            int o = 0;
            double Read(string type)
            {
                int size = type switch
                {
                    "char" or "uchar" or "int8" or "uint8" => 1,
                    "short" or "ushort" or "int16" or "uint16" => 2,
                    "int" or "uint" or "float" or "int32" or "uint32" or "float32" => 4,
                    "double" or "float64" => 8,
                    _ => throw new MeshNotSupportedException("The PLY file is damaged")
                };
                if (o + size > body.Length) throw new MeshNotSupportedException("The PLY file is damaged");
                var span = body.AsSpan(o, size);
                o += size;
                if (big && size > 1)
                {
                    var tmp = span.ToArray(); System.Array.Reverse(tmp); span = tmp;
                }
                return type switch
                {
                    "char" or "int8" => (sbyte)span[0],
                    "uchar" or "uint8" => span[0],
                    "short" or "int16" => BitConverter.ToInt16(span),
                    "ushort" or "uint16" => BitConverter.ToUInt16(span),
                    "int" or "int32" => BitConverter.ToInt32(span),
                    "uint" or "uint32" => BitConverter.ToUInt32(span),
                    "float" or "float32" => BitConverter.ToSingle(span),
                    _ => BitConverter.ToDouble(span)
                };
            }
            foreach (var el in elements)
            {
                for (int i = 0; i < el.Count; i++)
                {
                    ReadPlyItem(el, null, verts, faces, Read);
                }
            }
        }
        else
        {
            throw new MeshNotSupportedException("The PLY file is damaged");
        }
        if (faces.Count < 3)
        {
            throw new MeshNotSupportedException("The model has no triangles (point clouds aren't shown)");
        }
        return Finish(verts.ToArray(), null, faces.ToArray(), null);
    }

    private static void ReadPlyItem((string Name, int Count, List<(string Name, string Type, string? CountType)> Props) el,
        Func<double>? nextAscii, List<float> verts, List<uint> faces, Func<string, double>? readBinary = null)
    {
        double Value(string type) => readBinary is null ? nextAscii!() : readBinary(type);
        float x = 0, y = 0, z = 0;
        foreach (var prop in el.Props)
        {
            if (prop.CountType is { } countType)
            {
                int n = (int)Value(countType);
                if (n < 0 || n > 1024) throw new MeshNotSupportedException("The PLY file is damaged");
                var poly = new uint[n];
                for (int k = 0; k < n; k++) poly[k] = (uint)Value(prop.Type);
                if (el.Name == "face" && prop.Name is "vertex_indices" or "vertex_index")
                {
                    for (int k = 1; k + 1 < n; k++) { faces.Add(poly[0]); faces.Add(poly[k]); faces.Add(poly[k + 1]); }
                    if (faces.Count / 3 > MaxTriangles) throw new MeshNotSupportedException("Too many triangles for the quick peek");
                }
                continue;
            }
            var v = (float)Value(prop.Type);
            if (el.Name == "vertex")
            {
                if (prop.Name == "x") x = v; else if (prop.Name == "y") y = v; else if (prop.Name == "z") z = v;
            }
        }
        if (el.Name == "vertex")
        {
            verts.Add(x); verts.Add(y); verts.Add(z);
        }
    }

    // ---------------- 3MF ----------------

    /// <summary>3MF: the main model part's meshes, placed by build items and components (Z up).</summary>
    public static MeshData Read3mf(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var entry = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("3D/", StringComparison.OrdinalIgnoreCase)
                                                    && e.FullName.EndsWith(".model", StringComparison.OrdinalIgnoreCase))
                    ?? throw new MeshNotSupportedException("The 3MF file has no model");
        if (entry.Length > 512L * 1024 * 1024)
        {
            throw new MeshNotSupportedException("The file is too big for the quick peek");
        }

        var meshes = new Dictionary<string, (List<float> V, List<uint> T)>();
        var components = new Dictionary<string, List<(string Id, Matrix4x4 M)>>();
        var items = new List<(string Id, Matrix4x4 M)>();
        string? current = null;
        using (var xml = XmlReader.Create(entry.Open(), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true }))
        {
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                switch (xml.LocalName)
                {
                    case "object":
                        current = xml.GetAttribute("id");
                        break;
                    case "vertex" when current is not null:
                        var m = Mesh(current);
                        m.V.Add(F(xml, "x")); m.V.Add(F(xml, "y")); m.V.Add(F(xml, "z"));
                        break;
                    case "triangle" when current is not null:
                        var t = Mesh(current);
                        t.T.Add(U(xml, "v1")); t.T.Add(U(xml, "v2")); t.T.Add(U(xml, "v3"));
                        if (t.T.Count / 3 > MaxTriangles) throw new MeshNotSupportedException("Too many triangles for the quick peek");
                        break;
                    case "component" when current is not null && xml.GetAttribute("objectid") is { } cid && xml.GetAttribute("path") is null:
                        if (!components.TryGetValue(current, out var list)) components[current] = list = [];
                        list.Add((cid, Transform(xml.GetAttribute("transform"))));
                        break;
                    case "item" when xml.GetAttribute("objectid") is { } iid:
                        items.Add((iid, Transform(xml.GetAttribute("transform"))));
                        break;
                }
            }
        }

        var positions = new List<float>();
        var indices = new List<uint>();
        void Place(string id, Matrix4x4 world, int depth)
        {
            if (depth > 16) return;
            if (meshes.TryGetValue(id, out var mesh))
            {
                uint baseVertex = (uint)(positions.Count / 3);
                int vc = mesh.V.Count / 3;
                for (int i = 0; i < mesh.V.Count; i += 3)
                {
                    var v = Vector3.Transform(new Vector3(mesh.V[i], mesh.V[i + 1], mesh.V[i + 2]), world);
                    positions.Add(v.X); positions.Add(v.Y); positions.Add(v.Z);
                }
                foreach (var ix in mesh.T)
                {
                    if (ix >= vc) throw new MeshNotSupportedException("The 3D file is damaged");
                    indices.Add(baseVertex + ix);
                }
                if (indices.Count / 3 > MaxTriangles) throw new MeshNotSupportedException("Too many triangles for the quick peek");
            }
            if (components.TryGetValue(id, out var parts))
            {
                foreach (var (cid, m) in parts) Place(cid, m * world, depth + 1);
            }
        }
        if (items.Count == 0)
        {
            foreach (var id in meshes.Keys) Place(id, Matrix4x4.Identity, 0);
        }
        foreach (var (id, m) in items) Place(id, m, 0);
        if (indices.Count < 3)
        {
            throw new MeshNotSupportedException("The model has no triangles");
        }
        return Finish(ZUpToYUp(positions.ToArray()), null, indices.ToArray(), null);

        (List<float> V, List<uint> T) Mesh(string id)
        {
            if (!meshes.TryGetValue(id, out var m)) meshes[id] = m = ([], []);
            return m;
        }
        static float F(XmlReader r, string name) =>
            float.Parse(r.GetAttribute(name) ?? throw new MeshNotSupportedException("The 3MF file is damaged"), NumberStyles.Float, CultureInfo.InvariantCulture);
        static uint U(XmlReader r, string name) =>
            uint.Parse(r.GetAttribute(name) ?? throw new MeshNotSupportedException("The 3MF file is damaged"), NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    /// <summary>3MF transform: 12 numbers m00 m01 m02 m10 … m32 (row vectors, like System.Numerics).</summary>
    private static Matrix4x4 Transform(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Matrix4x4.Identity;
        var f = value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => float.Parse(x, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        if (f.Length != 12) throw new MeshNotSupportedException("The 3MF file is damaged");
        return new Matrix4x4(f[0], f[1], f[2], 0, f[3], f[4], f[5], 0, f[6], f[7], f[8], 0, f[9], f[10], f[11], 1);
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
