using System.Numerics;
using Engine.Common.Core.Ecs;

namespace Tidepool.Server;

/// <summary>A player where it is: what moves and fishes there. What it owns wherever it goes is its <see cref="Purse"/>.</summary>
public sealed class TidePlayer(u32 id, string name, ITideClient client, EntityId entity, Vector2 at)
{
    public u32 Id { get; } = id;
    public string Name { get; } = name;
    public ITideClient Client { get; } = client;
    public EntityId Entity { get; } = entity;
    public Purse Purse { get; } = new();

    /// <summary>At the start of the next tick.</summary>
    public Vector2 At { get; set; } = at;

    /// <summary>Where it wants to go: a unit vector or zero.</summary>
    public Vector2 Direction { get; set; }

    /// <summary>How far it really went in the last tick, as its entity's velocity says.</summary>
    public Vector2 Step { get; set; }

    public Craft Craft { get; set; }

    /// <summary>The number of the newest direction it sent.</summary>
    public u32 Steered { get; set; }

    /// <summary>Whether it hasn't been told yet when that, or its craft, came to apply.</summary>
    public bool TellSteered { get; set; }

    public FishingCast? Cast { get; set; }

    /// <summary>The first ticks in which it can do these again.</summary>
    public u64 NextUse { get; set; }

    public u64 NextSay { get; set; }
}

/// <summary>A line in the water, from casting to landing the fish. The fish is drawn when it is cast.</summary>
public sealed record FishingCast(Vector2 At, Species Species, i32 Weight, WeightBand Band, bool Frenzy, u64 Bites, u64[] Nibbles)
{
    public Activity Phase { get; set; } = Activity.Waiting;

    /// <summary>How many of <see cref="Nibbles"/> the player was told.</summary>
    public i32 Nibbled { get; set; }

    /// <summary>The last tick in which the player can hook the fish.</summary>
    public u64 HookUntil { get; set; }

    /// <summary>When the fish lets go by itself, in a bite as in a fight.</summary>
    public u64 Ends { get; set; }

    public u32 Seed { get; set; }
    public FightRules Rules { get; set; }
    public u64 FightStarted { get; set; }
}
