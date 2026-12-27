using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Engine.Common.Physics;

namespace Tests.Server.Scenes;

/// <summary>
/// A tiny software renderer for debug pictures of a scene: flat-shaded boxes with a depth buffer, an orthographic camera,
/// several panels in one image, saved as PNG. Slow and plain on purpose; it only has to show where things are.
/// </summary>
internal sealed class SceneImage
{
    private static readonly Vector3 Light = Vector3.Normalize(new Vector3(0.4f, 1, 0.25f));

    private readonly i32 _width;
    private readonly i32 _height;
    private readonly u32[] _pixels;
    private readonly f32[] _depth;

    // The panel being drawn and its camera.
    private i32 _left, _top, _panelWidth, _panelHeight;
    private Vector3 _center, _right, _up, _forward;
    private f32 _scale;

    public SceneImage(i32 width, i32 height)
    {
        _width = width;
        _height = height;
        _pixels = new u32[width * height];
        _depth = new f32[width * height];
        Array.Fill(_pixels, Rgb(40, 40, 46));
    }

    public static u32 Rgb(i32 r, i32 g, i32 b) => (u32)(r << 16 | g << 8 | b);

    /// <summary>
    /// Starts a panel looking along <paramref name="direction"/> at <paramref name="center"/>, showing
    /// <paramref name="halfWidth"/> metres to each side.
    /// </summary>
    public void Panel(i32 left, i32 top, i32 width, i32 height, Vector3 center, Vector3 direction, Vector3 up,
        f32 halfWidth, u32 background)
    {
        (_left, _top, _panelWidth, _panelHeight) = (left, top, width, height);
        _center = center;
        _forward = Vector3.Normalize(direction);
        _right = Vector3.Normalize(Vector3.Cross(_forward, up));
        _up = Vector3.Cross(_right, _forward);
        _scale = width / 2f / halfWidth;
        for (var y = top; y < top + height; y++)
        {
            _pixels.AsSpan(y * _width + left, width).Fill(background);
            _depth.AsSpan(y * _width + left, width).Fill(f32.MaxValue);
        }
    }

    public void Box(Vector3 position, Quaternion rotation, Vector3 half, u32 color)
    {
        Span<Vector3> corners = stackalloc Vector3[8];
        for (var i = 0; i < 8; i++)
        {
            var local = new Vector3((i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y,
                (i & 4) == 0 ? -half.Z : half.Z);
            corners[i] = position + Vector3.Transform(local, rotation);
        }

        // Faces as corner indices, counter-clockwise seen from outside, with their local normals.
        Face(corners, 0, 2, 6, 4, -Vector3.UnitX, rotation, color);
        Face(corners, 1, 5, 7, 3, Vector3.UnitX, rotation, color);
        Face(corners, 0, 4, 5, 1, -Vector3.UnitY, rotation, color);
        Face(corners, 2, 3, 7, 6, Vector3.UnitY, rotation, color);
        Face(corners, 0, 1, 3, 2, -Vector3.UnitZ, rotation, color);
        Face(corners, 4, 6, 7, 5, Vector3.UnitZ, rotation, color);
    }

    /// <summary>A convex hull placed by <paramref name="transform"/>, flat-shaded per face.</summary>
    public void Hull(ConvexHull hull, in RigidTransform transform, u32 color)
    {
        var vertices = hull.VertexList;
        for (var f = 0; f < hull.FaceCount; f++)
        {
            var normal = transform.Rotate(hull.FaceNormal(f));
            if (Vector3.Dot(normal, _forward) >= 0) continue; // facing away
            var shaded = Shade(color, normal);
            var loop = hull.FaceIndices(f);
            var first = transform.Apply(vertices[loop[0]]);
            for (var i = 1; i + 1 < loop.Length; i++)
                Triangle(first, transform.Apply(vertices[loop[i]]), transform.Apply(vertices[loop[i + 1]]), shaded);
        }
    }

    private static u32 Shade(u32 color, Vector3 worldNormal)
    {
        var light = 0.35f + 0.65f * MathF.Max(0, Vector3.Dot(worldNormal, Light));
        return Rgb((i32)(((color >> 16) & 255) * light), (i32)(((color >> 8) & 255) * light), (i32)((color & 255) * light));
    }

    /// <summary>A flat quad, such as the ground, in one colour.</summary>
    public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, u32 color)
    {
        Triangle(a, b, c, color);
        Triangle(a, c, d, color);
    }

