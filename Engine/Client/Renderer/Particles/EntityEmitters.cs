using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Common.Core.Ecs;
using Engine.Interception;

namespace Engine.Client.Renderer.Particles;

/// <summary>
/// Runs the <see cref="Emitter"/>s of a world's entities in its <see cref="ParticleSystem"/>. An emitter is activated
/// when this world first has it and whenever its component changes. Use from the render thread.
/// </summary>
[ExcludeFromInterception]
public sealed class EntityEmitters(NClientEcsWorld world, ParticleSystem particles)
{
    private sealed class Run(Emitter definition)
    {
        public readonly Emitter Definition = definition;
        public f32 Wait = definition.Delay;
        public bool Started;

        /// <summary>What emits, for <see cref="EmitterMode.Continuous"/>, and how far from the entity's emitter.</summary>
        public ParticleEmitter? Continuous;
        public ParticleEmitterHandle Handle;
        public Vector3 Lift;
    }

    private readonly Dictionary<EntityId, Run> _runs = [];
    private readonly List<EntityId> _gone = [];
    private u32 _clears;

    /// <summary>Activates all emitters again, with their delays.</summary>
    public void Restart()
    {
        foreach (var run in _runs.Values) Stop(run);
        _runs.Clear();
    }

    /// <summary>Starts, moves and stops emitters. Call every frame, before the particles are simulated.</summary>
    public void Update(f32 deltaTime)
    {
        if (!particles.Enabled || (world.Emitter.Count == 0 && _runs.Count == 0)) return;
        if (_clears != particles.Clears)
        {
            Restart();
            _clears = particles.Clears;
        }

        deltaTime = particles.Scaled(deltaTime);
        using var sync = world.Sync.EnterScope();
        _gone.Clear();
        foreach (var entity in _runs.Keys)
            if (!world.Emitter.Has(entity)) _gone.Add(entity);
        foreach (var entity in _gone)
        {
            Stop(_runs[entity]);
            _runs.Remove(entity);
        }

        foreach (var entity in world.Query(world.Emitter, world.Position))
        {
            ref readonly var definition = ref world.Emitter.Get(entity);
            if (!_runs.TryGetValue(entity, out var run) || !Same(run.Definition, definition))
            {
                if (run is not null) Stop(run);
                _runs[entity] = run = new Run(definition);
            }

            if (definition.Mode == EmitterMode.Off || !world.TryGetPlacement(entity, out var placement)) continue;
            var at = placement.Position + Vector3.Transform(definition.Offset, placement.Rotation);
            var turned = definition.Rotation == default ? Vector3.UnitY : Vector3.Transform(Vector3.UnitY, definition.Rotation);
            var up = Vector3.Transform(turned, placement.Rotation);
            if (!run.Started)
            {
                run.Wait -= deltaTime;
                if (run.Wait <= 0) Start(run, at, up);
            }
            else if (run.Continuous is { } emitter)
            {
                emitter.Position = at + run.Lift;
                if (ParticleEffects.IsDirected(definition.Effect)) emitter.Direction = up;
            }
        }
    }

    private void Start(Run run, Vector3 at, Vector3 up)
    {
        run.Started = true;
        var definition = run.Definition;
        var scale = definition.Scale == 0 ? 1 : definition.Scale;
        if (definition.Mode == EmitterMode.Once)
        {
            particles.Burst(definition.Effect, at, up, scale);
            return;
        }

        run.Continuous = ParticleEffects.CreateEmitter(definition.Effect, at, up, scale);
        run.Lift = run.Continuous.Position - at;
        run.Handle = particles.Add(run.Continuous);
    }

    /// <summary>The particles that are out live on.</summary>
    private void Stop(Run run)
    {
        if (run.Continuous is not null) particles.Remove(run.Handle);
    }

    private static bool Same(in Emitter a, in Emitter b) =>
        a.Effect == b.Effect && a.Mode == b.Mode && a.Delay == b.Delay && a.Scale == b.Scale && a.Offset == b.Offset &&
        a.Rotation == b.Rotation;
}
