using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Common.Core.Ecs;

namespace Tidepool.Client;

/// <summary>A player as this client shows it.</summary>
/// <param name="At">In metres.</param>
/// <param name="Line">From the rod to the bobber, in metres, while it fishes.</param>
public readonly record struct ShownAngler(u32 Id, bool IsOwn, Vector3 At, Craft Craft, Activity Activity, (Vector3 Rod, Vector3 Bobber)? Line);

/// <summary>
/// Gives the players a server sends their looks: a mesh for what they go with, turned to where they go. Both follow from
/// what is sent anyway.
/// </summary>
public sealed class Anglers(NClientEcsWorld world)
{
    private readonly DenseStore<Angler> _anglers = (DenseStore<Angler>)world.Store<Angler>();
    private readonly ComponentStore<Velocity> _velocities = world.Store<Velocity>();

    /// <summary>Makes a new list each time, which others may keep.</summary>
    /// <param name="own">Where the player's own is, and where it goes.</param>
    public IReadOnlyList<ShownAngler> Update(Vector2? own, Vector2 direction, Craft craft)
    {
        List<ShownAngler> shown = [];
        using var sync = world.Sync.EnterScope();
        foreach (var entity in world.Query(_anglers, world.Position))
        {
            ref readonly var angler = ref _anglers.Get(entity);
            var isOwn = own is not null && world.IsOwnEntity(entity);
            var at = world.Position.Get(entity).Value;
            var way = _velocities.TryGet(entity, out var velocity) ? new Vector2(velocity.Linear.X, velocity.Linear.Z) : Vector2.Zero;
            var going = angler.Craft;
            if (isOwn)
            {
                (at, way, going) = (TideWorld.ToWorld(own!.Value), direction, craft);
                world.PredictedPosition.Set(entity, new PredictedPosition { Value = at });
            }

            if (angler.Activity != Activity.Idle) way = angler.Bobber;

            var look = Props.LookOf(going);
            if (!world.Renderable.TryGet(entity, out var had) || had.Mesh != look.Mesh) world.Renderable.Set(entity, look);
            (Vector3, Vector3)? line = null;
            if (way != Vector2.Zero)
            {
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.Atan2(way.Y, way.X));
                if (angler.Activity != Activity.Idle)
                    line = (at + Vector3.Transform(Props.RodTipOf(going), turn), at + new Vector3(way.X, 0, way.Y) * TideWorld.Scale - new Vector3(0, 0.25f, 0));
                if (!world.Rotation.TryGet(entity, out var faced) || faced.Value != turn) world.Rotation.Set(entity, new Rotation(turn));
            }

            shown.Add(new ShownAngler(angler.Id, isOwn, at, going, angler.Activity, line));
        }

        return shown;
    }
}
