using System.Numerics;
using Engine.Common.Core.Assets.Generation;

namespace Engine.Server.Core.Assets.Cooking.Shapes;

/// <summary>Fallen leaves on a round patch of ground.</summary>
/// <param name="Radius">Of the patch, in metres; they get fewer towards its edge.</param>
/// <param name="Size">Length of a leaf, in metres.</param>
internal sealed record FallenLeavesShape(i32 Count = 60, f32 Radius = 0.7f, f32 Size = 0.075f)
{
    public void Build(ShapeMesh mesh, GeneratorRandom random)
    {
        for (var i = 0; i < Count; i++)
        {
            var (sin, cos) = MathF.SinCos(random.Between(0f, MathF.Tau));
            var distance = Radius * random.Fraction();
            var (turnSin, turnCos) = MathF.SinCos(random.Between(0f, MathF.Tau));
            var direction = Vector3.Normalize(new Vector3(turnCos, random.Between(-0.1f, 0.35f), turnSin));
            var across = Vector3.Normalize(Vector3.Cross(direction, new Vector3(random.Between(-0.35f, 0.35f), 1, random.Between(-0.35f, 0.35f))));
            TreeShape.AddLeaf(mesh, new Vector3(cos * distance, random.Between(0.004f, 0.016f), sin * distance), direction, -across,
                Size * random.Between(0.6f, 1.3f), random);
        }
    }
}

/// <summary>A tuft of grass.</summary>
/// <param name="DetailWorth">See <see cref="MeshSource.DetailWorth"/>. More than that of grass for what is looked at from close by, such as hair.</param>
internal sealed record GrassShape(i32 Blades = 70, f32 Height = 0.22f, f32 Radius = 0.12f, f32 Width = 0.005f, f32 DetailWorth = 6)
{
    public void Build(ShapeMesh mesh, GeneratorRandom random)
    {
        const i32 joints = 3;
        for (var i = 0; i < Blades; i++)
        {
            var (sin, cos) = MathF.SinCos(random.Between(0f, MathF.Tau));
            var outward = new Vector3(cos, 0, sin);
            var root = outward * (Radius * random.Fraction());
            var (length, bend) = (Height * random.Between(0.45f, 1.15f), random.Between(0.15f, 1.1f));
            var (turnSin, turnCos) = MathF.SinCos(random.Between(0f, MathF.Tau));
            var across = new Vector3(turnCos, 0, turnSin);
            // Lit like the ground it stands on, from wherever one looks, so both sides have triangles of their own.
            var normal = Vector3.Normalize(outward * 0.35f + Vector3.UnitY);
            var (left, right) = (mesh.Vertex(root - across * Width / 2, normal), mesh.Vertex(root + across * Width / 2, normal));
            for (var joint = 1; joint <= joints; joint++)
            {
                var share = joint / (f32)joints;
                var at = root + outward * (bend * length * share * share * 0.7f) + Vector3.UnitY * (length * share * (1 - 0.35f * bend * share));
                if (joint == joints)
                {
                    var tip = mesh.Vertex(at, normal);
                    mesh.Triangle(left, right, tip);
                    mesh.Triangle(right, left, tip);
                    break;
                }

                var half = Width / 2 * (1 - share * 0.5f);
                var (nextLeft, nextRight) = (mesh.Vertex(at - across * half, normal), mesh.Vertex(at + across * half, normal));
                mesh.Quad(left, right, nextRight, nextLeft);
                mesh.Quad(right, left, nextLeft, nextRight);
                (left, right) = (nextLeft, nextRight);
            }
        }
    }
}

/// <summary>The ground of a <see cref="RoadShape"/>.</summary>
internal static class RoadMeshes
{
    /// <summary>Metres between vertices of the ground away from the road.</summary>
    private const f32 Cell = 1f;

    /// <summary>Metres between rows of vertices of the ground along the road.</summary>
    private const f32 Row = 0.5f;

    /// <summary>
    /// Metres from the gravel's edge, for columns of vertices that follow the road, so that its edges are smooth. They
    /// reach a little over the first cells of the rest.
    /// </summary>
    private static readonly f32[] Columns = [-0.55f, -0.15f, 0, 0.2f, 0.5f, 0.9f, 1.4f, 2, 2.7f, 3.5f, 4.5f, 5.7f, 7, 8.5f];

    /// <summary>What the meshes of every road are called.</summary>
    public static readonly string[] Names = ["Asphalt", "LeftGravel", "RightGravel", "Bank", "Meadow"];

    public static IEnumerable<MeshSource> Build(RoadShape road)
    {
        var half = road.Width / 2;
        yield return Strip("Asphalt", road, [-half, -half / 2, 0, half / 2, half], 0, -1);
        // Under the asphalt's edge, so that there is no gap.
        yield return Strip("LeftGravel", road, [-half - road.Shoulder / 3 - 0.5f, -half - road.Shoulder / 3, -half + 0.15f], 0.012f, 0);
        yield return Strip("RightGravel", road, [half - 0.15f, half + road.Shoulder * 0.5f, half + road.Shoulder, half + road.Shoulder + 0.5f], 0.012f, 3);
        foreach (var ground in Ground(road)) yield return ground;
    }

