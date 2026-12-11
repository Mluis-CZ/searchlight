using System.Globalization;
using System.Numerics;
using System.Text;

namespace Searchlight.Core.Preview;

/// <summary>
/// Turns an ASCII DXF into a plain SVG for the quick peek: the model-space lines, polylines,
/// circles, arcs, ellipses and splines (as their points), with block references (INSERT) followed
/// a few levels deep. Everything is flattened to one path in drawing coordinates, Y flipped.
/// No text, hatches or dimensions: the full preview draws the whole drawing.
/// </summary>
public static class DxfSvgConverter
{
    public const long MaxPeekBytes = 30L * 1024 * 1024;

    /// <summary>Line segments drawn at most; more would make the SVG slow to rasterize.</summary>
    public const int MaxSegments = 300_000;

    private const int MaxInsertDepth = 8;

    public static bool IsDxf(string? extension) => string.Equals(extension, ".dxf", StringComparison.OrdinalIgnoreCase);

    private sealed record Entity(string Type, List<(int Code, string Value)> Groups)
    {
        public double D(int code, double fallback = 0)
        {
            foreach (var (c, v) in Groups)
            {
                if (c == code && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    return d;
                }
            }
            return fallback;
        }

        public string? S(int code)
        {
            foreach (var (c, v) in Groups)
            {
                if (c == code) return v;
            }
            return null;
        }

        public List<Vector2> Points()
        {
            var list = new List<Vector2>();
            double? x = null;
            foreach (var (c, v) in Groups)
            {
                if (c == 10) x = Parse(v);
                else if (c == 20 && x is { } px) { list.Add(new Vector2((float)px, (float)Parse(v))); x = null; }
            }
            return list;
        }
    }

    private sealed record Block(Vector2 Base, List<Entity> Entities);

    /// <summary>The SVG text, or throws <see cref="MeshNotSupportedException"/> with a reason the peek shows.</summary>
    public static string Convert(Stream stream)
    {
        var groups = ReadGroups(stream);
        var blocks = new Dictionary<string, Block>(StringComparer.OrdinalIgnoreCase);
        var model = new List<Entity>();

        int i = 0;
        while (i < groups.Count)
        {
            if (groups[i] is (0, "SECTION") && i + 1 < groups.Count && groups[i + 1].Code == 2)
            {
                var name = groups[i + 1].Value;
                i += 2;
                if (name == "ENTITIES")
                {
                    i = ReadEntities(groups, i, model, "ENDSEC");
                }
                else if (name == "BLOCKS")
                {
                    i = ReadBlocks(groups, i, blocks);
                }
                continue;
            }
            i++;
        }

        var segments = new List<(Vector2 A, Vector2 B)>();
        Draw(model, Matrix3x2.Identity, blocks, segments, 0);
        if (segments.Count == 0)
        {
            throw new MeshNotSupportedException("The drawing has nothing the quick peek can draw");
        }
        return ToSvg(segments);
    }

    // ---------------- reading ----------------

