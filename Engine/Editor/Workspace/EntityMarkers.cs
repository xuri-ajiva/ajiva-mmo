using Engine.Client.Renderer.ClientCommon;
using System.Diagnostics;
using System.Numerics;
using Engine.Client.Renderer;
using Engine.Common.Core.Ecs;
using Hexa.NET.ImGui;

namespace Engine.Editor.Workspace;

/// <summary>
/// A dot for every entity nearby that has a place but isn't drawn, such as a light or an emitter, so that it can be seen
/// and clicked like the others.
/// </summary>
public sealed class EntityMarkers
{
    private const f32 Reach = 80, ClickRadius = 9;

    /// <summary>How long a list of entities is used; who is drawn rarely changes, and finding out walks all entities.</summary>
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMilliseconds(250);

    private static readonly u32 Color = ImGui.ColorConvertFloat4ToU32(new Vector4(0.85f, 0.85f, 0.9f, 0.85f));
    private static readonly u32 LightColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1, 0.85f, 0.4f, 0.9f));
    private static readonly u32 EmitterColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1, 0.5f, 0.75f, 0.9f));
    private static readonly u32 Outline = ImGui.ColorConvertFloat4ToU32(new Vector4(0, 0, 0, 0.7f));

    private readonly List<EntityId> _undrawn = [];
    private readonly HashSet<EntityId> _drawn = [];
    private i64 _refreshed;

    public void Draw(RenderWorld world, ViewportProjection screen)
    {
        var draw = ImGui.GetWindowDrawList();
        using var sync = world.World.Sync.EnterScope();
        if (_refreshed == 0 || Stopwatch.GetElapsedTime(_refreshed) > RefreshEvery) Refresh(world);
        foreach (var entity in _undrawn)
        {
            if (!TryPlace(world.World, screen, entity, out var at, out _)) continue;
            draw.AddCircleFilled(at, 5.5f, Outline);
            draw.AddCircleFilled(at, 4, world.World.Emitter.Has(entity) ? EmitterColor : world.World.PointLight.Has(entity) ? LightColor : Color);
        }
    }

    /// <summary>The marked entity at <paramref name="mouse"/> that is closest to the camera.</summary>
    public EntityId At(RenderWorld world, ViewportProjection screen, Vector2 mouse)
    {
        var (closest, closestDistance) = (EntityId.Invalid, f32.PositiveInfinity);
        using var sync = world.World.Sync.EnterScope();
        foreach (var entity in _undrawn)
            if (TryPlace(world.World, screen, entity, out var at, out var distance) && distance < closestDistance &&
                Vector2.Distance(at, mouse) <= ClickRadius)
                (closest, closestDistance) = (entity, distance);
        return closest;
    }

    internal void Refresh(RenderWorld world)
    {
        _refreshed = Stopwatch.GetTimestamp();
        _drawn.Clear();
        _undrawn.Clear();
        world.EntityDraws.CollectEntities(_drawn);
        foreach (var entity in world.World.Query(world.World.Position))
            if (!_drawn.Contains(entity))
                _undrawn.Add(entity);
    }

    private static bool TryPlace(NClientEcsWorld world, ViewportProjection screen, EntityId entity, out Vector2 at, out f32 distance)
    {
        (at, distance) = (default, 0);
        if (!world.Position.TryGet(entity, out var position)) return false;
        distance = Vector3.Distance(position.Value, screen.View.Position);
        return distance < Reach && screen.TryProject(position.Value, out at);
    }
}
