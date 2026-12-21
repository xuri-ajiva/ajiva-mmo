using System.Numerics;
using System.Runtime.InteropServices;
using Client.Renderer.Culling;
using Client.Renderer.Particles;
using Client.Renderer.Pipelines;
using Client.Renderer.Shadows;
using Common.Assets;
using Common.Ecs;
using Interception;
using GlmSharp;

namespace Client.Renderer.PbrRenderer;

using Client.Wgsl;

/// <summary>The sun, the loaded level's lights (or demo lights when none are authored), and optional extra lights.</summary>
[ExcludeFromInterception] // Runs over every light each frame.
internal class SceneLights
{
    /// <summary>At the full radius; smaller lights are dimmer, so the same place gets about as much light.</summary>
    private const f32 ExtraIntensity = 4;

    /// <summary>In metres, unless more than <see cref="MostOverlap"/> extra lights would then reach an average place.</summary>
    private const f32 MostExtraRadius = 6;
    private const i32 MostOverlap = 48;

    private readonly record struct PointEntry(
        u64 Id,
        Vector3 Position,
        Vector3 Color,
        f32 Radius,
        bool CastShadows);

    public u32 LightCount => (u32)_lightData.Count;

    /// <summary>What <see cref="Build"/> made, the sun first.</summary>
    public ReadOnlySpan<LightData> LightData => CollectionsMarshal.AsSpan(_lightData);

    /// <summary>Every shadow-casting point light, in and out of view.</summary>
    public ReadOnlySpan<ShadowLight> Points => CollectionsMarshal.AsSpan(_shadowPoints);

    /// <summary>Total active point lights (shadow-casting and unshadowed).</summary>
    public i32 PointCount => _allPoints.Count;

    private f32 _time;
    private IReadOnlyList<LevelLight> _levelLights = [];
    private bool _useDemoLights = true;

    private readonly List<PointEntry> _allPoints = [];
    private readonly List<ShadowLight> _shadowPoints = [];
    private readonly List<LightData> _lightData = [];
    private readonly List<LightData> _probeLightData = [];
    private readonly List<(Vector3 Center, f32 Speed)> _extra = [];
    private (i32 Count, Vector3 Min, Vector3 Max) _strewn;
    private f32 _extraRadius;

    public SceneLights() => Animate(0);

    /// <summary>Replaces the authored level lights; procedural/bare-model scenes keep demo lights.</summary>
    public void SetLevelLights(IReadOnlyList<LevelLight>? lights, bool useDemoLights)
    {
        _levelLights = lights ?? [];
        _useDemoLights = useDemoLights;
        Animate(0);
    }

    /// <summary>Updates animated lights (level lights or demo lights, plus extra scattered lights).</summary>
    public void Animate(f32 deltaTime, NClientEcsWorld? world = null)
    {
        _time += deltaTime;
        _allPoints.Clear();
        _shadowPoints.Clear();

        if (_useDemoLights)
            AddDemoLights();
        else
            AddLevelLights();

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
        var (toSun, sunColor) = (sun.ToSun, sun.Color);
        _lightData.Add(new LightData
        {
            Position = new vec3(-toSun.X, -toSun.Y, -toSun.Z),
            Color = new vec3(sunColor.X, sunColor.Y, sunColor.Z),
        });
        for (var i = 0; i < _allPoints.Count; i++)
        {
            var point = _allPoints[i];
            var reach = new Vector3(point.Radius);
            if (!view.Intersects(point.Position - reach, point.Position + reach)) continue;
            var light = new LightData
            {
                Position = new vec3(point.Position.X, point.Position.Y, point.Position.Z),
                Type = 1,
                Color = new vec3(point.Color.X, point.Color.Y, point.Color.Z),
                Radius = point.Radius,
            };
            if (point.CastShadows) shadows.Apply(point.Id, ref light);
            _lightData.Add(light);
        }

        return LightData;
    }

    /// <summary>Builds lights for a reflection probe capture (sun + every point light reaching the probe sphere).</summary>
    public ReadOnlySpan<LightData> BuildForProbe(Sun sun, LightShadowPipeline shadows, Vector3 center, f32 reach)
    {
        _probeLightData.Clear();
        var (toSun, sunColor) = (sun.ToSun, sun.Color);
        _probeLightData.Add(new LightData
        {
            Position = new vec3(-toSun.X, -toSun.Y, -toSun.Z),
            Color = new vec3(sunColor.X, sunColor.Y, sunColor.Z),
        });
        for (var i = 0; i < _allPoints.Count; i++)
        {
            var point = _allPoints[i];
            var maxDist = reach + point.Radius;
            if (Vector3.DistanceSquared(point.Position, center) > maxDist * maxDist) continue;
            var light = new LightData
            {
                Position = new vec3(point.Position.X, point.Position.Y, point.Position.Z),
                Type = 1,
                Color = new vec3(point.Color.X, point.Color.Y, point.Color.Z),
                Radius = point.Radius,
            };
            if (point.CastShadows) shadows.Apply(point.Id, ref light);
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

    private void Add(Vector3 position, Vector3 color, f32 radius, bool moves, bool castShadows, u64? explicitId = null)
    {
        var id = explicitId ?? (u64)_allPoints.Count;
        _allPoints.Add(new PointEntry(id, position, color, radius, castShadows));
        if (castShadows)
            _shadowPoints.Add(new ShadowLight(id, position, radius, moves));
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

    private void AddLevelLights()
    {
        for (var i = 0; i < _levelLights.Count; i++)
        {
            var light = _levelLights[i];
            var position = light.Position;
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
                }
            }

            Add(position, light.Color * intensity, light.Radius, moves, light.CastShadows);
        }
    }

    private static Vector3 HueColor(f32 hue)
    {
        var h = (hue - MathF.Floor(hue)) * 6;
        var color = new Vector3(MathF.Abs(h - 3) - 1, 2 - MathF.Abs(h - 2), 2 - MathF.Abs(h - 4));
        return Vector3.Lerp(Vector3.One, Vector3.Clamp(color, Vector3.Zero, Vector3.One), 0.7f);
    }

    private void AddDemoLights()
    {
        for (var i = 0; i < 4; i++)
        {
            var (sin, cos) = MathF.SinCos(_time + MathF.Tau * i / 4);
            const f32 circleRadius = 4;
            Add(new Vector3(circleRadius * sin, 1f + MathF.Sin(_time), circleRadius * cos), new Vector3(1, 0.5f, 0) * 3, 10,
                moves: true, castShadows: true);
        }

        foreach (var (x, z) in (ReadOnlySpan<(f32, f32)>)[(-7.5f, -6), (7.5f, -6), (-7.5f, 6), (7.5f, 6)])
            Add(new Vector3(x, 0, z), new Vector3(2), 10, moves: false, castShadows: true);
    }
}
