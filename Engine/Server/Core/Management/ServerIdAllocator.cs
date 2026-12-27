using Engine.Common.Core.SpacialPartitioning;

namespace Engine.Server.Core.Management;

/// <summary>
/// Hands out <see cref="ServerId"/>s in increasing order, wrapping past <see cref="u16.MaxValue"/> and skipping
/// <see cref="ServerId.Invalid"/>. A <c>NetEntId</c> names the server that created the entity and outlives a
/// handover, so an id is never handed out while in use, and stays unused for a cooldown after its server left:
/// a new server with it could collide with the old one's entities that other servers still hold.
/// </summary>
/// <remarks>Not thread safe.</remarks>
public sealed class ServerIdAllocator(TimeProvider time, TimeSpan cooldown)
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(5);

    private readonly HashSet<u16> _inUse = [];

    /// <summary>When each released id was released. Entries go once their id is handed out again.</summary>
    private readonly Dictionary<u16, i64> _released = [];

    private u16 _next = 1;

    public ServerIdAllocator() : this(TimeProvider.System, DefaultCooldown)
    {
    }

    /// <exception cref="InvalidOperationException">Every id is in use or cooling down.</exception>
    public ServerId Allocate()
    {
        for (var tried = 0; tried < u16.MaxValue; tried++)
        {
            var id = _next;
            _next = id == u16.MaxValue ? (u16)1 : (u16)(id + 1);
            if (_inUse.Contains(id)) continue;
            if (_released.TryGetValue(id, out var releasedAt))
            {
                if (time.GetElapsedTime(releasedAt) < cooldown) continue;
                _released.Remove(id);
            }

            _inUse.Add(id);
            return new ServerId(id);
        }

        throw new InvalidOperationException("Every server id is in use or was released too recently to hand out again.");
    }

    /// <summary>Starts <paramref name="id"/>'s cooldown. Ids not handed out are ignored.</summary>
    public void Release(ServerId id)
    {
        if (_inUse.Remove(id.Value))
            _released[id.Value] = time.GetTimestamp();
    }
}