    /// <param name="below">Metres under the road's surface.</param>
    /// <param name="outer">Which column of vertices dives under the ground; -1 for none.</param>
    private static MeshSource Strip(string name, RoadShape road, ReadOnlySpan<f32> across, f32 below, i32 outer)
    {
        var mesh = new ShapeMesh(name);
        var rows = (i32)((road.Length + road.Before) / RoadShape.Step);
        var half = road.Width / 2;
        for (var row = 0; row <= rows; row++)
        {
            for (var i = 0; i < across.Length; i++)
            {
                var place = road.At(row * RoadShape.Step - road.Before, across[i]);
                var beyond = MathF.Max(MathF.Abs(across[i]) - half, 0);
                var height = road.RoadHeight(across[i]) - below - beyond * 0.02f - (i == outer ? 0.12f : 0);
                mesh.Vertex(new Vector3(place.X, height, place.Y), Vector3.UnitY, new Vector2(across[i], row * RoadShape.Step));
            }
        }

        var width = (u32)across.Length;
        for (var row = 0u; row < rows; row++)
        {
            for (var i = 0u; i + 1 < width; i++)
            {
                var a = row * width + i;
                mesh.Quad(a, a + 1, a + width + 1, a + width);
            }
        }

        return mesh.ToSource();
    }

    private static IEnumerable<MeshSource> Ground(RoadShape road)
    {
        var (min, max) = (new Vector2(f32.MaxValue), new Vector2(f32.MinValue));
        foreach (var (middle, _) in road.Path) (min, max) = (Vector2.Min(min, middle), Vector2.Max(max, middle));
        min -= new Vector2(road.Reach);
        max += new Vector2(road.Reach);
        var (columns, rows) = ((i32)((max.X - min.X) / Cell), (i32)((max.Y - min.Y) / Cell));

        var heights = new f32[columns + 1, rows + 1];
        var sides = new f32[columns + 1, rows + 1];
        Parallel.For(0, rows + 1, z =>
        {
            for (var x = 0; x <= columns; x++)
            {
                var place = min + new Vector2(x, z) * Cell;
                sides[x, z] = road.Nearest(place).Right;
                heights[x, z] = road.GroundHeight(place, sides[x, z]);
            }
        });

        foreach (var (name, sign) in ((string, i32)[])[("Bank", -1), ("Meadow", 1)])
        {
            var mesh = new ShapeMesh(name);
            AddEdge(mesh, road, sign);
            Dictionary<(i32, i32), u32> vertices = [];
            for (var z = 0; z < rows; z++)
            {
                for (var x = 0; x < columns; x++)
                {
                    var side = sides[x, z] + sides[x + 1, z + 1];
                    if (side * sign < 0 || MathF.Abs(side) / 2 > road.Reach || IsEdge(x, z)) continue;
                    mesh.Quad(At(x, z), At(x, z + 1), At(x + 1, z + 1), At(x + 1, z));
                }
            }

            yield return mesh.ToSource();

            // The columns along the road cover all of the cell.
            bool IsEdge(i32 x, i32 z)
            {
                var place = min + new Vector2(x + 0.5f, z + 0.5f) * Cell;
                var (along, right) = road.Nearest(place);
                return along > -road.Before + Cell && along < road.Length - 2 * Cell &&
                       MathF.Abs(right) < EdgeOf(road, sign) + Columns[^1] - Cell;
            }

            u32 At(i32 x, i32 z)
            {
                if (vertices.TryGetValue((x, z), out var known)) return known;
                var (left, right) = (Math.Max(x - 1, 0), Math.Min(x + 1, columns));
                var (back, front) = (Math.Max(z - 1, 0), Math.Min(z + 1, rows));
                var normal = Vector3.Normalize(new Vector3((heights[left, z] - heights[right, z]) / ((right - left) * Cell), 1,
                    (heights[x, back] - heights[x, front]) / ((front - back) * Cell)));
                var place = min + new Vector2(x, z) * Cell;
                return vertices[(x, z)] = mesh.Vertex(new Vector3(place.X, heights[x, z], place.Y), normal, place);
            }
        }
    }

    private static f32 EdgeOf(RoadShape road, i32 sign) => road.Width / 2 + (sign > 0 ? road.Shoulder : road.Shoulder / 3);

    private static void AddEdge(ShapeMesh mesh, RoadShape road, i32 sign)
    {
        const f32 near = 0.1f;
        var rows = (i32)((road.Length + road.Before - RoadShape.Step) / Row);
        for (var row = 0; row <= rows; row++)
        {
            foreach (var column in Columns)
            {
                var place = road.At(row * Row - road.Before, sign * (EdgeOf(road, sign) + column));
                var normal = new Vector3(road.GroundHeight(place - new Vector2(near, 0)) - road.GroundHeight(place + new Vector2(near, 0)), 2 * near,
                    road.GroundHeight(place - new Vector2(0, near)) - road.GroundHeight(place + new Vector2(0, near)));
                mesh.Vertex(new Vector3(place.X, road.GroundHeight(place), place.Y), Vector3.Normalize(normal), place);
            }
        }

        var width = (u32)Columns.Length;
        for (var row = 0u; row < rows; row++)
        {
            for (var i = 0u; i + 1 < width; i++)
            {
                var a = row * width + i;
                if (sign > 0) mesh.Quad(a, a + 1, a + width + 1, a + width);
                else mesh.Quad(a + 1, a, a + width, a + width + 1);
            }
        }
    }
}
