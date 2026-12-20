using Generators;
using GlmSharp;

namespace Client.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>Tile grid dimensions and bucket counts for visibility-buffer surface classification.</summary>
[GenerateWgsl]
public partial struct TileUniforms(
    uvec2 tileCounts,
    u32 bucketCount,
    // u32s of one tile's bucket set.
    u32 setLength
);

/// <summary>
/// Pixels to shade with one bucket: a tile, for every pixel whose main surface is the bucket's, or a single pixel's
/// further surface.
/// </summary>
[GenerateWgsl]
public partial struct SurfaceWork(
    // Of the tile or pixel, y in the upper 16 bits.
    u32 position,
    // For a tile its bucket. For a pixel how many samples the surface covers, with the top bit set.
    u32 bucketOrCoverage,
    // For a pixel the surface's triangle.
    u32 id
);

[GenerateWgsl]
public partial struct SurfaceWorkBuffer(
    SurfaceWork[] items
);
