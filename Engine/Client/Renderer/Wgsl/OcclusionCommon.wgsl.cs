using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Depth-pyramid sphere occlusion test shared by early and late meshlet culling shaders.</summary>
[GenerateWgsl]
public static partial class OcclusionCommon
{
    /// <summary>
    /// Whether everything in the sphere's box on screen is nearer than the sphere's nearest point. A level is picked
    /// where the box touches no more than two texels along each axis. A pixel around the box is included, because
    /// edges drawn with more samples than the pyramid reach past what it saw.
    /// </summary>
    public static bool IsHidden(Occluders ubOccluders, texture_2d<f32> uDepthPyramid, vec4 sphere)
    {
        var center = (ubOccluders.View * vec4(sphere.xyz, 1.0f)).xyz;
        var distance = -center.z;
        var radius = sphere.w;
        if (ubOccluders.PyramidSize.x == 0.0f || distance - radius <= 0.01f)
        {
            return false;
        }

        // The sphere's outline on the x and y axes (Mara and McGuire, "2D Polyhedral Bounds of a Clipped,
        // Perspective-Projected 3D Sphere").
        var tangentSqr = distance * distance - radius * radius;
        var vx = sqrt(center.x * center.x + tangentSqr);
        var vy = sqrt(center.y * center.y + tangentSqr);
        var left = (vx * center.x - distance * radius) / (vx * distance + center.x * radius);
        var right = (vx * center.x + distance * radius) / (vx * distance - center.x * radius);
        var bottom = (vy * center.y - distance * radius) / (vy * distance + center.y * radius);
        var top = (vy * center.y + distance * radius) / (vy * distance - center.y * radius);
        var scale = ubOccluders.ProjectionScale * 0.5f;
        var low = vec2(0.5f + left * scale.x, 0.5f - top * scale.y) - ubOccluders.PixelSize;
        var high = vec2(0.5f + right * scale.x, 0.5f - bottom * scale.y) + ubOccluders.PixelSize;
        var first = clamp(low, vec2(0.0f), vec2(1.0f)) * ubOccluders.PyramidSize;
        var last = clamp(high, vec2(0.0f), vec2(1.0f)) * ubOccluders.PyramidSize;

        var levels = textureNumLevels(uDepthPyramid);
        var extent = max(max(last.x - first.x, last.y - first.y), 1.0f);
        var level = min(u32(ceil(log2(extent))), levels - 1u);
        var texels = exp2(f32(level));
        var end = textureDimensions(uDepthPyramid, level) - 1u;
        var a = min(vec2u(first / texels), end);
        var b = min(vec2u(last / texels), end);
        var farthest = min(
            min(textureLoad(uDepthPyramid, a, level).r, textureLoad(uDepthPyramid, b, level).r),
            min(textureLoad(uDepthPyramid, vec2u(a.x, b.y), level).r, textureLoad(uDepthPyramid, vec2u(b.x, a.y), level).r));
        return ubOccluders.DepthOffset + ubOccluders.DepthFactor / (distance - radius) < farthest;
    }
}
