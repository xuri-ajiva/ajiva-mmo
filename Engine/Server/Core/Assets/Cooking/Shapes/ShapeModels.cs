using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Engine.Common.Core.Assets.Generation;

namespace Engine.Server.Core.Assets.Cooking.Shapes;

/// <summary>
/// Models that are described instead of drawn, in files named <c>*.shape.json</c>. They are used like any other model:
/// <code>
/// { "seed": 3, "parts": [
///   { "name": "Pole", "material": "../Materials/iron.material.json", "tube": { "points": [[0,0,0], [0,4,0]], "radii": [0.05, 0.03] } },
///   { "name": "Shade", "lathe": { "profile": [[0.3,0], [0.05,0.2]], "at": [0,4,0] } },
///   { "name": "Post", "box": { "size": [0.1,1,0.1], "at": [2,0.5,0] } },
///   { "name": "Sign", "plate": { "outline": [[-0.4,0], [0.4,0], [0,0.7]], "at": [2,2,0] } },
///   { "name": "Oak", "tree": { "height": 14 } } ] }
/// </code>
/// Every part is a mesh with a material of its name; parts of the same name are one mesh. A tree has another one for its
/// leaves, <c>OakLeaves</c>, with <c>leafMaterial</c>. A road has <c>Asphalt</c>, <c>LeftGravel</c>, <c>RightGravel</c>,
/// <c>Bank</c> and <c>Meadow</c>, whatever its part is called.
/// </summary>
public static class ShapeModels
{
    public const string Suffix = ".shape.json";

    private const string LeavesSuffix = "Leaves";

    /// <summary>For plants, which are thousands of loose pieces.</summary>
    private const f32 PlantDetailWorth = 6;

    /// <summary>For signs and other things of boards, which have few triangles, and thin layers that show from afar.</summary>
    private const f32 BoardDetailWorth = 30;

    /// <summary>Needles are all there is to see of a conifer.</summary>
    private const f32 NeedleDetailWorth = 30;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed record Source(Part[] Parts, u64 Seed = 1);

    private sealed record Part(string Name, string? Material = null, string? LeafMaterial = null, TubeSource? Tube = null, LatheSource? Lathe = null,
        BoxSource? Box = null, PlateSource? Plate = null, TreeShape? Tree = null, FallenLeavesShape? FallenLeaves = null, GrassShape? Grass = null, RoadShape? Road = null);

    /// <param name="Radii">One for all points, or one for each.</param>
    private sealed record TubeSource(f32[][] Points, f32[] Radii, i32 Sides = 12);

    /// <param name="Profile">Distances from the axis and heights; going up it, outside is on the right.</param>
    /// <param name="Sharp">Edges of more degrees than this stay sharp.</param>
    private sealed record LatheSource(f32[][] Profile, f32[]? At = null, i32 Sides = 24, f32 Sharp = 40);

    private sealed record BoxSource(f32[] Size, f32[]? At = null, f32[]? Rotation = null);

    /// <param name="Outline">Convex, and counter-clockwise seen from the front, which is at +Z.</param>
    private sealed record PlateSource(f32[][] Outline, f32 Depth = 0.002f, f32[]? At = null, f32[]? Rotation = null);

    public static bool IsShape(string path) => path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    /// <exception cref="InvalidDataException">The file is malformed.</exception>
    public static ImportedModel Read(string path, f32 scale = 1f) => Parse(path, source => Build(source, scale));

    /// <summary>The material files that the materials of a shape are, by their names. Those without a file are left out.</summary>
    /// <exception cref="InvalidDataException">The file is malformed.</exception>
    public static IReadOnlyDictionary<string, string> MaterialFiles(string path) => Parse(path, source =>
    {
        Dictionary<string, string> files = [];
        foreach (var part in source.Parts ?? [])
        {
            foreach (var name in part.Road is null ? [part.Name] : RoadMeshes.Names) Add(name, part.Material);
            if (part.Tree is not null) Add(part.Name + LeavesSuffix, part.LeafMaterial);
        }

        return files;

        void Add(string name, string? file)
        {
            if (file is not null) files.TryAdd(name, file);
        }
    });

