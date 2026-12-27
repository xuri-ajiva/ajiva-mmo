using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Common.Core.Assets.Generation;

namespace Tidepool.Client;

/// <summary>
/// The land and water of <see cref="TerrainMap.Tidepool"/>, cell by cell, so that one sees where one can go, with what
/// stands on it. Only to look at: the game moves players by the map, not by collisions.
/// </summary>
public sealed class CoastGenerator : LevelGenerator
{
    /// <summary>Players are at height 0.</summary>
    private const f32 WaterLevel = -0.3f, Thickness = 2;

    /// <summary>How far land and sea go on beyond the world, in metres.</summary>
    private const f32 Beyond = 6000;

    private const f32 CellSize = TerrainMap.CellSize * TideWorld.Scale;

    private enum Ground : u8
    {
        Grass,
        Sand,
        Wood,
        Shore,
        Nearshore,
        Offshore,
    }

    private static readonly SlotField Block = Mesh("block", "Stretched to land and water");
    private static readonly SlotField House = Mesh("house", "Of a town, its door towards +x"), Palm = Mesh("palm", "For the beach");
    private static readonly SlotField Bush = Mesh("bush", "For the land"), Buoy = Mesh("buoy", "Where deeper water starts");
    private static readonly SlotField Reef = Mesh("reef", "Where fish gather"), Wreck = Mesh("wreck", "The same"), Rig = Mesh("rig", "The same");
    private static readonly SlotField Paint = Material("paint", "Of all meshes but the block");

    /// <summary>By <see cref="Ground"/>.</summary>
    private static readonly SlotField[] Grounds =
        [Material("grass", "Inland"), Material("sand", "Beaches"), Material("wood", "Docks and piers"), Material("shore", "Water for a skiff"),
            Material("nearshore", "Water for a bay boat"), Material("offshore", "Water for an offshore boat")];

    public override string Name => "tidepool-coast";
    public override IReadOnlyList<GeneratorField> Fields { get; } = [Block, House, Palm, Bush, Buoy, Reef, Wreck, Rig, Paint, .. Grounds];

    // A game's assembly is loaded at run time, and no code of the engine names what is in it.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => LevelGenerators.Register(new CoastGenerator());

    public override (Vector3 Min, Vector3 Max) Bounds(GeneratorInput input)
    {
        var half = TideWorld.Size / 2 * TideWorld.Scale + Beyond;
        return (new Vector3(-half, -10, -half), new Vector3(half, 40, half));
    }

    public override void Generate(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        AddGround(input, level);
        AddSurroundings(input, level);
        AddTowns(input, random.Fork(1), level);
        AddPlants(input, random.Fork(2), level);
        AddMarks(input, random.Fork(3), level);
    }

    /// <summary>Boxes along x, each over as many rows as are alike there.</summary>
    private static void AddGround(GeneratorInput input, GeneratedLevel level)
    {
        Dictionary<(i32 From, i32 To, Ground Ground), i32> open = [];
        for (var row = 0; row <= TerrainMap.Cells; row++)
        {
            Dictionary<(i32, i32, Ground), i32> runs = [];
            for (var from = 0; row < TerrainMap.Cells && from < TerrainMap.Cells;)
            {
                var (ground, to) = (GroundOf(from, row), from + 1);
                while (to < TerrainMap.Cells && GroundOf(to, row) == ground) to++;
                runs[(from, to, ground)] = open.GetValueOrDefault((from, to, ground), row);
                from = to;
            }

            foreach (var ((from, to, ground), first) in open.OrderBy(run => run.Key.From))
                if (!runs.ContainsKey((from, to, ground))) AddBox(input, level, ground, Corner(from, first), Corner(to, row));
            open = runs;
        }

        static Vector2 Corner(i32 x, i32 y)
        {
            var corner = TideWorld.ToWorld(new Vector2(x, y) * TerrainMap.CellSize);
            return new Vector2(corner.X, corner.Z);
        }
    }

    private static Ground GroundOf(i32 x, i32 y)
    {
        var (middleX, middleY) = ((x + 0.5) * TerrainMap.CellSize, (y + 0.5) * TerrainMap.CellSize);
        if (Coast.IsOnDock(middleX, middleY) || Coast.IsOnPier(middleX, middleY)) return Ground.Wood;
        if (Coast.IsLand(middleX, middleY)) return middleX > Coast.XAt(middleY) - 110 ? Ground.Sand : Ground.Grass;
        return Coast.ZoneAt(middleX, middleY) switch
        {
            Zone.Shore => Ground.Shore,
            Zone.Nearshore => Ground.Nearshore,
            _ => Ground.Offshore,
        };
    }

