namespace Tidepool.Server;

/// <summary>What a player owns.</summary>
public sealed class Purse
{
    public i64 Cents { get; set; }

    /// <summary>All it ever got from <see cref="ITidePlayer.Use"/>; spending doesn't lower it.</summary>
    public i64 FromUse { get; set; }

    /// <summary>The best of the <see cref="GameData.Boats"/> it has.</summary>
    public i32 Boat { get; set; }

    public List<StoredFish> Cooler { get; } = [];

    /// <summary>A bit for each species it ever caught.</summary>
    public u32 Species { get; set; }

    /// <summary>Its heaviest of each species, in hundredths of a pound.</summary>
    public i32[] Best { get; } = new i32[GameData.Instance.Species.Count];

    /// <summary>The sum of the cards it took, for each <see cref="StatId"/>.</summary>
    public f64[] Stats { get; } = new f64[FishRules.StatCount];

    public BoxCount[] Boxes { get; } = new BoxCount[GameData.Instance.Boxes.Count];

    /// <summary>Of the open box, until the player takes one.</summary>
    public Card[]? Cards { get; set; }

    public bool IsCoolerFull => Cooler.Count >= GameData.Instance.Boats[Boat].Cooler;

    public f64 Effect(StatId stat) => FishRules.Effect(stat, Stats[(i32)stat]);
}
