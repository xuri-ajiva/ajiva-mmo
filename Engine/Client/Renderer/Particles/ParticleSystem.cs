using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Ecs;
using GlmSharp;

namespace Engine.Client.Renderer.Particles;

/// <summary>Transient point light injected by explosions or laser impacts.</summary>
internal struct ParticleFlashLight(Vector3 position, Vector3 color, f32 radius, f32 lifetime)
{
    public Vector3 Position = position;
    public Vector3 Color = color;
    public f32 Radius = radius;
    public f32 Lifetime = lifetime;
    public f32 Age;
}

/// <summary>
/// CPU control surface for the GPU particle system: manages the particle type table, active emitters, one-shot bursts,
/// P8c debris fields, stir impulses, and transient flash lights.
/// </summary>
public sealed class ParticleSystem
{
    public const i32 MaxTypes = 32;
    public const u32 DefaultMaxParticles = 131_072;

    private readonly ParticleType[] _types = new ParticleType[MaxTypes];
    private readonly ParticleTypeGpu[] _gpuTypes = new ParticleTypeGpu[MaxTypes];
    private readonly List<(u64 Id, ParticleEmitter Emitter)> _emitters = [];
    private readonly List<ParticleEmitBatch> _pendingBatches = [];
    private readonly List<ParticleStirImpulse> _pendingStirs = [];
    private readonly List<ParticleFlashLight> _flashLights = [];
    private readonly List<ParticleFlashLight> _frameLights = [];
    private i32 _typeCount;
    private u64 _nextEmitterId = 1;
    private u32 _batchSeed = 1;
    private bool _typesDirty = true;
    private bool _resetRequested;

    public ParticleSystem()
    {
        foreach (var type in ParticleEffects.BuildDefaultTypes())
            RegisterType(type);
    }

    public bool Enabled { get; set; } = true;
    public bool Paused { get; set; }
    public f32 TimeScale { get; set; } = 1f;
    public bool Collision { get; set; } = true;
    public bool FlashLights { get; set; } = true;
    /// <summary>When true, emissive particles with <see cref="ParticleType.LightRadius"/> &gt; 0 light nearby geometry and fog via the GPU light clipmap.</summary>
    public bool ParticleLights { get; set; } = true;
    public Vector3 Gravity { get; set; } = new(0f, -9.81f, 0f);
    public Vector3 Wind { get; set; } = new(0.8f, 0f, 0.3f);
    public u32 MaxParticles { get; set; } = DefaultMaxParticles;
    public bool ReadStats { get; set; }
    public ParticleStats? LatestStats { get; internal set; }

    /// <summary>How often <see cref="Clear"/> was called, for whoever adds emitters and should add them again.</summary>
    internal u32 Clears { get; private set; }

    public i32 EmitterCount => _emitters.Count;
    public IReadOnlyList<(u64 Id, ParticleEmitter Emitter)> Emitters => _emitters;

    /// <summary>Registers a new particle type and returns its index (0..31).</summary>
    public i32 RegisterType(ParticleType type)
    {
        if (_typeCount >= MaxTypes)
            throw new InvalidOperationException($"At most {MaxTypes} particle types are supported.");
        var index = _typeCount++;
        _types[index] = type;
        _gpuTypes[index] = type.ToGpu();
        _typesDirty = true;
        return index;
    }

