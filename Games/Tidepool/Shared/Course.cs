using System.Numerics;

namespace Tidepool;

/// <summary>
/// Where a player is, worked out by its own client: players move by the rules (<see cref="TerrainMap.Move"/>), so between
/// two <see cref="ITideClient.Steered"/> nobody has to be told.
/// </summary>
public sealed class Course(TerrainMap map)
{
    private readonly List<(u32 Number, Vector2 Direction, u64 Since)> _asked = [];
    private u32 _lastNumber;

    /// <summary>The player is <see cref="At"/> at the start of this tick, as the server has it.</summary>
    public u64 Tick { get; private set; }

    public Vector2 At { get; private set; }

    /// <summary>The newest the server is known to go by.</summary>
    public Vector2 Direction { get; private set; }

    /// <summary>Of <see cref="Direction"/>; those asked for later count up from it.</summary>
    public u32 Number { get; private set; }

    public Craft Craft { get; private set; }

    /// <summary>Whether the server has told where the player is and since when.</summary>
    public bool IsSure { get; private set; }

    /// <summary>Whether the server has yet to answer to a direction.</summary>
    public bool IsWaiting => _asked.Count > 0;

    public void Start(u64 tick, Vector2 at)
    {
        _asked.Clear();
        (Tick, At, Direction, Number, Craft, IsSure) = (tick, at, Vector2.Zero, 0, Craft.Foot, false);
    }

    /// <param name="since">The tick from which <see cref="Expected"/> goes by it.</param>
    /// <returns>The number for <see cref="ITidePlayer.Steer"/>.</returns>
    public u32 Steer(Vector2 direction, u64 since)
    {
        // What the server makes of it, which may differ in the last bit.
        _asked.Add((++_lastNumber, TerrainMap.Unit(direction), since));
        return _lastNumber;
    }

    /// <summary>Goes on in the direction the server has.</summary>
    public void MoveTo(u64 tick)
    {
        for (; Tick < tick; Tick++)
            if (Direction != Vector2.Zero) At = map.Move(At, Direction, Craft);
    }

    /// <summary>Takes in an <see cref="ITideClient.Steered"/>.</summary>
    /// <returns>Whether the player was where it should be. True if that can't be told, as this is ahead of the server's tick.</returns>
    public bool Steered(u64 tick, u32 number, Vector2 at, Craft craft)
    {
        var fits = true;
        if (IsSure)
        {
            // It went on in the old direction until then.
            MoveTo(tick);
            fits = Tick != tick || At == at;
        }

        // Told again with the same number, only its craft changed.
        if (number != Number) Direction = _asked.Find(asked => asked.Number == number).Direction;
        _asked.RemoveAll(asked => asked.Number <= number);
        (Tick, At, Craft, Number, IsSure) = (tick, at, craft, number, true);
        return fits;
    }

    /// <summary>Where the player will turn out to be if the server hears of every direction in time.</summary>
    /// <param name="time">In ticks, with the part of the next one that has passed.</param>
    public Vector2 Expected(f64 time)
    {
        var (at, direction, next) = (At, Direction, 0);
        for (var tick = Tick; tick <= time; tick++)
        {
            for (; next < _asked.Count && _asked[next].Since <= tick; next++) direction = _asked[next].Direction;
            if (direction == Vector2.Zero) continue;
            var to = map.Move(at, direction, Craft);
            if (tick + 1 > time) return Vector2.Lerp(at, to, (f32)(time - tick));
            at = to;
        }

        return at;
    }
}
