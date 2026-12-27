using System.Numerics;
using Engine.Interception;

namespace Engine.Common.Core.Assets.Generation;

/// <summary>
/// Rooms on a grid with corridors between them, all under one roof. Every room can be reached from the entrance, which
/// is in the middle of the -z side. The ground is at height 0 and the origin in the middle.
/// </summary>
[ExcludeFromInterception]
public sealed class RoomsGenerator : LevelGenerator
{
    private const f32 Wall = 0.3f, FloorThickness = 0.1f, RoofThickness = 0.25f;
    private const f32 CorridorWidth = 2.4f, CorridorHeight = 2.6f;

    private static readonly NumberField Columns = new("columns", 4, 1, 16, "Rooms side by side", whole: true);
    private static readonly NumberField Rows = new("rows", 4, 1, 16, "Rooms one behind the other", whole: true);
    private static readonly NumberField Pitch = new("pitch", 13, 8, 60, "Metres from the middle of a room to the next");
    private static readonly NumberField SmallestRoom = new("smallestRoom", 5.5f, 4, 50, "Metres from wall to wall");
    private static readonly NumberField LargestRoom = new("largestRoom", 10, 4, 50, "Metres from wall to wall; the pitch limits it too");
    private static readonly NumberField Height = new("height", 3.6f, 2.8f, 20, "Metres from floor to ceiling");
    private static readonly NumberField Loops = new("loops", 0.2f, 0, 1, "How many of the walls between rooms get a corridor that isn't needed");
    private static readonly NumberField Gaps = new("gaps", 0.35f, 0, 1, "How many of the dead ends are left out");
    private static readonly NumberField Brightness = new("brightness", 5, 0, 100, "Of the lamp in each room");
    private static readonly NumberField Probes = new("probes", 8, 0, 16, "How many rooms get a reflection probe, the largest first", whole: true);
    private static readonly SlotField Block = new("block", GeneratorSlotKind.Geometry, "The mesh that walls are made of, stretched to their size");
    private static readonly SlotField WallMaterial = new("wallMaterial", GeneratorSlotKind.Material, "Of walls and ceilings");
    private static readonly SlotField FloorMaterial = new("floorMaterial", GeneratorSlotKind.Material, "Of rooms");
    private static readonly SlotField CorridorMaterial = new("corridorMaterial", GeneratorSlotKind.Material, "Of the floor of corridors");
    private static readonly SlotField Pillar = new("pillar", GeneratorSlotKind.Geometry, "A mesh, in the corners of large rooms", optional: true);
    private static readonly SlotField PillarMaterial = new("pillarMaterial", GeneratorSlotKind.Material, "Without one it is that of the walls", optional: true);
    private static readonly SlotField LampMaterial = new("lampMaterial", GeneratorSlotKind.Material, "Without one the lamps can't be seen", optional: true);
    private static readonly SlotField Fire = new("fire", GeneratorSlotKind.Entities, "Burns in some rooms instead of a lamp", optional: true);
    private static readonly SlotField Clutter = new("clutter", GeneratorSlotKind.Entities, "Stands around in rooms", many: true, optional: true);
    private static readonly NumberField ClutterHeight = new("clutterHeight", 0, -10, 10, "Metres from the floor to the origin of what stands around");

    private static readonly Vector3[] LampColors = [new(1, 0.7f, 0.42f), new(1, 0.84f, 0.65f), new(0.55f, 0.75f, 1), new(0.6f, 1, 0.75f)];

    public override string Name => "rooms";

    public override IReadOnlyList<GeneratorField> Fields { get; } =
    [
        Columns, Rows, Pitch, SmallestRoom, LargestRoom, Height, Loops, Gaps, Brightness, Probes,
        Block, WallMaterial, FloorMaterial, CorridorMaterial, Pillar, PillarMaterial, LampMaterial, Fire, Clutter, ClutterHeight,
    ];

