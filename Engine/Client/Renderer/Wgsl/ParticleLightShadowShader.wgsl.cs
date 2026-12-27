using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

[GenerateWgsl]
public partial struct ParticleLightShadowUniforms(
    u32 firstLight,
    u32 sourceCount,
    u32 padding0,
    u32 padding1
);

/// <summary>
/// Puts the particle lights behind the frame's other lights, each with the shadow map of the emitter it is close to.
/// Particles stay near what emits them, so what hides the emitter from a place hides them too, and all the lights of a
/// fire share one map that is only drawn again when something around it moves.
/// </summary>
[GenerateShader]
[WgslImport(typeof(LightData))]
[WgslImport(typeof(LightsBuffer))]
[WgslImport(typeof(ParticleLightShadowUniforms))]
public partial class ParticleLightShadowShader
{
    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleLightShadowUniforms ub;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer resolved;

    // One per emitter: its color is how far it has come on, its radius how far its particles' light can reach.
    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private LightsBuffer sources;

    [Group(0), BindingMode(BindingType.Storage)]
    private LightsBuffer lights;

    [ComputeShader]
    [WorkgroupSize(64)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        var light = resolved.Lights[id.x];
        var nearest = light.Radius;
        var found = 0xFFFFFFFFu;
        for (var i = 0u; i < ub.SourceCount; i++)
        {
            var away = distance(light.Position, sources.Lights[i].Position);
            if (away < min(nearest, sources.Lights[i].Radius * 0.5f))
            {
                nearest = away;
                found = i;
            }
        }

        if (found != 0xFFFFFFFFu)
        {
            var source = sources.Lights[found];
            light.Color = light.Color * source.Color;
            light.ShadowOrigin = source.ShadowOrigin;
            light.ShadowReach = source.ShadowReach;
            light.ShadowMap = source.ShadowMap;
            light.ShadowIndex = source.ShadowIndex;
            light.ShadowStrength = source.ShadowStrength;
            light.ShadowTexel = source.ShadowTexel;
            // The map shows nothing past its reach, so there would be no shadow.
            light.Radius = min(light.Radius, source.Radius - nearest);
        }

        lights.Lights[ub.FirstLight + id.x] = light;
    }
}
