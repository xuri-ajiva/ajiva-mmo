using System.Collections.Concurrent;
using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Common.Core.Systems;

namespace Tidepool.Bots;

/// <summary>Takes the calls for all bots of the process, and gives each to the one whose connection it came on.</summary>
public sealed class BotInbox : ITideClient, IWorldStream, IGatewayClient, IGatewayClockClient
{
    private readonly ConcurrentDictionary<IRpcContext, Bot> _bots = [];

    public Tally Tally { get; } = new();
    public RemoteClockSampler Clock { get; } = new();
    public string[] Servers { get; private set; } = [];
    public SpacialGridInfo? Grid { get; private set; }

    /// <summary>The newest any bot was told of.</summary>
    public (u64 Tick, Vector2 At) LatestHotspot { get; private set; }

    public void Add(Bot bot) => _bots[bot.Client] = bot;
    public void Remove(Bot bot) => _bots.TryRemove(bot.Client, out _);

    private Bot Current => _bots[RpcContext.Current];

    // ---- the game

    public void Welcome(u32 you, string name, Vector2 at) => Current.Welcome(you, at);
    public void Steered(u64 tick, u32 number, Vector2 at, Craft craft) => Current.Steered(tick, number, at, craft);
    public void Used(u32 number, u8 outcome, i64 total) => Current.Used(number);
    public void Refused(TideAction action, Refusal why) => Current.Refused(action, why);

    public void Hotspot(u64 tick, Vector2 at)
    {
        if (at != LatestHotspot.At && tick >= LatestHotspot.Tick) LatestHotspot = (tick, at);
    }

    public void CastOut(Vector2 at, Zone zone, bool frenzy) { }
    public void Nibble() { }
    public void Bite(i32 milliseconds) => Current.Bites();
    public void Hooked(u32 seed, FightRules rules) => Current.Hooked(seed, rules);
    public void Lost(LostReason reason, i32 species, WeightBand band) => Current.FishingEnded(caught: false);
    public void Caught(CatchReport report) => Current.FishingEnded(caught: true);

    public void Wallet(i64 cents, u8 boat, u32 species, ReadOnlySpan<StoredFish> cooler, ReadOnlySpan<f64> stats, ReadOnlySpan<BoxCount> boxes) { }
    public void Sold(i32 fish, i64 cents) { }
    public void Cards(u8 tier, ReadOnlySpan<Card> cards) { }
    public void Picked(Card card) { }
    public void News(NewsKind kind, string who, i32 species, i32 weight, WeightBand band, i32 detail) { }
    public void Map(u64 tick, ReadOnlySpan<Frenzy> frenzies, ReadOnlySpan<u8> players) { }
    public void Said(u32 who, string text) { }
    public void Names(ReadOnlySpan<u32> ids, string[] names) { }

    // ---- the world

    public void ChunkLoad(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components)
    {
        Tally.Received(SizeOf(entities.Length) + components.Length);
        Current.Observer?.Load(coord, entities, components);
    }

    public void ChunkUpdate(u64 tick, ChunkCoord coord, ReadOnlySpan<NetEntId> removed, ReadOnlySpan<NetEntId> moved,
        ReadOnlySpan<ChunkCoord> movedTo, ReadOnlySpan<NetEntId> added, ReadOnlySpan<u8> components)
    {
        Tally.Received(SizeOf(removed.Length + moved.Length + added.Length) + movedTo.Length * 16 + components.Length);
        Current.Observer?.Update(coord, removed, moved, added, components);
    }

    public void ChunkUnload(ChunkCoord coord) => Current.Observer?.Unload(coord);

    private static unsafe i32 SizeOf(i32 entities) => entities * sizeof(NetEntId);

    public void OwnEntity(NetEntId entity) { }
    public void Transferred(u64 tick, ReadOnlySpan<NetEntId> from, ReadOnlySpan<NetEntId> to) { }
    public void StructureCut(u64 tick, NetEntId structure, u32 cut, CutTool tool, ReadOnlySpan<i32> removed, i32 added, i32 loose) { }
    public void StructureState(u64 tick, NetEntId structure, u32 cuts, ReadOnlySpan<u8> state) { }
    public void PartState(u64 tick, NetEntId part, ReadOnlySpan<u8> pieces) { }

    // ---- the gateway

    public void LoadLevel(string levelName, SpacialGridInfo gridInfo, u64 worldSeed) => Grid = gridInfo;
    public void ServerList(string[] endpoints) => Servers = endpoints;

    public void Sample(i64 clientSentNs, i64 managerNs, i64 tickZeroNs, i64 tickIntervalNs) =>
        Clock.OnSample(clientSentNs, managerNs, tickZeroNs, tickIntervalNs);
}
