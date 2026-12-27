using System.Runtime.InteropServices;
using Engine.Common.Core.Ecs;
using Engine.Interception;

namespace Engine.Common.Core.SpacialPartitioning;

/// <summary>
/// The entities in one chunk, in the order they joined, and enough history to say who joined and left since a version
/// of the world (<see cref="EcsWorld.Version"/>). Servers stream chunks from that: every player has its own version, so
/// a player can be served as rarely as needed without missing a change.
/// </summary>
/// <remarks>Both ends keep this order, because <see cref="EntityColumns"/> lists members by it.</remarks>
[ExcludeFromInterception]
public sealed class SpatialChunk
{
    private const i32 MinHistory = 64;

    private readonly Lock _lock = new();
    private readonly List<EntityId> _entities = [];

    /// <summary>When each of <see cref="_entities"/> joined; never decreases, because members join at the end.</summary>
    private readonly List<u32> _joined = [];
    private readonly List<(EntityId Entity, u32 Joined, u32 Left)> _left = [];
    private u32 _forgotten;

    /// <summary>The members in order. A view: adding or removing a member invalidates it.</summary>
    public ReadOnlySpan<EntityId> Entities => CollectionsMarshal.AsSpan(_entities);

    /// <summary>The version of the last change to the members or, as far as <see cref="Touch"/> was called, to their components.</summary>
    public u32 LastChanged { get; private set; }

    /// <param name="version">The world version the change happens in; must not go back.</param>
    public void Add(EntityId entityId, u32 version)
    {
        using var _ = UseLock();
        _entities.Add(entityId);
        _joined.Add(version);
        Touch(version);
    }

    /// <returns>False if the entity wasn't a member.</returns>
    /// <inheritdoc cref="Add"/>
    public bool Remove(EntityId entityId, u32 version)
    {
        using var _ = UseLock();
        var index = _entities.IndexOf(entityId);
        if (index < 0) return false;
        ForgetOldHistory();
        _left.Add((entityId, _joined[index], version));
        _entities.RemoveAt(index);
        _joined.RemoveAt(index);
        Touch(version);
        return true;
    }

    /// <summary>Notes that a member's components changed in <paramref name="version"/>.</summary>
    public void Touch(u32 version) => LastChanged = version;

    /// <summary>
    /// Whether the members that left after <paramref name="version"/> are all still known. If not, someone who last
    /// looked then needs the whole chunk again.
    /// </summary>
    public bool RemembersSince(u32 version) => version >= _forgotten;

    /// <summary>How many of <see cref="Entities"/>, from the start, were already members at <paramref name="version"/>.</summary>
    public i32 MembersSince(u32 version)
    {
        var count = _joined.Count;
        while (count > 0 && _joined[count - 1] > version) count--;
        return count;
    }

    /// <summary>
    /// Appends the entities that were members at <paramref name="version"/> and left after it. One that came back is
    /// also among the new members, so a reader applies the ones that left first.
    /// </summary>
    public void CollectLeft(u32 version, List<EntityId> left)
    {
        for (var i = _left.Count - 1; i >= 0 && _left[i].Left > version; i--)
        {
            if (_left[i].Joined <= version) left.Add(_left[i].Entity);
        }
    }

    public Lock.Scope UseLock() => _lock.EnterScope();

    /// <summary>Resending a chunk costs about its member count, so remembering more departures than that is no gain.</summary>
    private void ForgetOldHistory()
    {
        if (_left.Count < i32.Max(MinHistory, _entities.Count)) return;
        var drop = _left.Count / 2;
        _forgotten = _left[drop - 1].Left;
        _left.RemoveRange(0, drop);
    }
}