    /// <param name="middle">x and z.</param>
    /// <param name="half">From there to the walls' inner side.</param>
    private sealed class Room(i32 column, i32 row, Vector2 middle, Vector2 half)
    {
        public i32 Column => column;
        public i32 Row => row;
        public Vector2 Middle => middle;
        public Vector2 Half => half;
        public HashSet<(i32 X, i32 Z)> Doors { get; } = [];
        public bool IsBuilt { get; set; } = true;
        public f32 Area => Half.X * Half.Y;
    }

    public override (Vector3 Min, Vector3 Max) Bounds(GeneratorInput input)
    {
        var half = new Vector2(input.Whole(Columns), input.Whole(Rows)) * input[Pitch] / 2;
        return (new Vector3(-half.X, -FloorThickness, -half.Y), new Vector3(half.X, input[Height] + RoofThickness, half.Y));
    }

    public override void Generate(GeneratorInput input, GeneratorRandom random, GeneratedLevel level)
    {
        var rooms = Plan(input, random);
        var (entranceColumn, height) = (input.Whole(Columns) / 2, input[Height]);
        var furniture = random.Fork(2);
        foreach (var room in rooms)
        {
            if (!room.IsBuilt) continue;
            Build(input, level, room, height);
            Furnish(input, level, room, height, furniture.Fork((u64)(room.Row * input.Whole(Columns) + room.Column)), room.Row == 0 && room.Column == entranceColumn);
        }

        foreach (var room in rooms)
        {
            foreach (var (x, z) in (ReadOnlySpan<(i32, i32)>)[(1, 0), (0, 1)])
                if (room.Doors.Contains((x, z))) Corridor(input, level, room, rooms[room.Column + x, room.Row + z], x != 0);
        }

        var entrance = rooms[entranceColumn, 0];
        Porch(input, level, entrance);
        level.Marker("PlayerSpawn", "player_spawn", new Vector3(entrance.Middle.X, 1, entrance.Middle.Y - entrance.Half.Y / 2), Quaternion.Identity);

        var largest = rooms.Cast<Room>().Where(room => room.IsBuilt).OrderByDescending(room => room.Area).Take(input.Whole(Probes));
        foreach (var room in largest)
            level.Probe($"Room{room.Column}-{room.Row}", At(room.Middle, height / 2), new Vector3(room.Half.X * 2, height, room.Half.Y * 2), 0.4f);
    }

    /// <summary>Which rooms there are, how large they are, and between which there is a door.</summary>
    private static Room[,] Plan(GeneratorInput input, GeneratorRandom random)
    {
        var (columns, rows, pitch) = (input.Whole(Columns), input.Whole(Rows), input[Pitch]);
        var (sizes, paths) = (random.Fork(0), random.Fork(1));
        var largest = MathF.Min(input[LargestRoom], pitch - 2 * Wall - 1);
        var smallest = MathF.Min(input[SmallestRoom], largest);
        var rooms = new Room[columns, rows];
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
                rooms[column, row] = new Room(column, row,
                    new Vector2((column + 0.5f - columns / 2f) * pitch, (row + 0.5f - rows / 2f) * pitch),
                    new Vector2(sizes.Between(smallest, largest), sizes.Between(smallest, largest)) / 2);

        // A walk that goes on into a room it hasn't been in, and back where there is none, gets to all of them.
        var entrance = rooms[columns / 2, 0];
        HashSet<Room> visited = [entrance];
        Stack<Room> way = new([entrance]);
        while (way.TryPeek(out var room))
        {
            var next = Neighbours(rooms, room).Where(neighbour => !visited.Contains(neighbour)).ToList();
            if (next.Count == 0)
            {
                way.Pop();
                continue;
            }

            var chosen = paths.Pick(next);
            Connect(room, chosen);
            visited.Add(chosen);
            way.Push(chosen);
        }

        foreach (var room in rooms)
        {
            if (room == entrance || room.Doors.Count != 1 || !paths.Chance(input[Gaps])) continue;
            var (x, z) = room.Doors.Single();
            rooms[room.Column + x, room.Row + z].Doors.Remove((-x, -z));
            room.Doors.Clear();
            room.IsBuilt = false;
        }

        foreach (var room in rooms)
        {
            foreach (var neighbour in Neighbours(rooms, room))
            {
                if (neighbour.Column < room.Column || neighbour.Row < room.Row || !room.IsBuilt || !neighbour.IsBuilt) continue;
                if (paths.Chance(input[Loops])) Connect(room, neighbour);
            }
        }

        entrance.Doors.Add((0, -1));
        return rooms;
    }

