using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Culling;
using Engine.Client.Renderer.Particles;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Shadows;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Interception;
using GlmSharp;

namespace Engine.Client.Renderer.PbrRenderer;

using Engine.Client.Renderer.Wgsl;

/// <summary>The sun, the loaded level's lights, those of entities, and optional extra lights.</summary>
[ExcludeFromInterception] // Runs over every light each frame.
internal class SceneLights
{
    /// <summary>At the full radius; smaller lights are dimmer, so the same place gets about as much light.</summary>
    private const f32 ExtraIntensity = 4;

    /// <summary>In metres, unless more than <see cref="MostOverlap"/> extra lights would then reach an average place.</summary>
    private const f32 MostExtraRadius = 6;
    private const i32 MostOverlap = 48;

    /// <summary>How much of the time a blinking light is on.</summary>
    private const f32 FlashShare = 0.35f;

    private readonly record struct PointEntry(
        u64 Id,
        Vector3 Position,
        Vector3 Color,
        f32 Radius,
        bool CastShadows,
        // Probes keep what they see, so they leave out what comes and goes.
        bool InProbes,
        // See LightData.
        Vector4 Cone,
        f32 Size,
        f32 Dullness,
        f32 ShadowBlur);

    public u32 LightCount => (u32)_lightData.Count;

    /// <summary>What <see cref="Build"/> made, the sun first.</summary>
    public ReadOnlySpan<LightData> LightData => CollectionsMarshal.AsSpan(_lightData);

    /// <summary>Every shadow-casting point light, in and out of view.</summary>
    public ReadOnlySpan<ShadowLight> Points => CollectionsMarshal.AsSpan(_shadowPoints);

    /// <summary>Total active point lights (shadow-casting and unshadowed).</summary>
    public i32 PointCount => _allPoints.Count;

    /// <summary>With its intensity in it: zero for one that is off now.</summary>
    internal Vector3 PointColor(i32 index) => _allPoints[index].Color;

    private f32 _time;
    private IReadOnlyList<LevelLight> _levelLights = [];

    /// <summary>How far each of the level's lights is on, from 0 to 1.</summary>
    private f32[] _levelLightsOn = [];

    private readonly List<PointEntry> _allPoints = [];
    private readonly List<ShadowLight> _shadowPoints = [];
    private readonly List<LightData> _lightData = [];
    private readonly List<LightData> _probeLightData = [];
    private readonly List<LightData> _particleShadowData = [];
    private readonly List<(u64 Id, Vector3 Position, f32 Reach)> _litEmitters = [];
    private readonly List<(Vector3 Center, f32 Speed)> _extra = [];
    private (i32 Count, Vector3 Min, Vector3 Max) _strewn;
    private f32 _extraRadius;

    public SceneLights() => Animate(0);

    /// <summary>Replaces the level's lights; null is none.</summary>
    public void SetLevelLights(IReadOnlyList<LevelLight>? lights)
    {
        _levelLights = lights ?? [];
        _levelLightsOn = new f32[_levelLights.Count];
        Animate(0);
    }

    /// <summary>Lights that move or blink begin again.</summary>
    public void Restart()
    {
        _time = 0;
        Animate(0);
    }

    /// <summary>Moves on what the lights do over time, and takes in those of entities.</summary>
    /// <param name="deltaTime">In seconds. At 0, lights that come on are fully on or off at once.</param>
    /// <param name="viewer">Who <see cref="LevelLightMotionKind.Approach"/> and <see cref="LevelLightMotionKind.Carried"/> are about: where they are, and where they look.</param>
    public void Animate(f32 deltaTime, NClientEcsWorld? world = null, (Vector3 Position, Vector3 Forward)? viewer = null)
    {
        _time += deltaTime;
        _allPoints.Clear();
        _shadowPoints.Clear();

        AddLevelLights(deltaTime, viewer);

        if (world is not null)
            AddEntityLights(world);

        var scale = _extraRadius / MostExtraRadius;
        for (var i = 0; i < _extra.Count; i++)
        {
            var (center, speed) = _extra[i];
            var (sin, cos) = MathF.SinCos(_time * speed);
            var position = speed == 0 ? center : center + new Vector3(cos, 0, sin);
            Add(position, HueColor(i * 0.61803399f) * (ExtraIntensity * scale * scale), _extraRadius,
                moves: speed != 0, castShadows: true);
        }
    }

