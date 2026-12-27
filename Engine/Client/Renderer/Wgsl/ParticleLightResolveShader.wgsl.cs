using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Selects up to <see cref="ParticleLightUniforms.MaxLights"/> highest-importance particle lights, temporally smooths
/// each against its nearest previous-frame match to prevent jitter/pops, and gently fades recently vanished lights.
/// </summary>
[GenerateShader]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(AtomicU32Buffer))]
[WgslImport(typeof(ParticleLightUniforms))]
[WgslImport(typeof(ParticleLightCandidate))]
[WgslImport(typeof(ParticleLightCandidatesBuffer))]
public partial class ParticleLightResolveShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleLightUniforms ub;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleLightCandidatesBuffer candidates;

    // Element 0: candidateCount, element 1: resolvedCount (for stats/fade slots).
    [Group(0), BindingMode(BindingType.Storage)]
    private AtomicU32Buffer lightCounters;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer prevLights;

    [Group(0), BindingMode(BindingType.Storage)]
    private LightsBuffer outLights;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var idx = id.x;
        var candCount = min(atomicLoad(ref lightCounters.Items[0]), 896u);
        var maxLights = ub.MaxLights;

        // Pass over candidates: parallel rank-select top maxLights and temporally smooth against prevLights.
        if (idx < candCount)
        {
            var c = candidates.Items[idx];
            var rank = 0u;
            for (var j = 0u; j < candCount; j++)
            {
                var other = candidates.Items[j];
                if (other.Score > c.Score || (other.Score == c.Score && j < idx))
                {
                    rank = rank + 1u;
                }
            }

            if (rank < maxLights)
            {
                var pos = c.Position;
                var color = c.Color;
                var radius = c.Radius;

                if (ub.SmoothAlpha < 0.999f)
                {
                    var matchLimit = max(c.CellSize * 0.9f, radius * 0.45f);
                    var bestDistSq = matchLimit * matchLimit;
                    var bestIdx = 0xFFFFFFFFu;
                    for (var p = 0u; p < maxLights; p++)
                    {
                        var prev = prevLights.Lights[p];
                        if (prev.Radius > 0.0f)
                        {
                            var diff = prev.Position - pos;
                            var dSq = dot(diff, diff);
                            if (dSq < bestDistSq)
                            {
                                bestDistSq = dSq;
                                bestIdx = p;
                            }
                        }
                    }

                    if (bestIdx != 0xFFFFFFFFu)
                    {
                        var prev = prevLights.Lights[bestIdx];
                        pos = mix(prev.Position, pos, ub.SmoothAlpha);
                        color = mix(prev.Color, color, ub.SmoothAlpha);
                        radius = mix(prev.Radius, radius, ub.SmoothAlpha);
                    }
                }

                outLights.Lights[rank] = new LightData(
                    pos, 1u, color, radius,
                    vec3(0.0f), 0.0f, 0u, 0u, 0.0f, 0.0f, vec4(0.0f), 0.0f, 0.0f, 0.0f, 0u);
                atomicAdd(ref lightCounters.Items[1], 1u);
            }
        }
    }
}
