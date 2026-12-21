using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Opaque depth-writing pass for solid particles (3D tumbling leaves and debris chunks).
/// Writes lit linear color (with coverage 1) and depth so solid particles properly occlude each other and
/// transparent/emissive particles behind them.
/// </summary>
[GenerateShader]
[WgslImport(typeof(Particle))]
[WgslImport(typeof(ParticlesBuffer))]
[WgslImport(typeof(ParticleTypeGpu))]
[WgslImport(typeof(ParticleTypesBuffer))]
[WgslImport(typeof(ParticleSimUniforms))]
[WgslImport(typeof(U32Buffer))]
[WgslImport(typeof(ParticleCommon))]
public partial class ParticleSolidShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        vec2 quadUv,
        vec4 baseColor,
        vec3 emissive,
        vec3 ambientLight,
        vec3 sunLight,
        vec4 fog,
        vec3 faceNormal,
        u32 shape,
        u32 seed
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleSimUniforms ub;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticlesBuffer particles;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private U32Buffer aliveList;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleTypesBuffer types;

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 vertexIndex, [Builtin("instance_index")] u32 instanceIndex)
    {
        var slot = aliveList.Items[instanceIndex];
        var p = particles.Items[slot];
        var typeIdx = p.TypeAndFlags & 255u;
        var pType = types.Items[typeIdx];

        // Only Leaf (2) and Chunk (3) render in the solid depth-writing pass; cull Soft/Streak offscreen.
        if (pType.Shape < 2u)
        {
            return new Varyings(vec4(0.0f, 0.0f, 2.0f, 1.0f), vec2(0.0f), vec4(0.0f), vec3(0.0f),
                vec3(0.0f), vec3(0.0f), vec4(0.0f), vec3(0.0f, 1.0f, 0.0f), pType.Shape, p.Seed);
        }

        var t = clamp(p.Age / max(p.Lifetime, 1e-4f), 0.0f, 1.0f);
        var fadeIn = pType.EmissiveStart.a;
        var fadeOut = pType.EmissiveEnd.a;
        var env = 1.0f;
        if (fadeIn > 1e-4f)
        {
            env = env * clamp(t / fadeIn, 0.0f, 1.0f);
        }

        if (fadeOut > 1e-4f)
        {
            env = env * clamp((1.0f - t) / fadeOut, 0.0f, 1.0f);
        }

        var color = mix(pType.ColorStart, pType.ColorEnd, t) * p.ColorTint;
        color = vec4(color.rgb, clamp(color.a * env, 0.0f, 1.0f));
        var emissive = mix(pType.EmissiveStart.rgb, pType.EmissiveEnd.rgb, t) * p.ColorTint.rgb * env;

        var corner = vec2(-1.0f, -1.0f);
        if (vertexIndex == 1u)
        {
            corner = vec2(1.0f, -1.0f);
        }
        else if (vertexIndex == 2u || vertexIndex == 3u)
        {
            corner = vec2(1.0f, 1.0f);
        }
        else if (vertexIndex == 4u)
        {
            corner = vec2(-1.0f, 1.0f);
        }

        var halfSize = max(p.Size * 0.5f, 1e-4f);
        var axisX = ub.CameraRight;
        var axisY = ub.CameraUp;
        var faceNormal = normalize(cross(axisX, axisY));
        var scaleX = halfSize;
        var scaleY = halfSize;

        if (pType.Shape == 2u) // Leaf: tumbling 3D quad
        {
            var r = ParticleCommon.Rand3(p.Seed + 31u);
            var pitch = p.Rotation * 0.7f + r.x * 6.2831853f;
            var yaw = p.Rotation * 1.1f + r.y * 6.2831853f;
            var cp = cos(pitch);
            var sp = sin(pitch);
            var cy = cos(yaw);
            var sy = sin(yaw);
            axisX = vec3(cy, 0.0f, -sy);
            axisY = vec3(sy * sp, cp, cy * sp);
            faceNormal = normalize(cross(axisX, axisY));
            scaleX = halfSize * 1.15f;
            scaleY = halfSize * 0.7f;
        }
        else // Chunk: rotated billboard with impostor normal
        {
            var c = cos(p.Rotation);
            var s = sin(p.Rotation);
            axisX = ub.CameraRight * c + ub.CameraUp * s;
            axisY = -ub.CameraRight * s + ub.CameraUp * c;
        }

        var worldPos = p.Position + axisX * (corner.x * scaleX) + axisY * (corner.y * scaleY);
        var clipPos = ub.ViewProjection * vec4(worldPos, 1.0f);

        return new Varyings(
            clipPos,
            corner,
            color,
            emissive,
            p.AmbientLight,
            p.SunLight,
            p.Fog,
            faceNormal,
            pType.Shape,
            p.Seed
        );
    }

    [FragmentShader]
    public vec4 fs_main(Varyings v)
    {
        var uv = v.QuadUv;
        var normal = v.FaceNormal;

        if (v.Shape == 2u) // Leaf outline
        {
            var widthAtX = max(0.0f, 1.0f - uv.x * uv.x) * 0.9f;
            if (widthAtX - abs(uv.y) <= 0.0f)
            {
                discard();
            }
        }
        else // Chunk polygon with impostor normal
        {
            var angle = atan2(uv.y, uv.x);
            var h = ParticleCommon.Rand3(v.Seed + 71u);
            var rad = 0.72f + 0.14f * sin(angle * 3.0f + h.x * 6.28f) + 0.10f * cos(angle * 5.0f + h.y * 6.28f);
            if (rad - length(uv) <= 0.0f)
            {
                discard();
            }

            var nxy = uv / max(rad, 0.1f);
            var nz = sqrt(max(0.05f, 1.0f - clamp(dot(nxy, nxy), 0.0f, 0.95f)));
            normal = normalize(ub.CameraRight * nxy.x + ub.CameraUp * nxy.y + v.FaceNormal * nz);
        }

        var nDotL = dot(normal, ub.ToSun);
        var sunTerm = max(nDotL, 0.0f) * 0.85f + 0.15f;
        if (v.Shape == 2u)
        {
            sunTerm = abs(nDotL) * 0.75f + 0.25f;
        }

        var litColor = v.BaseColor.rgb * (v.AmbientLight * 0.318309886f + v.SunLight * (sunTerm * 0.318309886f)) + v.Emissive;
        return vec4(litColor, 1.0f);
    }
}