    private static T Parse<T>(string path, Func<Source, T> read)
    {
        var file = Path.GetFileName(path);
        try
        {
            return read(JsonSerializer.Deserialize<Source>(File.ReadAllText(path), Options) ?? throw new InvalidDataException("It is empty."));
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"{file}: {e.Message}", e);
        }
    }

    private static ImportedModel Build(Source source, f32 scale)
    {
        if (source.Parts is not { Length: > 0 }) throw new InvalidDataException("It has no parts.");
        var random = new GeneratorRandom(source.Seed);
        List<(string Name, ShapeMesh Mesh, string? Material)> shapes = [];
        List<(MeshSource Mesh, string? Material)> meshes = [];
        for (var i = 0; i < source.Parts.Length; i++)
        {
            var part = source.Parts[i];
            if (string.IsNullOrEmpty(part.Name)) throw new InvalidDataException($"Part {i} has no name.");
            Add(part, random.Fork((u64)i));
        }

        meshes.InsertRange(0, shapes.Where(shape => !shape.Mesh.IsEmpty).Select(shape => (shape.Mesh.ToSource(), shape.Material)));
        return new ImportedModel([.. meshes.Select(mesh => mesh.Mesh)], [.. Enumerable.Range(0, meshes.Count)],
            [.. meshes.Select(mesh => new ImportedMaterial(mesh.Mesh.Name, new Vector4(0.6f, 0.6f, 0.6f, 1), null, null, MaterialFile: mesh.Material))],
            [.. Enumerable.Range(0, meshes.Count).Select(mesh => new ImportedInstance(mesh, Matrix4x4.CreateScale(scale)))]);

        ShapeMesh MeshOf(string name, string? material, f32 detailWorth = 1)
        {
            var index = shapes.FindIndex(shape => shape.Name == name);
            if (index < 0)
            {
                shapes.Add((name, new ShapeMesh(name, detailWorth), material));
                return shapes[^1].Mesh;
            }

            if (material is not null && shapes[index].Material != material)
                throw new InvalidDataException($"Parts called {name} are one mesh, but have different materials.");
            return shapes[index].Mesh;
        }

        void Add(Part part, GeneratorRandom own)
        {
            switch (part)
            {
                case { Tube: { } tube }:
                    if (tube.Points.Length < 2 || tube.Radii.Length != 1 && tube.Radii.Length != tube.Points.Length)
                        throw new InvalidDataException($"The tube {part.Name} needs at least two points, and one radius or as many.");
                    MeshOf(part.Name, part.Material).Tube([.. tube.Points.Select((point, i) =>
                        (Vector(point, part), tube.Radii[tube.Radii.Length == 1 ? 0 : i]))], tube.Sides, capped: true);
                    break;
                case { Lathe: { } lathe }:
                    if (lathe.Profile.Length < 2 || lathe.Profile.Any(point => point.Length != 2))
                        throw new InvalidDataException($"The profile of {part.Name} needs at least two points of two numbers.");
                    MeshOf(part.Name, part.Material).Lathe([.. lathe.Profile.Select(point => new Vector2(point[0], point[1]))],
                        Vector(lathe.At, part), lathe.Sides, lathe.Sharp);
                    break;
                case { Box: { } box }:
                    MeshOf(part.Name, part.Material, BoardDetailWorth).Box(Vector(box.At, part), Vector(box.Size, part), Turn(box.Rotation, part));
                    break;
                case { Plate: { } plate }:
                    if (plate.Outline.Length < 3 || plate.Outline.Any(point => point.Length != 2))
                        throw new InvalidDataException($"The outline of {part.Name} needs at least three points of two numbers.");
                    Vector2[] outline = [.. plate.Outline.Select(point => new Vector2(point[0], point[1]))];
                    if (!IsConvex(outline)) throw new InvalidDataException($"The outline of {part.Name} has to be convex and go counter-clockwise.");
                    MeshOf(part.Name, part.Material, BoardDetailWorth).Plate(outline, plate.Depth, Vector(plate.At, part), Turn(plate.Rotation, part));
                    break;
                case { Tree: { } tree }:
                    tree.Build(MeshOf(part.Name, part.Material, tree.Needles > 0 ? NeedleDetailWorth : PlantDetailWorth), MeshOf(part.Name + LeavesSuffix, part.LeafMaterial, PlantDetailWorth), own);
                    break;
                case { FallenLeaves: { } leaves }:
                    leaves.Build(MeshOf(part.Name, part.Material, PlantDetailWorth), own);
                    break;
                case { Grass: { } grass }:
                    grass.Build(MeshOf(part.Name, part.Material, grass.DetailWorth), own);
                    break;
                case { Road: { } road }:
                    meshes.AddRange(RoadMeshes.Build(road).Select(mesh => (mesh, part.Material)));
                    break;
                default:
                    throw new InvalidDataException($"The part {part.Name} has no shape.");
            }
        }
    }

    private static bool IsConvex(Vector2[] outline)
    {
        for (var i = 0; i < outline.Length; i++)
        {
            var (a, b, c) = (outline[i], outline[(i + 1) % outline.Length], outline[(i + 2) % outline.Length]);
            if ((b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X) <= 0) return false;
        }

        return true;
    }

    private static Quaternion Turn(f32[]? degrees, Part part)
    {
        var turn = Vector(degrees, part) * (MathF.PI / 180);
        return Quaternion.CreateFromYawPitchRoll(turn.Y, turn.X, turn.Z);
    }

    private static Vector3 Vector(f32[]? numbers, Part part) => numbers switch
    {
        null => Vector3.Zero,
        [var x, var y, var z] => new Vector3(x, y, z),
        _ => throw new InvalidDataException($"Points, sizes and rotations of {part.Name} need three numbers."),
    };
}
