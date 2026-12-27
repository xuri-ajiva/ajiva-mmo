using System.Numerics;

namespace Engine.Common.Physics;

/// <summary>
/// Writes a structure's pieces, gaps included so indices stay the same, and its loose groups, for sending a
/// structure whole (P9's fallback and late joiners). Hulls go as vertices and face loops and are rebuilt with
/// <see cref="ConvexHull.FromPolyhedron"/>.
/// </summary>
public static class StructureCodec
{
    public static byte[] Write(Structure structure, IReadOnlyList<ConvexHull[]> looseGroups)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(structure.Pieces.Count);
        foreach (var piece in structure.Pieces)
        {
            writer.Write(piece is not null);
            if (piece is null) continue;
            writer.Write(piece.Anchored);
            writer.Write((u8)Math.Min(piece.Cuts, u8.MaxValue));
            writer.Write(piece.Support);
            WriteHull(writer, piece.Hull);
        }

        WriteGroups(writer, looseGroups);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Only groups of pieces, for loose parts without their structure.</summary>
    public static byte[] WriteGroups(IReadOnlyList<ConvexHull[]> groups)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteGroups(writer, groups);
        writer.Flush();
        return stream.ToArray();
    }

    public static List<ConvexHull[]> ReadGroups(ReadOnlySpan<u8> data)
    {
        using var stream = new MemoryStream(data.ToArray());
        using var reader = new BinaryReader(stream);
        return ReadGroups(reader);
    }

    public static (Structure Structure, List<ConvexHull[]> LooseGroups) Read(ReadOnlySpan<u8> data)
    {
        using var stream = new MemoryStream(data.ToArray());
        using var reader = new BinaryReader(stream);
        var slots = new StructurePiece?[reader.ReadInt32()];
        for (var i = 0; i < slots.Length; i++)
        {
            if (!reader.ReadBoolean()) continue;
            var anchored = reader.ReadBoolean();
            var cuts = reader.ReadByte();
            var support = reader.ReadSingle();
            slots[i] = new StructurePiece(ReadHull(reader), anchored, cuts) { Support = support };
        }

        return (Structure.FromSlots(slots), ReadGroups(reader));
    }

    private static void WriteGroups(BinaryWriter writer, IReadOnlyList<ConvexHull[]> groups)
    {
        writer.Write(groups.Count);
        foreach (var group in groups)
        {
            writer.Write(group.Length);
            foreach (var hull in group) WriteHull(writer, hull);
        }
    }

    private static List<ConvexHull[]> ReadGroups(BinaryReader reader)
    {
        var groups = new List<ConvexHull[]>();
        var groupCount = reader.ReadInt32();
        for (var g = 0; g < groupCount; g++)
        {
            var group = new ConvexHull[reader.ReadInt32()];
            for (var i = 0; i < group.Length; i++) group[i] = ReadHull(reader);
            groups.Add(group);
        }

        return groups;
    }

    private static void WriteHull(BinaryWriter writer, ConvexHull hull)
    {
        writer.Write((u16)hull.VertexCount);
        foreach (var v in hull.VertexList)
        {
            writer.Write(v.X);
            writer.Write(v.Y);
            writer.Write(v.Z);
        }

        writer.Write((u16)hull.FaceCount);
        for (var f = 0; f < hull.FaceCount; f++)
        {
            var loop = hull.FaceIndices(f);
            writer.Write((u8)loop.Length);
            foreach (var index in loop) writer.Write((u16)index);
        }
    }

    private static ConvexHull ReadHull(BinaryReader reader)
    {
        var vertices = new Vector3[reader.ReadUInt16()];
        for (var i = 0; i < vertices.Length; i++)
            vertices[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        var faces = new i32[reader.ReadUInt16()][];
        for (var f = 0; f < faces.Length; f++)
        {
            var loop = new i32[reader.ReadByte()];
            for (var i = 0; i < loop.Length; i++) loop[i] = reader.ReadUInt16();
            faces[f] = loop;
        }

        return ConvexHull.FromPolyhedron(vertices, faces);
    }
}
