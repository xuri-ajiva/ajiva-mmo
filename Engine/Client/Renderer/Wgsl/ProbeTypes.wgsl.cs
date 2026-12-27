using Engine.Generators;
using GlmSharp;

namespace Engine.Client.Renderer.Wgsl;

// ReSharper disable UnusedMember.Global
// ReSharper disable InconsistentNaming

/// <summary>
/// One local reflection and irradiance probe in GPU memory (16-byte aligned).
/// <para>
/// <c>invRotRow0..2.xyz</c> store the world-to-probe-local orthonormal rotation matrix; their <c>.w</c> components pack
/// the probe center in world space. <c>halfSizeAndBlend</c> holds the local box half-extents and inward blend distance.
/// <c>sh0..sh8</c> hold the 9-band spherical harmonics irradiance written on the GPU by <see cref="ProbeIrradianceShader"/>.
/// </para>
/// </summary>
[GenerateWgsl]
public partial struct ProbeData(
    vec4 invRotRow0,
    vec4 invRotRow1,
    vec4 invRotRow2,
    vec4 halfSizeAndBlend,
    vec4 sh0,
    vec4 sh1,
    vec4 sh2,
    vec4 sh3,
    vec4 sh4,
    vec4 sh5,
    vec4 sh6,
    vec4 sh7,
    vec4 sh8
);

/// <summary>
/// The probes of the loaded level. <c>count</c> of them are ready; <c>order0</c> and <c>order1</c> list where those are in
/// <c>items</c>, four bits each, by descending priority so inner rooms override outer halls (<see cref="ProbeCommon.ProbeSlot"/>).
/// </summary>
[GenerateWgsl]
public partial struct ProbesBuffer(
    u32 count,
    u32 order0,
    u32 order1,
    u32 pad0,
    ProbeData[] items
);

/// <summary>Per-face camera and lighting uniforms for <see cref="ProbeCaptureShader"/>.</summary>
[GenerateWgsl]
public partial struct ProbeCaptureUniform(
    mat4 viewProjection,
    vec3 probePosition,
    u32 lightCount,
    vec3 ambientColor,
    u32 padding0
);

/// <summary>Parameters for prefiltering one mip level of one probe cubemap.</summary>
[GenerateWgsl]
public partial struct ProbePrefilterUniform(
    f32 roughness,
    f32 sourceSize,
    f32 sharpLevel,
    f32 padding0
);

/// <summary>Which slot in <see cref="ProbesBuffer"/> <see cref="ProbeIrradianceShader"/> writes into.</summary>
[GenerateWgsl]
public partial struct ProbeIrradianceUniform(
    u32 probeIndex,
    u32 pad0,
    u32 pad1,
    u32 pad2
);
