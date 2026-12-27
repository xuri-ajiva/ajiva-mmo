using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

using static BuiltIn;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming
#pragma warning disable CS0649 // Field is never assigned to, and will always have its default value

/// <summary>
/// How far discs before the focus reach, per tile of 8x8 pixels: they cover what is sharp around them, so
/// <see cref="DefocusGatherShader"/> has to look for them from there. The first pass, with pixels as input, finds the widest
/// in each tile, the second one, with tiles, those that reach in from the tiles around.
/// </summary>
[GenerateShader]
public partial class DefocusReachShader
{
    [Group(0)] private readonly texture_2d<f32> uSource = null!;
    [Group(0)] private readonly texture_storage_2d<rgba16float, write> uTiles = null!;

    [ComputeShader]
    [WorkgroupSize(8, 8)]
    public void main([Builtin("global_invocation_id")] uvec3 id)
    {
        const i32 tileSize = 8;
        var tiles = vec2i(textureDimensions(uTiles));
        var tile = vec2i(id.xy);
        if (tile.x < tiles.x && tile.y < tiles.y)
        {
            var size = vec2i(textureDimensions(uSource));
            var widest = 0.0f;
            if (size.x == tiles.x && size.y == tiles.y)
            {
                const i32 around = 5;
                for (var y = -around; y <= around; y++)
                {
                    for (var x = -around; x <= around; x++)
                    {
                        var other = tile + vec2i(x, y);
                        if (other.x >= 0 && other.y >= 0 && other.x < size.x && other.y < size.y)
                        {
                            var radius = textureLoad(uSource, other, 0).r;
                            // Between the nearest pixels of the two tiles.
                            var apart = f32(max(max(abs(x), abs(y)) - 1, 0) * tileSize);
                            if (radius > apart)
                            {
                                widest = max(widest, radius);
                            }
                        }
                    }
                }
            }
            else
            {
                for (var y = 0; y < tileSize; y++)
                {
                    for (var x = 0; x < tileSize; x++)
                    {
                        widest = max(widest, -textureLoad(uSource, min(tile * tileSize + vec2i(x, y), size - 1), 0).a);
                    }
                }
            }

            textureStore(uTiles, id.xy, vec4(widest, 0.0f, 0.0f, 0.0f));
        }
    }
}