    private static IEnumerable<Room> Neighbours(Room[,] rooms, Room room)
    {
        if (room.Row > 0) yield return rooms[room.Column, room.Row - 1];
        if (room.Column > 0) yield return rooms[room.Column - 1, room.Row];
        if (room.Column + 1 < rooms.GetLength(0)) yield return rooms[room.Column + 1, room.Row];
        if (room.Row + 1 < rooms.GetLength(1)) yield return rooms[room.Column, room.Row + 1];
    }

    private static void Connect(Room from, Room to)
    {
        from.Doors.Add((to.Column - from.Column, to.Row - from.Row));
        to.Doors.Add((from.Column - to.Column, from.Row - to.Row));
    }

    private static void Build(GeneratorInput input, GeneratedLevel level, Room room, f32 height)
    {
        var (middle, half) = (room.Middle, room.Half);
        Slab(input, level, FloorMaterial, middle - half, middle + half, -FloorThickness, 0);
        Slab(input, level, WallMaterial, middle - half - new Vector2(Wall), middle + half + new Vector2(Wall), height, height + RoofThickness);
        foreach (var side in (ReadOnlySpan<i32>)[-1, 1])
        {
            // The walls along x are as long as the outside, those along z fit between them.
            var z = middle.Y + side * (half.Y + Wall / 2);
            Side(new Vector2(middle.X - half.X - Wall, z), new Vector2(middle.X + half.X + Wall, z), room.Doors.Contains((0, side)));
            var x = middle.X + side * (half.X + Wall / 2);
            Side(new Vector2(x, middle.Y - half.Y), new Vector2(x, middle.Y + half.Y), room.Doors.Contains((side, 0)));
        }

        void Side(Vector2 from, Vector2 to, bool hasDoor)
        {
            var across = from.X == to.X ? new Vector2(Wall / 2, 0) : new Vector2(0, Wall / 2);
            if (!hasDoor)
            {
                Slab(input, level, WallMaterial, from - across, to + across, -FloorThickness, height);
                return;
            }

            var door = from.X == to.X ? new Vector2(0, CorridorWidth / 2) : new Vector2(CorridorWidth / 2, 0);
            var center = (from + to) / 2;
            Slab(input, level, WallMaterial, from - across, center - door + across, -FloorThickness, height);
            Slab(input, level, WallMaterial, center + door - across, to + across, -FloorThickness, height);
            Slab(input, level, WallMaterial, center - door - across, center + door + across, CorridorHeight, height);
        }
    }

    private static void Corridor(GeneratorInput input, GeneratedLevel level, Room from, Room to, bool alongX)
    {
        var (start, end) = alongX
            ? (from.Middle.X + from.Half.X, to.Middle.X - to.Half.X)
            : (from.Middle.Y + from.Half.Y, to.Middle.Y - to.Half.Y);
        Passage(input, level, from.Middle, start, end, start + Wall, end - Wall, alongX);
    }

    /// <summary>The way in, which sticks out up to the edge of the grid.</summary>
    private static void Porch(GeneratorInput input, GeneratedLevel level, Room entrance)
    {
        var (start, end) = (-input.Whole(Rows) * input[Pitch] / 2, entrance.Middle.Y - entrance.Half.Y);
        Passage(input, level, entrance.Middle, start, end, start, end - Wall, alongX: false);
    }

