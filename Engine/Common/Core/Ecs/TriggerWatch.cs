using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Common.Physics;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>Game code that wants to know what goes into a level's triggers. Called with the world's lock held.</summary>
public interface ITriggerListener
{
    /// <summary>Whether it wants to hear about this one. Asked once for each level that is loaded.</summary>
    bool Watches(LevelTriggerVolume trigger);

    void Entered(LevelTriggerVolume trigger, EntityId entity);

    /// <summary>
    /// The entity went out, or it, its body or the trigger is gone; it may not exist any more. One that another server
    /// takes over leaves here and enters there.
    /// </summary>
    void Left(LevelTriggerVolume trigger, EntityId entity);
}

/// <summary>
/// Tells <see cref="ITriggerListener"/>s which bodies are in a level's triggers: those whose mass centre is, like for
/// the effects of a <see cref="PhysicsVolume"/>. Costs nothing for triggers nobody watches.
/// </summary>
/// <remarks>
/// A body that flies through a trigger within one step isn't noticed; make triggers thicker than that.
/// </remarks>
/// <param name="ignored">Entities it doesn't tell about, such as copies of another server's.</param>
[ExcludeFromInterception]
public sealed class TriggerWatch(EcsPhysics physics, IReadOnlyList<ITriggerListener> listeners, Func<EntityId, bool>? ignored = null)
{
    private sealed class Watched(LevelTriggerVolume trigger, ITriggerListener listener)
    {
        public readonly LevelTriggerVolume Trigger = trigger;
        public readonly ITriggerListener Listener = listener;
        public readonly LayerMask Layers = LevelColliders.LayersOf(trigger);
        public readonly PhysicsVolume Box = new(new RigidTransform(trigger.Position, Quaternion.Normalize(trigger.Rotation)),
            Vector3.Abs(trigger.Size) / 2);

        public List<EntityId> Inside = [];
    }

    private List<Watched> _watched = [];
    private IReadOnlyList<LevelTriggerVolume>? _triggers;
    private readonly List<BodyId> _bodies = [];
    private List<EntityId> _now = [];

    /// <summary>Looks who came and went. Call after a physics step.</summary>
    /// <param name="triggers">The level's; another list is another level, whose triggers start empty.</param>
    public void Update(IReadOnlyList<LevelTriggerVolume> triggers)
    {
        if (!ReferenceEquals(_triggers, triggers)) Replace(triggers);
        foreach (var watched in _watched)
        {
            _bodies.Clear();
            _now.Clear();
            physics.Physics.Find(watched.Box.Bounds, _bodies);
            foreach (var id in _bodies)
            {
                ref readonly var body = ref physics.Physics.Get(id);
                if (!watched.Layers.Contains(body.Layer) || !watched.Box.Contains(body.Center)) continue;
                if (physics.TryGetEntity(id, out var entity) && ignored?.Invoke(entity) != true) _now.Add(entity);
            }

            // Listeners may change the world, but not what is in the lists.
            (watched.Inside, _now) = (_now, watched.Inside);
            foreach (var entity in _now)
                if (!watched.Inside.Contains(entity)) watched.Listener.Left(watched.Trigger, entity);
            foreach (var entity in watched.Inside)
                if (!_now.Contains(entity)) watched.Listener.Entered(watched.Trigger, entity);
        }
    }

    private void Replace(IReadOnlyList<LevelTriggerVolume> triggers)
    {
        _triggers = triggers;
        var before = _watched;
        _watched = [.. from trigger in triggers from listener in listeners where listener.Watches(trigger) select new Watched(trigger, listener)];
        foreach (var old in before)
            foreach (var entity in old.Inside) old.Listener.Left(old.Trigger, entity);
    }
}
