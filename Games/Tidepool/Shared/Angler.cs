using System.Numerics;
using Engine.Common.Core.Ecs;

namespace Tidepool;

public enum Activity : u8
{
    Idle,
    Waiting,
    Biting,
    Fighting,
}

/// <summary>What everyone sees of a player, besides where it is and where it goes.</summary>
[EcsComponent(Storage = ComponentStorage.Dense, Sync = ComponentSync.Clients | ComponentSync.Workers)]
public partial struct Angler
{
    /// <summary>Names the player in calls.</summary>
    public u32 Id;

    public Craft Craft;
    public Activity Activity;

    /// <summary>From the player, in whole units. Only while it fishes.</summary>
    public sbyte BobberX, BobberY;

    public Vector2 Bobber
    {
        readonly get => new(BobberX, BobberY);
        set => (BobberX, BobberY) = ((sbyte)Math.Clamp(MathF.Round(value.X), -127, 127), (sbyte)Math.Clamp(MathF.Round(value.Y), -127, 127));
    }
}
