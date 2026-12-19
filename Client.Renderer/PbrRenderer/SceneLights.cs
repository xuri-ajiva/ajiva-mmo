using System.Numerics;
using System.Runtime.InteropServices;
using Client.Renderer.Culling;
using Client.Renderer.Pipelines;
using Client.Renderer.Shadows;
using Interception;
using GlmSharp;

namespace Client.Renderer.PbrRenderer;

using static Client.Wgsl.PbrDeferredLightingShader;

/// <summary>The sun, a few demo lights and any number of extra ones to try out many.</summary>
[ExcludeFromInterception] // Runs over every light each frame.
internal class SceneLights
{
    /// <summary>At the full radius; smaller lights are dimmer, so the same place gets about as much light.</summary>
    private const f32 ExtraIntensity = 4;

    /// <summary>In metres, unless more than <see cref="MostOverlap"/> extra lights would then reach an average place.</summary>
    private const f32 MostExtraRadius = 6;
    private const i32 MostOverlap = 48;

    public u32 LightCount => (u32)_lightData.Count;

    /// <summary>What <see cref="Build"/> made, the sun first.</summary>
    public ReadOnlySpan<LightData> LightData => CollectionsMarshal.AsSpan(_lightData);

    /// <summary>Every point light, in and out of view.</summary>
    public ReadOnlySpan<ShadowLight> Points => CollectionsMarshal.AsSpan(_points);

    private f32 _time;

    private readonly List<ShadowLight> _points = [];
    private readonly List<Vector3> _colors = []; // Of each point.
    private readonly List<LightData> _lightData = [];
    private readonly List<(Vector3 Center, f32 Speed)> _extra = [];
    private (i32 Count, Vector3 Min, Vector3 Max) _strewn;
    private f32 _extraRadius;

    public SceneLights() => Animate(0);

    /// <summary>Moves the lights, some of them around a small circle.</summary>
    public void Animate(f32 deltaTime)
    {
        _time += deltaTime;
        _points.Clear();
        _colors.Clear();
        AddDemoLights();
        var scale = _extraRadius / MostExtraRadius;
        for (var i = 0; i < _extra.Count; i++)
        {
            var (center, speed) = _extra[i];
            var (sin, cos) = MathF.SinCos(_time * speed);
            var position = speed == 0 ? center : center + new Vector3(cos, 0, sin);
            Add(position, HueColor(i * 0.61803399f) * (ExtraIntensity * scale * scale), _extraRadius, speed != 0);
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
        for (var i = 0; i < _points.Count; i++)
        {
            var point = _points[i];
            var reach = new Vector3(point.Radius);
            if (!view.Intersects(point.Position - reach, point.Position + reach)) continue;
            var light = new LightData
            {
                Position = new vec3(point.Position.X, point.Position.Y, point.Position.Z),
                Type = 1,
                Color = new vec3(_colors[i].X, _colors[i].Y, _colors[i].Z),
                Radius = point.Radius,
            };
            shadows.Apply(point.Id, ref light);
            _lightData.Add(light);
        }

        return LightData;
    }

    private void Add(Vector3 position, Vector3 color, f32 radius, bool moves)
    {
        _points.Add(new ShadowLight((u64)_points.Count, position, radius, moves));
        _colors.Add(color);
    }

    private static Vector3 HueColor(f32 hue)
    {
        var h = (hue - MathF.Floor(hue)) * 6;
        var color = new Vector3(MathF.Abs(h - 3) - 1, 2 - MathF.Abs(h - 2), 2 - MathF.Abs(h - 4));
        return Vector3.Lerp(Vector3.One, Vector3.Clamp(color, Vector3.Zero, Vector3.One), 0.7f);
    }

    private void AddDemoLights()
    {
        var a = MathF.Sin(_time) * 0.5f + 0.5f;
        var b = MathF.Cos(_time) * 0.5f + 0.5f;
        var c = -MathF.Sin(_time) * 0.5f + 0.5f;
        var d = -MathF.Cos(_time) * 0.5f + 0.5f;

        /*
        var i = 0;
        const f32 circleRadius = 4;
        
        var (sin, cos) = MathF.SinCos(_time + MathF.Tau * 0 / 4f);
        _lightData[i++] = Light(
            x: circleRadius * sin, z: circleRadius * cos,
            y: 0.5f + a * 4,
            col: (1, 0.5f, 0),
            intensity: 3, radius: 10
        );
        (sin, cos) = MathF.SinCos(_time + MathF.Tau * 1 / 4f);
        _lightData[i++] = Light(
            x: circleRadius * sin, z: circleRadius * cos,
            y: 0.5f + b * 4,
            col: (0, 0.5f, 1),
            intensity: 3, radius: 10
        );
        (sin, cos) = MathF.SinCos(_time + MathF.Tau * 2 / 4f);
        _lightData[i++] = Light(
            x: circleRadius * sin, z: circleRadius * cos,
            y: 0.5f + c * 4,
            col: (0.5f, 0, 1),
            intensity: 3, radius: 10
        );
        (sin, cos) = MathF.SinCos(_time + MathF.Tau * 3 / 4f);
        _lightData[i++] = Light(
            x: circleRadius * sin, z: circleRadius * cos,
            y: 0.5f + d * 4,
            col: (0, 1, 0.5f),
            intensity: 3, radius: 10
        );

        _lightData[i++] = Light(
            x: -7.5f, y: 0, z: -6,
            col: (1, 1, 1),
            intensity: 2, radius: 10
        );
        _lightData[i++] = Light(
            x: 7.5f, y: 0, z: -6,
            col: (1, 1, 1),
            intensity: 2, radius: 10
        );
        _lightData[i++] = Light(
            x: -7.5f, y: 0, z: 6,
            col: (1, 1, 1),
            intensity: 2, radius: 10
        );
        _lightData[i++] = Light(
            x: 7.5f, y: 0, z: 6,
            col: (1, 1, 1),
            intensity: 2, radius: 10
        );
        */

        for (var i = 0; i < 4; i++)
        {
            var (sin, cos) = MathF.SinCos(_time + MathF.Tau * i / 4);
            const f32 circleRadius = 4;
            Add(new Vector3(circleRadius * sin, 1f + MathF.Sin(_time), circleRadius * cos), new Vector3(1, 0.5f, 0) * 3, 10,
                moves: true);
        }

        foreach (var (x, z) in (ReadOnlySpan<(f32, f32)>)[(-7.5f, -6), (7.5f, -6), (-7.5f, 6), (7.5f, 6)])
            Add(new Vector3(x, 0, z), new Vector3(2), 10, moves: false);
    }
}