    private static List<(int Code, string Value)> ReadGroups(Stream stream)
    {
        var head = new byte[22];
        int n = stream.Read(head, 0, head.Length);
        if (n >= 18 && Encoding.ASCII.GetString(head, 0, 18) == "AutoCAD Binary DXF")
        {
            throw new MeshNotSupportedException("Binary DXF files open in the full preview");
        }
        stream.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: true);
        var groups = new List<(int, string)>();
        while (reader.ReadLine() is { } codeLine)
        {
            var value = reader.ReadLine();
            if (value is null)
            {
                break;
            }
            if (!int.TryParse(codeLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            {
                throw new MeshNotSupportedException("The DXF file is damaged");
            }
            groups.Add((code, value.Trim()));
        }
        return groups;
    }

    /// <summary>Entities from <paramref name="i"/> up to the (0, end) group; returns the index after it.</summary>
    private static int ReadEntities(List<(int Code, string Value)> groups, int i, List<Entity> into, string end)
    {
        while (i < groups.Count)
        {
            if (groups[i].Code != 0)
            {
                i++;
                continue;
            }
            var type = groups[i].Value;
            if (type == end || type == "ENDSEC")
            {
                return i + 1;
            }
            var body = new List<(int, string)>();
            i++;
            while (i < groups.Count && groups[i].Code != 0)
            {
                body.Add(groups[i]);
                i++;
            }
            into.Add(new Entity(type, body));
        }
        return i;
    }

    private static int ReadBlocks(List<(int Code, string Value)> groups, int i, Dictionary<string, Block> blocks)
    {
        while (i < groups.Count)
        {
            if (groups[i] is (0, "ENDSEC"))
            {
                return i + 1;
            }
            if (groups[i] is (0, "BLOCK"))
            {
                var header = new List<(int, string)>();
                i++;
                while (i < groups.Count && groups[i].Code != 0)
                {
                    header.Add(groups[i]);
                    i++;
                }
                var h = new Entity("BLOCK", header);
                var entities = new List<Entity>();
                i = ReadEntities(groups, i, entities, "ENDBLK");
                if (h.S(2) is { } name)
                {
                    blocks[name] = new Block(new Vector2((float)h.D(10), (float)h.D(20)), entities);
                }
                continue;
            }
            i++;
        }
        return i;
    }

    private static double Parse(string v) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    // ---------------- drawing ----------------

    private static void Draw(List<Entity> entities, Matrix3x2 world, Dictionary<string, Block> blocks, List<(Vector2, Vector2)> segs, int depth)
    {
        for (int k = 0; k < entities.Count; k++)
        {
            if (segs.Count > MaxSegments)
            {
                throw new MeshNotSupportedException("The drawing is too detailed for the quick peek");
            }
            var e = entities[k];
            if (e.S(67) == "1")
            {
                continue; // paper space (layouts): the peek shows the model
            }
            switch (e.Type)
            {
                case "LINE":
                    Add(segs, world, new((float)e.D(10), (float)e.D(20)), new((float)e.D(11), (float)e.D(21)));
                    break;
                case "LWPOLYLINE":
                    Polyline(segs, world, e.Points(), closed: ((int)e.D(70) & 1) == 1);
                    break;
                case "POLYLINE":
                {
                    var pts = new List<Vector2>();
                    bool closed = ((int)e.D(70) & 1) == 1;
                    while (k + 1 < entities.Count && entities[k + 1].Type == "VERTEX")
                    {
                        k++;
                        pts.Add(new((float)entities[k].D(10), (float)entities[k].D(20)));
                    }
                    if (k + 1 < entities.Count && entities[k + 1].Type == "SEQEND") k++;
                    Polyline(segs, world, pts, closed);
                    break;
                }
                case "CIRCLE":
                    Arc(segs, world, e.D(10), e.D(20), e.D(40), 0, 360);
                    break;
                case "ARC":
                    Arc(segs, world, e.D(10), e.D(20), e.D(40), e.D(50), e.D(51));
                    break;
                case "ELLIPSE":
                    Ellipse(segs, world, e);
                    break;
                case "SPLINE":
                {
                    var pts = e.Points(); // control points, then fit points: the control polygon is close enough here
                    Polyline(segs, world, pts, closed: ((int)e.D(70) & 1) == 1);
                    break;
                }
                case "INSERT" when depth < MaxInsertDepth && e.S(2) is { } name && blocks.TryGetValue(name, out var block):
                {
                    var m = Matrix3x2.CreateTranslation(-block.Base)
                          * Matrix3x2.CreateScale((float)e.D(41, 1), (float)e.D(42, 1))
                          * Matrix3x2.CreateRotation((float)(e.D(50) * Math.PI / 180))
                          * Matrix3x2.CreateTranslation((float)e.D(10), (float)e.D(20));
                    Draw(block.Entities, m * world, blocks, segs, depth + 1);
                    break;
                }
            }
        }
    }

    private static void Add(List<(Vector2, Vector2)> segs, Matrix3x2 world, Vector2 a, Vector2 b)
    {
        var ta = Vector2.Transform(a, world);
        var tb = Vector2.Transform(b, world);
        if (float.IsFinite(ta.X) && float.IsFinite(ta.Y) && float.IsFinite(tb.X) && float.IsFinite(tb.Y))
        {
            segs.Add((ta, tb));
        }
    }

    private static void Polyline(List<(Vector2, Vector2)> segs, Matrix3x2 world, List<Vector2> pts, bool closed)
    {
        for (int i = 0; i + 1 < pts.Count; i++) Add(segs, world, pts[i], pts[i + 1]);
        if (closed && pts.Count > 2) Add(segs, world, pts[^1], pts[0]);
    }

    private static void Arc(List<(Vector2, Vector2)> segs, Matrix3x2 world, double cx, double cy, double r, double startDeg, double endDeg)
    {
        if (r <= 0) return;
        double sweep = endDeg - startDeg;
        while (sweep <= 0) sweep += 360;
        int steps = Math.Max(4, (int)Math.Ceiling(sweep / 7.5));
        Vector2 Point(double deg) => new((float)(cx + r * Math.Cos(deg * Math.PI / 180)), (float)(cy + r * Math.Sin(deg * Math.PI / 180)));
        var prev = Point(startDeg);
        for (int s = 1; s <= steps; s++)
        {
            var next = Point(startDeg + sweep * s / steps);
            Add(segs, world, prev, next);
            prev = next;
        }
    }

    private static void Ellipse(List<(Vector2, Vector2)> segs, Matrix3x2 world, Entity e)
    {
        var c = new Vector2((float)e.D(10), (float)e.D(20));
        var major = new Vector2((float)e.D(11), (float)e.D(21));
        var ratio = (float)e.D(40, 1);
        if (major.LengthSquared() == 0) return;
        var minor = new Vector2(-major.Y, major.X) * ratio;
        double start = e.D(41, 0), end = e.D(42, 2 * Math.PI);
        double sweep = end - start;
        while (sweep <= 0) sweep += 2 * Math.PI;
        int steps = Math.Max(8, (int)Math.Ceiling(sweep / (Math.PI / 24)));
        Vector2 Point(double t) => c + major * (float)Math.Cos(t) + minor * (float)Math.Sin(t);
        var prev = Point(start);
        for (int s = 1; s <= steps; s++)
        {
            var next = Point(start + sweep * s / steps);
            Add(segs, world, prev, next);
            prev = next;
        }
    }

    private static string ToSvg(List<(Vector2 A, Vector2 B)> segs)
    {
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (var (a, b) in segs)
        {
            min = Vector2.Min(min, Vector2.Min(a, b));
            max = Vector2.Max(max, Vector2.Max(a, b));
        }
        var size = max - min;
        float extent = MathF.Max(size.X, size.Y);
        if (!(extent > 0) || !float.IsFinite(extent))
        {
            throw new MeshNotSupportedException("The drawing has nothing the quick peek can draw");
        }
        // Normalised to 0..1000 on the long side so numbers stay short and precise
        float scale = 1000f / extent;
        float w = MathF.Max(size.X * scale, 1), h = MathF.Max(size.Y * scale, 1);
        float pad = 20;
        var sb = new StringBuilder(segs.Count * 24 + 256);
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{-pad} {-pad} {w + 2 * pad:0.##} {h + 2 * pad:0.##}\">");
        sb.Append(CultureInfo.InvariantCulture, $"<rect x=\"{-pad}\" y=\"{-pad}\" width=\"{w + 2 * pad:0.##}\" height=\"{h + 2 * pad:0.##}\" fill=\"#ffffff\"/>");
        sb.Append("<path fill=\"none\" stroke=\"#1f1f1f\" stroke-width=\"1.2\" stroke-linecap=\"round\" d=\"");
        Vector2? last = null;
        foreach (var (a, b) in segs)
        {
            var pa = new Vector2((a.X - min.X) * scale, (max.Y - a.Y) * scale);
            var pb = new Vector2((b.X - min.X) * scale, (max.Y - b.Y) * scale);
            if (last is not { } l || Vector2.DistanceSquared(l, pa) > 1e-6f)
            {
                sb.Append(CultureInfo.InvariantCulture, $"M{pa.X:0.##} {pa.Y:0.##}");
            }
            sb.Append(CultureInfo.InvariantCulture, $"L{pb.X:0.##} {pb.Y:0.##}");
            last = pb;
        }
        sb.Append("\"/></svg>");
        return sb.ToString();
    }
}
