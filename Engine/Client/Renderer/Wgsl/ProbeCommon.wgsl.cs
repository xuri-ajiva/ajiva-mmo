using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>
/// Box-projected parallax-corrected reflection and spherical-harmonics irradiance sampling for local room probes,
/// blended in descending priority order with fallback to the open sky.
/// </summary>
[GenerateWgsl]
public static partial class ProbeCommon
{
    /// <summary>Where the <paramref name="i"/>th probe by priority is, in <see cref="ProbesBuffer"/> and in the cube array.</summary>
    public static u32 ProbeSlot(u32 order0, u32 order1, u32 i)
    {
        return extractBits(select(order0, order1, i >= 8u), (i & 7u) * 4u, 4u);
    }

    /// <summary>Smooth inward blend weight in [0, 1] for <paramref name="worldPos"/> inside <paramref name="probe"/>'s OBB.</summary>
    public static f32 ProbeWeight(ProbeData probe, vec3 worldPos)
    {
        var center = vec3(probe.InvRotRow0.w, probe.InvRotRow1.w, probe.InvRotRow2.w);
        var rel = worldPos - center;
        var local = vec3(
            dot(probe.InvRotRow0.xyz, rel),
            dot(probe.InvRotRow1.xyz, rel),
            dot(probe.InvRotRow2.xyz, rel));
        var margin = probe.HalfSizeAndBlend.xyz - abs(local);
        var minMargin = min(margin.x, min(margin.y, margin.z));
        if (minMargin <= 0.0f)
        {
            return 0.0f;
        }

        var blend = probe.HalfSizeAndBlend.w;
        if (blend <= 0.0f)
        {
            return 1.0f;
        }

        var t = clamp(minMargin / blend, 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    /// <summary>
    /// Parallax-corrects reflection direction <paramref name="worldDir"/> against <paramref name="probe"/>'s oriented
    /// room box so reflections of nearby walls, floors, and lamps line up with geometry.
    /// </summary>
    public static vec3 BoxProjectedDirection(ProbeData probe, vec3 worldPos, vec3 worldDir)
    {
        var center = vec3(probe.InvRotRow0.w, probe.InvRotRow1.w, probe.InvRotRow2.w);
        return normalize(worldPos - center + worldDir * BoxDistance(probe, worldPos, worldDir));
    }

    /// <summary>How far it is from a place inside <paramref name="probe"/>'s box to the box's wall.</summary>
    public static f32 BoxDistance(ProbeData probe, vec3 worldPos, vec3 worldDir)
    {
        var center = vec3(probe.InvRotRow0.w, probe.InvRotRow1.w, probe.InvRotRow2.w);
        var rel = worldPos - center;
        var localP = vec3(
            dot(probe.InvRotRow0.xyz, rel),
            dot(probe.InvRotRow1.xyz, rel),
            dot(probe.InvRotRow2.xyz, rel));
        var localR = vec3(
            dot(probe.InvRotRow0.xyz, worldDir),
            dot(probe.InvRotRow1.xyz, worldDir),
            dot(probe.InvRotRow2.xyz, worldDir));

        var halfSize = probe.HalfSizeAndBlend.xyz;
        var safeRx = select(localR.x, 1e-5f, abs(localR.x) < 1e-5f);
        var safeRy = select(localR.y, 1e-5f, abs(localR.y) < 1e-5f);
        var safeRz = select(localR.z, 1e-5f, abs(localR.z) < 1e-5f);
        var invR = vec3(1.0f / safeRx, 1.0f / safeRy, 1.0f / safeRz);

        var first = (halfSize - localP) * invR;
        var second = (-halfSize - localP) * invR;
        var furthest = max(first, second);
        return max(min(furthest.x, min(furthest.y, furthest.z)), 0.0f);
    }

    /// <summary>Evaluates a probe's 9-band spherical harmonics diffuse irradiance along world normal <paramref name="N"/>.</summary>
    public static vec3 ProbeDiffuse(ProbeData probe, vec3 N)
    {
        var light = probe.Sh0 + probe.Sh1 * N.y + probe.Sh2 * N.z + probe.Sh3 * N.x +
                    probe.Sh4 * (N.x * N.y) + probe.Sh5 * (N.y * N.z) +
                    probe.Sh6 * (3.0f * N.z * N.z - 1.0f) + probe.Sh7 * (N.x * N.z) +
                    probe.Sh8 * (N.x * N.x - N.y * N.y);
        return max(light.rgb, vec3(0.0f));
    }
}
