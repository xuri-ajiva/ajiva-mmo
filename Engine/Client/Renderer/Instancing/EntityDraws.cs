using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Engine.Interception;

namespace Engine.Client.Renderer.Instancing;

/// <summary>
/// Everything a world draws of its entities this frame. A draw only gets in together with the entities it shows, so what
/// tools do with entities on the screen is done here for all of them, whatever draws them: finding the one under a pixel,
/// the box around one, and tinting them. Use from the render thread.
/// </summary>
[ExcludeFromInterception]
public sealed class EntityDraws(NClientEcsWorld world)
{
    /// <param name="Entities">Whom each instance shows, or null if there is one, showing <paramref name="Entity"/>.</param>
    private readonly record struct Entry(PbrInstancedMeshBuffer Draw, EntityId Entity, List<EntityId>? Entities)
    {
        public i32 Count => Math.Min(Entities?.Count ?? 1, Draw._instanceInfos.Count);
        public EntityId this[i32 instance] => Entities is null ? Entity : Entities[instance];
    }

    private readonly List<Entry> _entries = [];
    private bool _tinted;

    /// <summary>Tints entities by the chunk they are in, as emission over their material.</summary>
    public bool ChunkColors { get; set; }

    public i32 Count => _entries.Count;

    /// <summary>Adds a draw whose only instance shows <paramref name="entity"/>.</summary>
    public void Add(PbrInstancedMeshBuffer draw, EntityId entity) => Add(new Entry(draw, entity, null));

    /// <summary>Adds a draw whose instances show <paramref name="entities"/>, in that order.</summary>
    /// <param name="entities">Not copied: it must stay as it is until the next frame.</param>
    public void Add(PbrInstancedMeshBuffer draw, List<EntityId> entities) => Add(new Entry(draw, default, entities));

    private void Add(Entry entry)
    {
        _entries.Add(entry);
        entry.Draw.Material.ObjectId = (u32)_entries.Count;
    }

    /// <summary>Forgets the last frame's draws.</summary>
    internal void Begin() => _entries.Clear();

    /// <summary>Puts the draws from <paramref name="first"/> on into <paramref name="target"/>.</summary>
    internal void CopyTo(List<PbrInstancedMeshBuffer> target, i32 first)
    {
        for (var i = first; i < _entries.Count; i++) target.Add(_entries[i].Draw);
    }

    /// <summary>Tints the instances, once all draws are there.</summary>
    internal void Tint()
    {
        if (!ChunkColors && !_tinted) return;
        using var sync = world.Sync.EnterScope();
        var grid = ChunkColors ? world.Grid : null;
        foreach (var entry in _entries)
        {
            var instances = entry.Draw.InstanceInfos;
            entry.Draw.InstancesEdited();
            for (var i = 0; i < entry.Count; i++)
                instances[i].HighlightColorRef = grid is not null && world.Position.TryGet(entry[i], out var at)
                    ? ChunkColor(grid.GetChunkCoord(at.Value, at.Level))
                    : default;
        }

        _tinted = grid is not null;
    }

    /// <summary>The entity a pixel with these ids shows, or <see cref="EntityId.Invalid"/>.</summary>
    public EntityId At(u32 objectId, u32 instance)
    {
        if (objectId == 0 || objectId > (u32)_entries.Count) return EntityId.Invalid;
        var entry = _entries[(i32)objectId - 1];
        return instance < (u32)entry.Count ? entry[(i32)instance] : EntityId.Invalid;
    }

    /// <summary>The boxes around everything drawn of <paramref name="entities"/>, where it is drawn.</summary>
    public List<DrawnBox> BoxesOf(IReadOnlySet<EntityId> entities)
    {
        List<DrawnBox> boxes = [];
        foreach (var entry in _entries)
        {
            var instances = entry.Draw.InstanceInfos;
            for (var i = 0; i < entry.Count; i++)
            {
                if (!entities.Contains(entry[i])) continue;
                var transform = instances[i].GetTransform();
                if (transform == default) continue; // hidden, such as the own player in first person
                var mesh = entry.Draw.Mesh.Geometry;
                boxes.Add(new DrawnBox(mesh.Center - mesh.HalfExtents, mesh.Center + mesh.HalfExtents, transform));
            }
        }

        return boxes;
    }

    /// <summary>Adds everyone who is drawn to <paramref name="entities"/>.</summary>
    public void CollectEntities(HashSet<EntityId> entities)
    {
        foreach (var entry in _entries)
            for (var i = 0; i < entry.Count; i++)
                entities.Add(entry[i]);
    }

    /// <summary>The tint of a chunk, which none of its neighbours has.</summary>
    public static Vector4 ChunkColor(ChunkCoord chunk)
    {
        var colors = IRenderableInstanceCollectionBuilder.ColorPallet;
        var index = (chunk.X * 7 + chunk.Y * 3 + chunk.Z * 11) % colors.Length;
        return colors[index < 0 ? index + colors.Length : index];
    }
}

/// <summary>A box in the space that <paramref name="Transform"/> places in the world.</summary>
public readonly record struct DrawnBox(Vector3 Min, Vector3 Max, Matrix4x4 Transform);