    /// <summary>
    /// Strews <paramref name="count"/> lights over the ground of the level, always in the same places. Every eighth one
    /// moves.
    /// </summary>
    public void Scatter(i32 count, IReadOnlyList<PbrInstancedMeshBuffer> level)
    {
        var (min, max) = (new Vector3(f32.MaxValue), new Vector3(f32.MinValue));
        if (count > 0)
            foreach (var draw in level)
                if (draw.WorldBounds is var (from, to)) (min, max) = (Vector3.Min(min, from), Vector3.Max(max, to));
        if (min.X > max.X) (min, max) = (new Vector3(-50, 0, -50), new Vector3(50, 6, 50));
        if (_strewn == (count, min, max)) return;

        _strewn = (count, min, max);
        _extra.Clear();
        var random = new Random(1);
        var size = new Vector3(max.X - min.X, Math.Clamp(max.Y - min.Y - 1, 0, 5), max.Z - min.Z);
        _extraRadius = MathF.Min(MostExtraRadius, MathF.Sqrt(size.X * size.Z * MostOverlap / (MathF.PI * Math.Max(count, 1))));
        for (var i = 0; i < count; i++)
        {
            var place = new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle());
            _extra.Add((min + Vector3.UnitY + place * size, i % 8 == 0 ? 0.5f + random.NextSingle() : 0));
        }

