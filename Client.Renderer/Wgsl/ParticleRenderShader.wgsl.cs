using Generators;
using GlmSharp;

namespace Client.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
// ReSharper disable ConvertToCompoundAssignment
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// Instanced billboard/3D-quad renderer for GPU particles. Draws into three MRT targets simultaneously:
/// WBOIT accum and reveal (for alpha-blended lit particles sorted with glass) and an additive HDR particle-light
/// target (for emissive glow, sparks, fire, and magic).
/// </summary>
[GenerateShader]
[WgslImport(typeof(Particle))]
[WgslImport(typeof(ParticlesBuffer))]
[WgslImport(typeof(ParticleTypeGpu))]
[WgslImport(typeof(ParticleTypesBuffer))]
[WgslImport(typeof(ParticleSimUniforms))]
[WgslImport(typeof(U32Buffer))]
[WgslImport(typeof(ParticleCommon))]
public partial class ParticleRenderShader
{
    public partial struct Varyings(
        [Builtin("position")] vec4 position,
        // Quad-local coordinates in [-1, 1]^2.
        vec2 quadUv,
        vec4 baseColor,
        vec3 emissive,
        vec3 ambientLight,
        vec3 sunLight,
        vec4 fog,
        vec3 faceNormal,
        f32 viewDepth,
        f32 softness,
        u32 shape,
        u32 seed
    );

    public partial struct ParticleTargets(
        // WBOIT accumulation (premultiplied color * weight, alpha * weight).
        vec4 accum,
        // WBOIT revealage (opacity; blended with Zero / OneMinusSrc).
        f32 reveal,
        // Additive HDR emissive light (blended One / One).
        vec4 light
    );

    [Group(0), BindingMode(BindingType.Uniform)]
    private ParticleSimUniforms ub;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticlesBuffer particles;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private U32Buffer aliveList;

    [Group(0), BindingMode(BindingType.ReadOnlyStorage)]
    private ParticleTypesBuffer types;

    [Group(0)] private readonly texture_depth_2d uDepth = null!;

    private static f32 BlendWeight(f32 viewDepth, f32 opacity)
    {
        // Steeper depth falloff so nearer smoke/transparent particles dominate ones behind them.
        var depthWeight = clamp(10.0f / (1e-5f + pow(viewDepth / 8.0f, 3.0f) + pow(viewDepth / 200.0f, 6.0f)), 1e-2f, 500.0f);
        return clamp(opacity * depthWeight, 1e-2f, 500.0f);
    }

