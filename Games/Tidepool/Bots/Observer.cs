using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;

namespace Tidepool.Bots;

/// <summary>Keeps the world a bot is sent, as a client does, and tells where it sees whom.</summary>
public sealed class Observer(SpacialGridInfo grid)
{
    private readonly EcsWorld _world = new(EcsSide.Client);
    private readonly Dictionary<NetEntId, EntityId> _known = [];
    private readonly Dictionary<ChunkCoord, List<NetEntId>> _chunks = [];

    public void Load(ChunkCoord chunk, ReadOnlySpan<NetEntId> entities, ReadOnlySpan<u8> components)
    {
        _chunks[chunk] = [.. entities];
        Apply(chunk, components);
    }

    public void Update(ChunkCoord chunk, ReadOnlySpan<NetEntId> gone, ReadOnlySpan<NetEntId> moved, ReadOnlySpan<NetEntId> added,
        ReadOnlySpan<u8> components)
    {
        var members = _chunks[chunk];
        foreach (var entity in gone) members.Remove(entity);
        foreach (var entity in moved) members.Remove(entity);
        members.AddRange(added);
        Apply(chunk, components);
    }

    public void Unload(ChunkCoord chunk) => _chunks.Remove(chunk);

    private void Apply(ChunkCoord chunk, ReadOnlySpan<u8> components)
    {
        var members = _chunks[chunk].Select(entity =>
        {
            if (!_known.TryGetValue(entity, out var local)) _known[entity] = local = _world.CreateEntity();
            return local;
        }).ToArray();
        EntityColumns.Read(components, _world, members, ComponentSync.Clients, WireFrame.ForChunk(chunk, grid));
    }

    /// <summary>All players in the chunks it has, by <see cref="Angler.Id"/>.</summary>
    public Dictionary<u32, Vector2> Look()
    {
        var (anglers, positions) = ((DenseStore<Angler>)_world.Store<Angler>(), (DenseStore<Position>)_world.Store<Position>());
        var seen = new Dictionary<u32, Vector2>();
        foreach (var entity in _chunks.Values.SelectMany(members => members).Select(entity => _known[entity]))
            if (anglers.Has(entity)) seen[anglers.Get(entity).Id] = TideWorld.FromWorld(positions.Get(entity).Value);
        return seen;
    }
}