    /// <summary>The floor goes through the doorways, walls and ceiling only up to the rooms' walls.</summary>
    private static void Passage(GeneratorInput input, GeneratedLevel level, Vector2 middle, f32 floorFrom, f32 floorTo, f32 from, f32 to, bool alongX)
    {
        const f32 side = CorridorWidth / 2;
        Part(CorridorMaterial, floorFrom, floorTo, -side, side, -FloorThickness, 0);
        if (to <= from) return;
        Part(WallMaterial, from, to, -side - Wall, side + Wall, CorridorHeight, CorridorHeight + RoofThickness);
        Part(WallMaterial, from, to, -side - Wall, -side, -FloorThickness, CorridorHeight);
        Part(WallMaterial, from, to, side, side + Wall, -FloorThickness, CorridorHeight);

        void Part(SlotField material, f32 start, f32 end, f32 left, f32 right, f32 bottom, f32 top) => Slab(input, level, material,
            alongX ? new Vector2(start, middle.Y + left) : new Vector2(middle.X + left, start),
            alongX ? new Vector2(end, middle.Y + right) : new Vector2(middle.X + right, end), bottom, top);
    }

    private static void Furnish(GeneratorInput input, GeneratedLevel level, Room room, f32 height, GeneratorRandom random, bool isEntrance)
    {
        var name = $"Room{room.Column}-{room.Row}";
        var small = MathF.Min(room.Half.X, room.Half.Y);
        if (!isEntrance && random.Chance(0.3f) && input.One(Fire) is { IsEmpty: false } fire)
            level.Spawn($"{name}Fire", fire, At(room.Middle, 0), Quaternion.Identity);
        else
        {
            var lamp = At(room.Middle, height - 0.35f);
            level.Light($"{name}Lamp", lamp, random.Pick(LampColors), input[Brightness], MathF.Max(room.Half.X, room.Half.Y) * 2);
            if (input.One(LampMaterial) is { IsEmpty: false } glow)
                level.Box(input, Block, glow, lamp + new Vector3(0, 0.25f, 0), new Vector3(0.5f, 0.12f, 0.5f), GeneratedCollision.None, castShadows: false);
        }

        if (small > 3.6f && input.One(Pillar) is { IsEmpty: false } pillar)
        {
            var material = input.One(PillarMaterial) is { IsEmpty: false } own ? own : input.One(WallMaterial);
            var scale = input.ScaleTo(pillar, new Vector3(0.5f, height, 0.5f));
            var bottom = input.BoundsOf(pillar).Min.Y * scale.Y;
            foreach (var x in (ReadOnlySpan<i32>)[-1, 1])
                foreach (var z in (ReadOnlySpan<i32>)[-1, 1])
                    level.Place(pillar, At(room.Middle + new Vector2(x * (room.Half.X - 1.1f), z * (room.Half.Y - 1.1f)), -bottom),
                        Quaternion.Identity, scale, material: material);
        }

        // Between the way from door to door and the corner, where nobody has to get through.
        if (input[Clutter] is { Count: > 0 } clutter && small > 3 && random.Chance(0.7f))
        {
            var corner = new Vector2(random.Chance(0.5f) ? 1 : -1, random.Chance(0.5f) ? 1 : -1);
            level.Spawn($"{name}Clutter", random.Pick(clutter), At(room.Middle + corner * (room.Half * 0.5f + new Vector2(0.3f)), input[ClutterHeight]),
                GeneratorMath.Yaw(random.Between(0f, 360f)));
        }
    }

    private static void Slab(GeneratorInput input, GeneratedLevel level, SlotField material, Vector2 min, Vector2 max, f32 bottom, f32 top) =>
        level.Box(input, Block, input.One(material), At((min + max) / 2, (bottom + top) / 2), new Vector3(max.X - min.X, top - bottom, max.Y - min.Y));

    private static Vector3 At(Vector2 place, f32 height) => new(place.X, height, place.Y);
}