        Animate(0);
    }

    /// <summary>Puts together what the shaders read: the sun and the point lights whose light reaches into view.</summary>
    public ReadOnlySpan<LightData> Build(Sun sun, LightShadowPipeline shadows, in Frustum view)
    {
        _lightData.Clear();
        _lightData.Add(DataOf(sun));
        for (var i = 0; i < _allPoints.Count; i++)
        {
            var point = _allPoints[i];
            var reach = new Vector3(point.Radius);
            if (point.Color == Vector3.Zero || !view.Intersects(point.Position - reach, point.Position + reach)) continue;
            var light = DataOf(point, shadows);
            _lightData.Add(light);
        }

        return LightData;
    }

    /// <summary>Whether a light that <see cref="BuildForProbe"/> would list is still coming on.</summary>
    public bool AnyComingOn(LightShadowPipeline shadows, Vector3 center, f32 reach)
    {
        foreach (var point in _allPoints)
            if (point is { CastShadows: true, InProbes: true } && Reaches(point.Position, point.Radius, center, reach) && shadows.IsComingOn(point.Id)) return true;
        return false;
    }

    private static LightData DataOf(Sun sun)
    {
        var (toSun, color) = (sun.ToSun, sun.Color);
        // At night and behind thick clouds it is a lamp that reaches nothing, so nobody looks for its shadows.
        if (color == Vector3.Zero) return new LightData { Type = 1 };
        return new LightData
        {
            Position = new vec3(-toSun.X, -toSun.Y, -toSun.Z),
            Color = new vec3(color.X, color.Y, color.Z),
        };
    }

    private static LightData DataOf(in PointEntry point, LightShadowPipeline shadows)
    {
        var light = new LightData
        {
            Position = new vec3(point.Position.X, point.Position.Y, point.Position.Z),
            Type = 1,
            Color = new vec3(point.Color.X, point.Color.Y, point.Color.Z),
            Radius = point.Radius,
            ConeRef = point.Cone,
            Size = point.Size,
            Dullness = point.Dullness,
            ShadowBlur = point.ShadowBlur,
        };
        if (point.CastShadows) shadows.Apply(point.Id, ref light);
        return light;
    }

    private static bool Reaches(Vector3 position, f32 radius, Vector3 center, f32 reach) =>
        Vector3.DistanceSquared(position, center) <= (reach + radius) * (reach + radius);

    /// <summary>Builds lights for a reflection probe capture (sun + every point light reaching the probe sphere).</summary>
    public ReadOnlySpan<LightData> BuildForProbe(Sun sun, LightShadowPipeline shadows, Vector3 center, f32 reach)
    {
        _probeLightData.Clear();
        _probeLightData.Add(DataOf(sun));
        for (var i = 0; i < _allPoints.Count; i++)
        {
            var point = _allPoints[i];
            if (!point.InProbes || !Reaches(point.Position, point.Radius, center, reach)) continue;
            var light = DataOf(point, shadows);
            _probeLightData.Add(light);
        }

        return CollectionsMarshal.AsSpan(_probeLightData);
    }

    /// <summary>Adds transient unshadowed point lights from particle flashes (explosions, laser hits, magic).</summary>
    public void AddParticleFlashLights(ReadOnlySpan<ParticleFlashLight> flashes)
    {
        for (var i = 0; i < flashes.Length; i++)
        {
            ref readonly var f = ref flashes[i];
            var fade = Math.Clamp(1f - f.Age / Math.Max(f.Lifetime, 1e-4f), 0f, 1f);
            Add(f.Position, f.Color * (fade * fade), f.Radius, moves: true, castShadows: false);
        }
    }

    /// <summary>Asks for a shadow map for every emitter whose particles give light; those lights share it.</summary>
    public void AddParticleShadows(ParticleSystem particles)
    {
        particles.ListLit(_litEmitters);
        foreach (var (id, position, reach) in _litEmitters) _shadowPoints.Add(new ShadowLight(EmitterId(id), position, reach));
    }

    /// <summary>What <see cref="ParticleLightShadowShader"/> takes the shadows of particle lights from.</summary>
    public ReadOnlySpan<LightData> BuildParticleShadows(LightShadowPipeline shadows)
    {
        _particleShadowData.Clear();
        foreach (var (id, position, reach) in _litEmitters)
        {
            var source = new LightData { PositionRef = position, Color = new vec3(1), Radius = reach };
            shadows.Apply(EmitterId(id), ref source);
            _particleShadowData.Add(source);
        }

        return CollectionsMarshal.AsSpan(_particleShadowData);
    }

    /// <summary>Apart from the level's lights, which count from 0, and those of entities, which have the highest bit.</summary>
    private static u64 EmitterId(u64 id) => 1UL << 62 | id;

    private void Add(Vector3 position, Vector3 color, f32 radius, bool moves, bool castShadows, u64? explicitId = null, bool inProbes = true, Vector4 cone = default,
        f32 size = 0, f32 dullness = 0, Vector3 direction = default, f32 outerAngle = 180, f32 shadowBlur = 0)
    {
        var id = explicitId ?? (u64)_allPoints.Count;
        _allPoints.Add(new PointEntry(id, position, color, radius, castShadows, inProbes, cone, size, dullness, shadowBlur));
        if (castShadows)
            _shadowPoints.Add(new ShadowLight(id, position, radius, moves, direction, outerAngle));
    }

    private void AddEntityLights(NClientEcsWorld world)
    {
        lock (world.Sync)
        {
            var values = world.PointLight.Values;
            var owners = world.PointLight.Owners;
            for (var i = 0; i < values.Length; i++)
            {
                var entity = world.FindAt(owners[i]);
                if (!world.TryGetPlacement(entity, out var placement)) continue;
                ref readonly var light = ref values[i];
                if (light.Radius <= 0f || light.Intensity <= 0f) continue;
                var position = light.Offset == Vector3.Zero
                    ? placement.Position
                    : placement.Position + Vector3.Transform(light.Offset, placement.Rotation);
                // High bit separates ECS entity lights from static/level light indices in LightShadowPool.
                var id = (1UL << 63) | ((u64)(u32)entity.Generation << 32) | (u32)entity.Index;
                Add(position, light.Color * light.Intensity, light.Radius, moves: true, light.CastShadows, id);
            }
        }
    }

    private void AddLevelLights(f32 deltaTime, (Vector3 Position, Vector3 Forward)? viewer)
    {
        for (var i = 0; i < _levelLights.Count; i++)
        {
            var light = _levelLights[i];
            var position = light.Position;
            var direction = light.Direction;
            var intensity = light.Intensity;
            var moves = false;

            if (light.Motion is { } motion)
            {
                switch (motion.Kind)
                {
                    case LevelLightMotionKind.Orbit:
                        var angle = _time * motion.Speed + motion.Phase;
                        var (sin, cos) = MathF.SinCos(angle);
                        position += new Vector3(
                            motion.Radius * sin,
                            motion.BobAmplitude * MathF.Sin(angle),
                            motion.Radius * cos);
                        moves = motion.Speed != 0 && (motion.Radius != 0 || motion.BobAmplitude != 0);
                        break;
                    case LevelLightMotionKind.Flicker:
                        var t = _time * motion.Speed + motion.Phase;
                        var wave = 0.65f * MathF.Sin(t) + 0.35f * MathF.Sin(t * 2.37f + 1.1f);
                        intensity = MathF.Max(0f, intensity * (1f + motion.IntensityAmplitude * wave));
                        break;
                    case LevelLightMotionKind.Approach:
                        ref var on = ref _levelLightsOn[i];
                        var way = (viewer?.Position ?? new Vector3(f32.PositiveInfinity)) - position;
                        var target = way.X * way.X + way.Z * way.Z <= motion.Radius * motion.Radius ? 1f : 0f;
                        var step = deltaTime > 0 ? deltaTime * motion.Speed : 1f;
                        on += Math.Clamp(target - on, -step, step);
                        intensity *= on * on;
                        break;
                    case LevelLightMotionKind.Blink:
                        var flash = _time * motion.Speed + motion.Phase;
                        if (flash - MathF.Floor(flash) >= FlashShare) intensity = 0;
                        break;
                    case LevelLightMotionKind.Carried:
                        if (viewer is not var (eyes, forward)) continue;
                        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-forward.X, -forward.Z));
                        position = eyes + Vector3.Transform(position, turn);
                        direction = Vector3.Transform(direction, turn);
                        moves = true;
                        break;
                }
            }

            var isSpot = light.Kind == LevelLightKind.Spot;
            Add(position, light.Color * intensity, light.Radius, moves, light.CastShadows,
                inProbes: light.Motion?.Kind is not (LevelLightMotionKind.Approach or LevelLightMotionKind.Blink or LevelLightMotionKind.Carried),
                cone: isSpot ? Cone(direction, light.InnerAngle, light.OuterAngle) : default,
                size: light.Size, dullness: 1 - light.Highlights,
                direction: isSpot ? direction : default, outerAngle: isSpot ? light.OuterAngle : 180,
                shadowBlur: light.ShadowBlur);
        }
    }

    /// <summary>What <see cref="ShaderCommon.ConeShare"/> takes for a spot light.</summary>
    internal static Vector4 Cone(Vector3 direction, f32 innerAngle, f32 outerAngle)
    {
        var outer = MathF.Cos(f32.DegreesToRadians(outerAngle));
        var scale = 1 / MathF.Max(MathF.Cos(f32.DegreesToRadians(innerAngle)) - outer, 1e-4f);
        return new Vector4(direction * scale, -outer * scale - 1);
    }

    private static Vector3 HueColor(f32 hue)
    {
        var h = (hue - MathF.Floor(hue)) * 6;
        var color = new Vector3(MathF.Abs(h - 3) - 1, 2 - MathF.Abs(h - 2), 2 - MathF.Abs(h - 4));
        return Vector3.Lerp(Vector3.One, Vector3.Clamp(color, Vector3.Zero, Vector3.One), 0.7f);
    }
}