    /// <summary>A line drawn over what is at the same depth, so lines on the ground show but boxes hide them.</summary>
    public void Line(Vector3 from, Vector3 to, u32 color)
    {
        var (ax, ay, az) = Project(from);
        var (bx, by, bz) = Project(to);
        var steps = (i32)MathF.Ceiling(MathF.Max(MathF.Abs(bx - ax), MathF.Abs(by - ay))) + 1;
        for (var i = 0; i <= steps; i++)
        {
            var t = i / (f32)steps;
            Plot((i32)(ax + (bx - ax) * t), (i32)(ay + (by - ay) * t), az + (bz - az) * t - 0.05f, color);
        }
    }

    /// <summary>Text is beyond this renderer; a strip of coloured blocks marks the panel instead.</summary>
    public void Marker(i32 index, u32 color)
    {
        for (var y = _top + 4; y < _top + 14; y++)
            _pixels.AsSpan(y * _width + _left + 4 + index * 14, 10).Fill(color);
    }

    public void Save(string path)
    {
        using var file = File.Create(path);
        file.Write([0x89, (u8)'P', (u8)'N', (u8)'G', 13, 10, 26, 10]);
        var header = new u8[13];
        BinaryPrimitives.WriteInt32BigEndian(header, _width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), _height);
        header[8] = 8; // bits per channel
        header[9] = 2; // RGB
        Chunk(file, "IHDR", header);

        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new u8[1 + _width * 3];
            for (var y = 0; y < _height; y++)
            {
                for (var x = 0; x < _width; x++)
                {
                    var pixel = _pixels[y * _width + x];
                    row[1 + x * 3] = (u8)(pixel >> 16);
                    row[2 + x * 3] = (u8)(pixel >> 8);
                    row[3 + x * 3] = (u8)pixel;
                }

                zlib.Write(row);
            }
        }

        Chunk(file, "IDAT", raw.ToArray());
        Chunk(file, "IEND", []);
    }

    private void Face(ReadOnlySpan<Vector3> corners, i32 a, i32 b, i32 c, i32 d, Vector3 normal, Quaternion rotation,
        u32 color)
    {
        var world = Vector3.Transform(normal, rotation);
        if (Vector3.Dot(world, _forward) >= 0) return; // facing away
        var shaded = Shade(color, world);
        Triangle(corners[a], corners[b], corners[c], shaded);
        Triangle(corners[a], corners[c], corners[d], shaded);
    }

    private (f32 X, f32 Y, f32 Depth) Project(Vector3 point)
    {
        var relative = point - _center;
        return (_left + _panelWidth / 2f + Vector3.Dot(relative, _right) * _scale,
            _top + _panelHeight / 2f - Vector3.Dot(relative, _up) * _scale, Vector3.Dot(relative, _forward));
    }

    private void Triangle(Vector3 a, Vector3 b, Vector3 c, u32 color)
    {
        var (ax, ay, az) = Project(a);
        var (bx, by, bz) = Project(b);
        var (cx, cy, cz) = Project(c);
        var area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
        if (MathF.Abs(area) < 1e-6f) return;
        var minX = i32.Max((i32)MathF.Floor(MathF.Min(ax, MathF.Min(bx, cx))), _left);
        var maxX = i32.Min((i32)MathF.Ceiling(MathF.Max(ax, MathF.Max(bx, cx))), _left + _panelWidth - 1);
        var minY = i32.Max((i32)MathF.Floor(MathF.Min(ay, MathF.Min(by, cy))), _top);
        var maxY = i32.Min((i32)MathF.Ceiling(MathF.Max(ay, MathF.Max(by, cy))), _top + _panelHeight - 1);
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                f32 px = x + 0.5f, py = y + 0.5f;
                var wa = ((bx - px) * (cy - py) - (by - py) * (cx - px)) / area;
                var wb = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) / area;
                var wc = 1 - wa - wb;
                if (wa < 0 || wb < 0 || wc < 0) continue;
                Plot(x, y, wa * az + wb * bz + wc * cz, color);
            }
        }
    }

    private void Plot(i32 x, i32 y, f32 depth, u32 color)
    {
        if (x < _left || x >= _left + _panelWidth || y < _top || y >= _top + _panelHeight) return;
        var at = y * _width + x;
        if (depth >= _depth[at]) return;
        _depth[at] = depth;
        _pixels[at] = color;
    }

    private static void Chunk(Stream file, string type, ReadOnlySpan<u8> data)
    {
        Span<u8> head = stackalloc u8[8];
        BinaryPrimitives.WriteInt32BigEndian(head, data.Length);
        for (var i = 0; i < 4; i++) head[4 + i] = (u8)type[i];
        file.Write(head);
        file.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, head[4..]), data) ^ 0xFFFFFFFF;
        Span<u8> tail = stackalloc u8[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        file.Write(tail);
    }

    private static readonly u32[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (u32)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static u32 Crc(u32 crc, ReadOnlySpan<u8> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
        return crc;
    }
}
