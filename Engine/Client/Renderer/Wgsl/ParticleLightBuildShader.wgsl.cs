using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Compacts non-empty world-snapped light clipmap cells into candidate lights with luminance-weighted centroids,
/// soft energy compression (preventing blowout and flicker from dense bursts), and distance-expanded radii.
/// </summary>
[GenerateShader]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(U32Buffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ParticleLightUniforms))]
[WgslImport(typeof(ParticleLightCandidate))]
[WgslImport(typeof(ParticleLightCandidatesBuffer))]
public partial class ParticleLightBuildShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleLightUniforms ub;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private U32Buffer lightCells;

    [Group(0), BindingMode(BindingType.Storage)]
    private ParticleLightCandidatesBuffer candidates;

    // Element 0 holds candidateCount.
    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer lightCounters;

    // Cleared here to inactive point lights (Type = 1, Radius = 0) before ParticleLightResolveShader fills top-K.
    [Group(0), BindingMode(BindingType.Storage)]
    private LightsBuffer outLights;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const u32 totalCells = 896u;
        var cell = id.x;
        if (cell < ub.MaxLights)
        {
            outLights.Lights[cell] = new LightData(
                vec3(0.0f), 1u, vec3(0.0f), 0.0f,
                vec3(0.0f), 0.0f, 0u, 0u, 0.0f, 0.0f, vec4(0.0f), 0.0f, 0.0f, 0.0f, 0u);
        }

        if (cell < totalCells)
        {
            var baseIdx = cell * 9u;
            var wSum = lightCells.Items[baseIdx + 0u];
            if (wSum > 0u)
            {
                var origin = ub.Tier0OriginAndSize.xyz;
                var cellSize = ub.Tier0OriginAndSize.w;
                var coord = vec3u(0u);
                if (cell < 384u)
                {
                    coord = vec3u(cell & 7u, cell / 64u, (cell >> 3) & 7u);
                }
                else if (cell < 640u)
                {
                    var local = cell - 384u;
                    origin = ub.Tier1OriginAndSize.xyz;
                    cellSize = ub.Tier1OriginAndSize.w;
                    coord = vec3u(local & 7u, local / 64u, (local >> 3) & 7u);
                }
                else
                {
                    var local = cell - 640u;
                    origin = ub.Tier2OriginAndSize.xyz;
                    cellSize = ub.Tier2OriginAndSize.w;
                    coord = vec3u(local & 7u, local / 64u, (local >> 3) & 7u);
                }

                var invW = 1.0f / (f32(wSum) * 255.0f);
                var frac = vec3(
                    f32(lightCells.Items[baseIdx + 1u]) * invW,
                    f32(lightCells.Items[baseIdx + 2u]) * invW,
                    f32(lightCells.Items[baseIdx + 3u]) * invW);
                var pos = origin + (vec3f(coord) + clamp(frac, vec3(0.0f), vec3(1.0f))) * cellSize;

                var rawColor = vec3(
                    f32(lightCells.Items[baseIdx + 4u]),
                    f32(lightCells.Items[baseIdx + 5u]),
                    f32(lightCells.Items[baseIdx + 6u])) / 64.0f;
                var baseRadius = f32(lightCells.Items[baseIdx + 7u]) / 256.0f;
                var maxEnergy = max(f32(lightCells.Items[baseIdx + 8u]) / 256.0f, 0.5f);

                // Smooth C-infinity saturation: linear for individual motes, calm ceiling for dense bursts.
                var rawLum = max(rawColor.r, max(rawColor.g, rawColor.b));
                if (rawLum > 1e-4f)
                {
                    var cappedLum = maxEnergy * (1.0f - exp(-rawLum / maxEnergy));
                    var color = rawColor * (cappedLum / rawLum);

                    // Coarser distant tiers naturally expand the merged light radius so clusters read smoothly from afar.
                    var radius = max(baseRadius, cellSize * 0.72f);
                    var dist = max(length(pos - ub.CameraPos), 0.75f);
                    var score = cappedLum * radius / dist;

                    var outIdx = atomicAdd(ref lightCounters.Items[0], 1u);
                    if (outIdx < totalCells)
                    {
                        candidates.Items[outIdx] = new ParticleLightCandidate(pos, radius, color, score, cellSize, 0.0f, 0.0f, 0.0f);
                    }
                }
            }
        }
    }
}