    private static void AddBox(GeneratorInput input, GeneratedLevel level, Ground ground, Vector2 min, Vector2 max)
    {
        var top = ground >= Ground.Shore ? WaterLevel : 0;
        level.Box(input, Block, input.One(Grounds[(i32)ground]), new Vector3((min.X + max.X) / 2, top - Thickness / 2, (min.Y + max.Y) / 2),
            new Vector3(max.X - min.X, Thickness, max.Y - min.Y), GeneratedCollision.None, castShadows: false);
    }

    /// <summary>What goes on beyond the world, in the same bands.</summary>
    private static void AddSurroundings(GeneratorInput input, GeneratedLevel level)
    {
        const f32 half = TideWorld.Size / 2 * TideWorld.Scale;
        AddBox(input, level, Ground.Grass, new Vector2(-half - Beyond, -half - Beyond), new Vector2(-half, half + Beyond));
        AddBox(input, level, Ground.Offshore, new Vector2(half, -half - Beyond), new Vector2(half + Beyond, half + Beyond));
        foreach (var (row, from, to) in (ReadOnlySpan<(i32, f32, f32)>)[(0, -half - Beyond, -half), (TerrainMap.Cells - 1, half, half + Beyond)])
        {
            for (var start = 0; start < TerrainMap.Cells;)
            {
                var (ground, end) = (GroundOf(start, row), start + 1);
                while (end < TerrainMap.Cells && GroundOf(end, row) == ground) end++;
                AddBox(input, level, ground, new Vector2(start * CellSize - half, from), new Vector2(end * CellSize - half, to));
                start = end;
            }
        }
    }

    private static void AddTowns(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        for (var town = 0; town < Coast.Towns; town++)
        {
            var house = Coast.HouseOf(town);
            Put(input, level, House, house, 0, 1);
            for (var i = 0; i < 6; i++)
                Put(input, level, Palm, house + new Vector2(random.Between(-90f, -35f), random.Between(-70f, 70f)),
                    random.Between(0f, 360f), random.Between(0.8f, 1.3f));
        }
    }

    private static void AddPlants(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        for (var i = 0; i < 2500; i++)
        {
            var y = random.Between(0f, TideWorld.Size);
            var coast = (f32)Coast.XAt(y);
            var isPalm = random.Chance(0.3f);
            var at = new Vector2(isPalm ? coast - random.Between(105f, 230f) : random.Between(0f, coast - 130), y);
            if (Coast.IsNearHouse(at, 40)) continue;
            Put(input, level, isPalm ? Palm : Bush, at, random.Between(0f, 360f), random.Between(0.7f, 1.6f));
        }
    }

    /// <summary>Where fish gather, and buoys along the ends of the skiff's and the bay boat's water.</summary>
    private static void AddMarks(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        foreach (var structure in GameData.Instance.Structures)
        {
            var slot = structure.Kind switch { "rig" => Rig, "wreck" => Wreck, _ => Reef };
            Put(input, level, slot, new Vector2((f32)structure.X, (f32)structure.Y), random.Between(0f, 360f), 1);
        }

        for (var y = 50f; y < TideWorld.Size; y += 100)
        {
            Put(input, level, Buoy, new Vector2((f32)(Coast.XAt(y) + Coast.ShoreWidth), y), 0, 1);
            Put(input, level, Buoy, new Vector2((f32)Coast.OffshoreX, y), 0, 1.4f);
        }
    }

    private static void Put(GeneratorInput input, GeneratedLevel level, SlotField mesh, Vector2 at, f32 yaw, f32 scale) =>
        level.Place(input.One(mesh), TideWorld.ToWorld(at), GeneratorMath.Yaw(yaw), new Vector3(scale), GeneratedCollision.None, input.One(Paint));

    private static SlotField Mesh(string name, string description) => new(name, GeneratorSlotKind.Geometry, description);
    private static SlotField Material(string name, string description) => new(name, GeneratorSlotKind.Material, description);
}