    /// <summary>Replaces an existing particle type at <paramref name="index"/>.</summary>
    public void SetType(i32 index, ParticleType type)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, MaxTypes);
        if (index >= _typeCount) _typeCount = index + 1;
        _types[index] = type;
        _gpuTypes[index] = type.ToGpu();
        _typesDirty = true;
    }

    public ParticleType GetType(i32 index) => _types[index];

    /// <summary>Adds a persistent or timed emitter and returns a handle to remove it later.</summary>
    public ParticleEmitterHandle Add(ParticleEmitter emitter)
    {
        var id = _nextEmitterId++;
        _emitters.Add((id, emitter));
        return new ParticleEmitterHandle(id);
    }

    public bool Remove(ParticleEmitterHandle handle)
    {
        for (var i = 0; i < _emitters.Count; i++)
        {
            if (_emitters[i].Id != handle.Id) continue;
            _emitters.RemoveAt(i);
            return true;
        }

        return false;
    }

    /// <summary>Removes all emitters and resets the GPU particle pool on the next frame.</summary>
    public void Clear()
    {
        _emitters.Clear();
        _pendingBatches.Clear();
        _pendingStirs.Clear();
        _flashLights.Clear();
        _resetRequested = true;
        Clears++;
    }

    /// <summary>Spawns a one-shot burst of a built-in preset.</summary>
    public void Burst(ParticleEffectKind effect, Vector3 position, Vector3 direction, f32 scale = 1f) =>
        ParticleEffects.SpawnBurst(this, effect, position, direction, scale);

    /// <summary>Queues a raw GPU emit batch for the next frame.</summary>
    public void QueueBatch(ParticleEmitBatch batch)
    {
        if (batch.Count == 0) return;
        if (batch.Seed == 0) batch.Seed = unchecked(_batchSeed++ * 2654435761u);
        _pendingBatches.Add(batch);
    }

    /// <summary>Applies a local velocity impulse to nearby particles (and wakes resting debris).</summary>
    public void Stir(Vector3 position, Vector3 impulse, f32 radius = 4f, f32 radialPush = 2.5f)
    {
        if (radius <= 0f) return;
        _pendingStirs.Add(new ParticleStirImpulse
        {
            Position = new vec3(position.X, position.Y, position.Z),
            Radius = radius,
            Impulse = new vec3(impulse.X, impulse.Y, impulse.Z),
            RadialPush = radialPush,
        });
    }

    /// <summary>
    /// Creates a P8c debris field in a box volume: immediately populates chunks and attaches a gentle emitter for
    /// settling or whirling debris.
    /// </summary>
    public DebrisField AddDebrisField(Vector3 center, Vector3 halfExtents, DebrisKind kind, f32 density = 1f,
        DebrisMotion motion = DebrisMotion.Settling)
    {
        var typeIndex = ParticleEffects.DebrisTypeFor(kind, motion);
        var volume = MathF.Max(halfExtents.X * halfExtents.Y * halfExtents.Z * 8f, 1f);
        var initialCount = (u32)Math.Clamp(volume * 14f * Math.Max(density, 0.1f), 24f, 2000f);
        var (speedMin, speedMax) = motion switch
        {
            DebrisMotion.Still => (0.05f, 0.25f),
            DebrisMotion.Settling => (0.4f, 2.2f),
            DebrisMotion.Whirl => (2.0f, 4.5f),
            _ => (0.2f, 1.0f),
        };

        QueueBatch(ParticleEffects.Batch(
            typeIndex, center, Vector3.UnitY, initialCount, speedMin, speedMax, MathF.PI,
            sizeScale: 1f, EmitterShape.Box, halfExtents, lifeScale: motion == DebrisMotion.Still ? 4f : 1.5f));

        var emitter = new ParticleEmitter
        {
            Name = $"Debris ({kind}, {motion})",
            TypeIndex = typeIndex,
            Position = center,
            Direction = Vector3.UnitY,
            Shape = EmitterShape.Box,
            ShapeSize = halfExtents,
            Rate = motion == DebrisMotion.Whirl ? 24f * density : motion == DebrisMotion.Settling ? 8f * density : 0f,
            SpeedMin = speedMin,
            SpeedMax = speedMax,
            SpreadAngle = MathF.PI,
            Enabled = motion != DebrisMotion.Still,
        };
        var handle = Add(emitter);
        return new DebrisField(this, handle, center, halfExtents, kind, density, motion);
    }

    internal void AddFlashLight(Vector3 position, Vector3 color, f32 radius, f32 lifetime)
    {
        if (!FlashLights || lifetime <= 0f || radius <= 0f) return;
        _flashLights.Add(new ParticleFlashLight(position, color, radius, lifetime));
    }

    /// <summary>How much time passes for particles in a frame.</summary>
    internal f32 Scaled(f32 deltaTime) => Paused ? 0f : Math.Max(deltaTime, 0f) * Math.Max(TimeScale, 0f);

    internal ReadOnlySpan<ParticleFlashLight> StepFlashLights(f32 deltaTime)
    {
        var dt = Scaled(deltaTime);
        _frameLights.Clear();
        if (!Enabled || !FlashLights) return [];

        for (var i = _flashLights.Count - 1; i >= 0; i--)
        {
            var f = _flashLights[i];
            f.Age += dt;
            if (f.Age >= f.Lifetime) _flashLights.RemoveAt(i);
            else
            {
                _flashLights[i] = f;
                _frameLights.Add(f);
            }
        }

        return CollectionsMarshal.AsSpan(_frameLights);
    }

    /// <summary>Lists the emitters whose particles light their surroundings, and how far that light reaches.</summary>
    internal void ListLit(List<(u64 Id, Vector3 Position, f32 Reach)> emitters)
    {
        emitters.Clear();
        if (!Enabled || !ParticleLights) return;
        foreach (var (id, emitter) in _emitters)
        {
            var type = _types[emitter.TypeIndex];
            if (!emitter.Enabled || type.LightRadius <= 0 || type.LightIntensity <= 0) continue;
            // From where the particles are, not from the logs or the bowl they come out of.
            const f32 lift = 0.35f;
            // Particles as far away as their light reaches still use the emitter's shadows.
            emitters.Add((id, emitter.Position + Vector3.Normalize(emitter.Direction) * lift, type.LightRadius * 2));
        }
    }

    internal bool ConsumeTypesDirty(out ReadOnlySpan<ParticleTypeGpu> gpuTypes)
    {
        gpuTypes = _gpuTypes;
        if (!_typesDirty) return false;
        _typesDirty = false;
        return true;
    }

    internal bool ConsumeResetRequested()
    {
        if (!_resetRequested) return false;
        _resetRequested = false;
        return true;
    }

    /// <summary>Advances continuous emitters and returns the batches and stir impulses for this frame.</summary>
    internal u32 CollectFrameWork(f32 deltaTime, out ReadOnlySpan<ParticleEmitBatch> batches,
        out ReadOnlySpan<ParticleStirImpulse> stirs)
    {
        var dt = Scaled(deltaTime);
        if (dt > 0f)
        {
            for (var i = _emitters.Count - 1; i >= 0; i--)
            {
                var emitter = _emitters[i].Emitter;
                if (!emitter.Enabled) continue;

                emitter.Age += dt;
                if (emitter.Lifetime > 0f && emitter.Age >= emitter.Lifetime)
                {
                    _emitters.RemoveAt(i);
                    continue;
                }

                if (emitter.Rate <= 0f) continue;
                emitter.Accumulator += emitter.Rate * dt;
                var count = (u32)MathF.Floor(emitter.Accumulator);
                if (count == 0) continue;
                emitter.Accumulator -= count;
                QueueBatch(ParticleEffects.Batch(
                    emitter.TypeIndex, emitter.Position, emitter.Direction, count,
                    emitter.SpeedMin, emitter.SpeedMax, emitter.SpreadAngle, emitter.SizeScale,
                    emitter.Shape, emitter.ShapeSize, emitter.ColorTint, emitter.LifeScale, emitter.RandomHue,
                    emitter.OriginOffset));
            }
        }

        var span = CollectionsMarshal.AsSpan(_pendingBatches);
        u32 totalThreads = 0;
        for (var i = 0; i < span.Length; i++)
        {
            span[i].FirstThread = totalThreads;
            totalThreads += span[i].Count;
        }

        batches = span;
        stirs = CollectionsMarshal.AsSpan(_pendingStirs);
        return totalThreads;
    }

    internal void ClearFrameQueues()
    {
        _pendingBatches.Clear();
        _pendingStirs.Clear();
    }
}