    [VertexShader]
    public Varyings vs_main([Builtin("vertex_index")] u32 vertexIndex, [Builtin("instance_index")] u32 instanceIndex)
    {
        var slot = aliveList.Items[instanceIndex];
        var p = particles.Items[slot];
        var typeIdx = p.TypeAndFlags & 255u;
        var pType = types.Items[typeIdx];

        // Leaf (2) and Chunk (3) are rendered by ParticleSolidShader with depth writes.
        if (pType.Shape >= 2u)
        {
            return new Varyings(vec4(0.0f, 0.0f, 2.0f, 1.0f), vec2(0.0f), vec4(0.0f), vec3(0.0f),
                vec3(0.0f), vec3(0.0f), vec4(0.0f), vec3(0.0f, 1.0f, 0.0f), 1.0f, 0.0f, pType.Shape, p.Seed);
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

        // Two triangles covering [-1, 1]^2.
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

        if (pType.Shape == 1u && pType.SizeAndShape.z > 0.0f) // Streak aligned to velocity
        {
            var speed = length(p.Velocity);
            if (speed > 0.05f)
            {
                var velDir = p.Velocity / speed;
                var camFwd = normalize(cross(ub.CameraRight, ub.CameraUp));
                var side = cross(camFwd, velDir);
                var sideLen = length(side);
                if (sideLen > 1e-3f)
                {
                    axisX = side / sideLen;
                    axisY = velDir;
                    scaleX = halfSize;
                    scaleY = halfSize + speed * pType.SizeAndShape.z * 0.03f;
                }
            }
        }
        else if (pType.Shape == 2u) // Leaf: tumbling 3D quad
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
        else
        {
            // Camera-facing billboard rotated by particle spin.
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
            max(clipPos.w, 0.01f),
            pType.SizeAndShape.w,
            pType.Shape,
            p.Seed
        );
    }

    [FragmentShader]
    public ParticleTargets fs_main(Varyings v)
    {
        var uv = v.QuadUv;
        var mask = 0.0f;
        var normal = v.FaceNormal;

        if (v.Shape == 0u) // Soft round blob (smoke, fire, magic, glow)
        {
            var r2 = dot(uv, uv);
            if (r2 >= 1.0f)
            {
                discard();
            }

            var falloff = 1.0f - r2;
            mask = falloff * falloff;
            normal = normalize(ub.CameraRight * uv.x + ub.CameraUp * uv.y + v.FaceNormal * sqrt(max(0.0f, 1.0f - r2)));
        }
        else if (v.Shape == 1u) // Streak (sparks, laser, fireworks)
        {
            var dx = uv.x;
            var dy = uv.y;
            var d = dx * dx * 1.4f + dy * dy;
            if (d >= 1.0f)
            {
                discard();
            }

            var core = 1.0f - d;
            mask = core * core;
        }
        else if (v.Shape == 2u) // Leaf outline
        {
            // Pointed oval: |y| <= (1 - x^2) * 0.85
            var widthAtX = max(0.0f, 1.0f - uv.x * uv.x) * 0.9f;
            var edge = widthAtX - abs(uv.y);
            if (edge <= 0.0f)
            {
                discard();
            }

            mask = clamp(edge * 8.0f, 0.0f, 1.0f);
        }
        else // Chunk (irregular polygon with impostor normal for debris)
        {
            var angle = atan2(uv.y, uv.x);
            var h = ParticleCommon.Rand3(v.Seed + 71u);
            var rad = 0.72f + 0.14f * sin(angle * 3.0f + h.x * 6.28f) + 0.10f * cos(angle * 5.0f + h.y * 6.28f);
            var dist = length(uv);
            var edge = rad - dist;
            if (edge <= 0.0f)
            {
                discard();
            }

            mask = clamp(edge * 12.0f, 0.0f, 1.0f);
            var nxy = uv / max(rad, 0.1f);
            var nz = sqrt(max(0.05f, 1.0f - clamp(dot(nxy, nxy), 0.0f, 0.95f)));
            normal = normalize(ub.CameraRight * nxy.x + ub.CameraUp * nxy.y + v.FaceNormal * nz);
        }

        // Soft-particle depth fade against opaque scene geometry.
        if (v.Softness > 0.0f && (ub.Flags & 2u) != 0u && ub.DepthWidth > 0u && ub.DepthHeight > 0u)
        {
            var pixel = clamp(vec2i(floor(v.Position.xy)), vec2i(0),
                vec2i(i32(ub.DepthWidth) - 1, i32(ub.DepthHeight) - 1));
            var sceneDepthNdc = textureLoad(uDepth, pixel, 0);
            if (sceneDepthNdc > 0.0f)
            {
                var sceneViewDepth = ub.DepthScale / (sceneDepthNdc + ub.DepthOffset);
                var depthDiff = sceneViewDepth - v.ViewDepth;
                mask = mask * clamp(depthDiff / max(v.Softness, 1e-3f), 0.0f, 1.0f);
            }
        }

        if (mask <= 1e-4f)
        {
            discard();
        }

        // Sun lighting: directional N·L on leaves (two-sided) and chunks, soft wrap lighting on smoke/soft particles.
        var nDotL = dot(normal, ub.ToSun);
        var sunTerm = 0.0f;
        if (v.Shape == 2u) // Leaf: two-sided diffuse + slight translucency
        {
            sunTerm = abs(nDotL) * 0.75f + 0.25f;
        }
        else if (v.Shape == 3u) // Chunk: crisp diffuse
        {
            sunTerm = max(nDotL, 0.0f) * 0.85f + 0.15f;
        }
        else // Soft / Streak: wrap lighting
        {
            sunTerm = clamp(nDotL * 0.4f + 0.6f, 0.0f, 1.0f);
        }

        var litColor = v.BaseColor.rgb * (v.AmbientLight * 0.318309886f + v.SunLight * (sunTerm * 0.318309886f));
        litColor = litColor * v.Fog.a + v.Fog.rgb;

        var opacity = clamp(v.BaseColor.a * mask, 0.0f, 1.0f);
        var weight = BlendWeight(v.ViewDepth, opacity);
        var accum = vec4(min(litColor, vec3(200.0f)), 1.0f) * (opacity * weight);

        // Additive HDR emissive light attenuated by fog transmittance.
        var lightOut = v.Emissive * (mask * v.Fog.a);

        return new ParticleTargets(accum, opacity, vec4(lightOut, 0.0f));
    }
}
