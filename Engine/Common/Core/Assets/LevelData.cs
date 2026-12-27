using System.Numerics;
using Engine.Common.Physics;
using MemoryPack;

namespace Engine.Common.Core.Assets;

/// <summary>
/// Named channel presets for level nodes, mapping readable roles onto <see cref="AssetChannels"/>.
/// Level sources may use either a preset name or an explicit list of <see cref="AssetChannels"/> flags.
/// </summary>
public enum LevelChannelPreset : u8
{
    /// <summary>Render only (foliage, decals, cosmetic props, lights, probes).</summary>
    Visual,

    /// <summary>Collision only (invisible walls, blocker shapes).</summary>
    Collider,

    /// <summary>Static rendered geometry with collision (default for models and meshes).</summary>
    Solid,

    /// <summary>Invisible trigger or physics volume read by collision and server logic.</summary>
    Trigger,

    /// <summary>Non-visual server logic (encounter controllers, spawners, markers).</summary>
    Script,

    /// <summary>Rendered, colliding, server-managed ECS entity (default for prefabs).</summary>
    Actor,

    /// <summary>Audio-only emitter or ambient sound zone.</summary>
    Ambient,

    /// <summary>All channels.</summary>
    All,
}

public static class LevelChannelPresets
{
    public static AssetChannels ToChannels(this LevelChannelPreset preset) => preset switch
    {
        LevelChannelPreset.Visual => AssetChannels.Render,
        LevelChannelPreset.Collider => AssetChannels.Collision,
        LevelChannelPreset.Solid => AssetChannels.Render | AssetChannels.Collision,
        LevelChannelPreset.Trigger => AssetChannels.Collision | AssetChannels.Logic,
        LevelChannelPreset.Script => AssetChannels.Logic,
        LevelChannelPreset.Actor => AssetChannels.Render | AssetChannels.Collision | AssetChannels.Logic,
        LevelChannelPreset.Ambient => AssetChannels.Audio,
        LevelChannelPreset.All => AssetChannels.All,
        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, null),
    };
}

/// <summary>Physics simulation role of a level collider or spawned body (matches physics-plan.md).</summary>
public enum PhysicsBodyKind : u8
{
    Static = 0,
    Dynamic = 1,
    Destructible = 2,
}

/// <summary>Named physics surface and fracture material referenced by level colliders and spawns.</summary>
[MemoryPackable]
public sealed partial record PhysicsMaterialData(
    string Name,
    f32 Density = 1000f,
    f32 Friction = 0.5f,
    f32 Restitution = 0.1f,
    f32 BondStrength = 0f);

/// <summary>Level-wide or zone-level environment settings. Null fields leave the underlying default unchanged.</summary>
[MemoryPackable]
public sealed partial record LevelEnvironment(
    LevelSun? Sun = null,
    LevelSky? Sky = null,
    LevelFog? Fog = null,
    LevelColorGrading? ColorGrading = null,
    LevelAutoExposure? AutoExposure = null,
    LevelBloom? Bloom = null,
    LevelIndirectLighting? IndirectLighting = null,
    [property: PaddingFree<Vector3>] Vector3? AmbientColor = null,
    LevelReflections? Reflections = null,
    LevelRain? Rain = null,
    LevelDepthOfField? DepthOfField = null,
    LevelCameraLook? CameraLook = null);

[MemoryPackable]
public sealed partial record LevelSun(
    [property: PaddingFree<f32>] f32? TimeOfDay = null,
    [property: PaddingFree<f32>] f32? SunriseHeading = null);

[MemoryPackable]
public sealed partial record LevelSky(
    [property: PaddingFree<bool>] bool? Enabled = null,
    [property: PaddingFree<f32>] f32? Brightness = null,
    AssetId Cubemap = default,
    [property: PaddingFree<f32>] f32? Overcast = null);

[MemoryPackable]
public sealed partial record LevelFog(
    [property: PaddingFree<bool>] bool? Enabled = null,
    [property: PaddingFree<f32>] f32? Density = null,
    [property: PaddingFree<f32>] f32? Height = null,
    [property: PaddingFree<f32>] f32? Falloff = null,
    [property: PaddingFree<Vector3>] Vector3? Color = null,
    [property: PaddingFree<f32>] f32? Anisotropy = null,
    [property: PaddingFree<f32>] f32? Distance = null,
    [property: PaddingFree<f32>] f32? SunStrength = null,
    [property: PaddingFree<f32>] f32? LampStrength = null,
    [property: PaddingFree<f32>] f32? SkyStrength = null,
    [property: PaddingFree<f32>] f32? StartDistance = null,
    [property: PaddingFree<f32>] f32? FadeDistance = null,
    [property: PaddingFree<f32>] f32? TemporalBlend = null,
    [property: PaddingFree<f32>] f32? BeamSaturation = null,
    [property: PaddingFree<f32>] f32? Patchiness = null,
    [property: PaddingFree<f32>] f32? PatchSize = null,
    [property: PaddingFree<Vector3>] Vector3? Wind = null);

public enum LevelToneMapper : u8
{
    Clamp = 0,
    PbrNeutral = 1,
    AgX = 2,
}

[MemoryPackable]
public sealed partial record LevelColorGrading(
    [property: PaddingFree<f32>] f32? Exposure = null,
    [property: PaddingFree<LevelToneMapper>] LevelToneMapper? ToneMapper = null,
    [property: PaddingFree<f32>] f32? Contrast = null,
    [property: PaddingFree<f32>] f32? Saturation = null,
    [property: PaddingFree<f32>] f32? Temperature = null,
    [property: PaddingFree<f32>] f32? Tint = null,
    [property: PaddingFree<f32>] f32? BlackPoint = null);

/// <summary>What the lens and sensor of a camera do to the picture; 0 for none.</summary>
[MemoryPackable]
public sealed partial record LevelCameraLook(
    [property: PaddingFree<f32>] f32? Vignette = null,
    [property: PaddingFree<f32>] f32? Fringe = null,
    [property: PaddingFree<f32>] f32? Sharpness = null,
    [property: PaddingFree<f32>] f32? Grain = null,
    [property: PaddingFree<f32>] f32? Softness = null);

[MemoryPackable]
public sealed partial record LevelAutoExposure(
    [property: PaddingFree<bool>] bool? Enabled = null,
    [property: PaddingFree<f32>] f32? Strength = null,
    [property: PaddingFree<f32>] f32? Compensation = null,
    [property: PaddingFree<f32>] f32? Least = null,
    [property: PaddingFree<f32>] f32? Most = null,
    [property: PaddingFree<f32>] f32? BrightenSeconds = null,
    [property: PaddingFree<f32>] f32? DarkenSeconds = null);

[MemoryPackable]
public sealed partial record LevelBloom(
    [property: PaddingFree<bool>] bool? Enabled = null,
    [property: PaddingFree<f32>] f32? Strength = null,
    [property: PaddingFree<f32>] f32? Threshold = null,
    [property: PaddingFree<f32>] f32? Knee = null,
    [property: PaddingFree<f32>] f32? Spread = null,
    [property: PaddingFree<i32>] i32? Levels = null,
    [property: PaddingFree<f32>] f32? Damping = null);

[MemoryPackable]
public sealed partial record LevelIndirectLighting(
    [property: PaddingFree<bool>] bool? Enabled = null,
    [property: PaddingFree<f32>] f32? Radius = null,
    [property: PaddingFree<f32>] f32? Thickness = null,
    [property: PaddingFree<u32>] u32? SliceCount = null,
    [property: PaddingFree<u32>] u32? StepCount = null,
    [property: PaddingFree<f32>] f32? AoStrength = null,
    [property: PaddingFree<f32>] f32? IndirectStrength = null);

/// <summary>Whether surfaces mirror what is on the screen.</summary>
[MemoryPackable]
public sealed partial record LevelReflections(
    [property: PaddingFree<bool>] bool? Enabled = null,
    [property: PaddingFree<f32>] f32? MaxRoughness = null,
    [property: PaddingFree<f32>] f32? Thickness = null);

/// <param name="Strength">From 0 for none to 1.</param>
[MemoryPackable]
public sealed partial record LevelRain([property: PaddingFree<f32>] f32? Strength = null);

public enum LevelDefocusBlur : u8
{
    Soft = 0,
    Discs = 1,
    Bokeh = 2,
}

/// <summary>Blurs what is nearer or further away than the focus.</summary>
/// <param name="Aperture">How wide a point far away gets as a share of the picture's height, times the focus distance.</param>
/// <param name="FocusDistance">In metres; 0 focuses on what is in the middle of the picture.</param>
[MemoryPackable]
public sealed partial record LevelDepthOfField(
    [property: PaddingFree<bool>] bool? Enabled = null,
    [property: PaddingFree<f32>] f32? Aperture = null,
    [property: PaddingFree<f32>] f32? FocusDistance = null,
    [property: PaddingFree<f32>] f32? FocusSeconds = null,
    [property: PaddingFree<f32>] f32? MostBlur = null,
    [property: PaddingFree<LevelDefocusBlur>] LevelDefocusBlur? Blur = null);

public enum LevelLightKind : u8
{
    Point = 0,
    Spot = 1,
}

public enum LevelLightMotionKind : u8
{
    None = 0,
    Orbit = 1,
    Flicker = 2,

    /// <summary>
    /// Off until someone comes within <see cref="LevelLightMotion.Radius"/> metres of what is below it, then on at
    /// <see cref="LevelLightMotion.Speed"/> times its light per second. Every client decides that for its own camera.
    /// </summary>
    Approach = 3,

    /// <summary>Flashes <see cref="LevelLightMotion.Speed"/> times a second, like the warning lamps of road works.</summary>
    Blink = 4,

    /// <summary>
    /// Carried by whoever looks, like the headlights of their car: its position and direction are seen from their eyes,
    /// ahead being -Z and level with the ground. Others don't see it.
    /// </summary>
    Carried = 5,
}

/// <summary>Client-side procedural animation for a level light (no server simulation needed).</summary>
[MemoryPackable]
public sealed partial record LevelLightMotion(
    LevelLightMotionKind Kind,
    f32 Radius = 0f,
    f32 Speed = 1f,
    f32 Phase = 0f,
    f32 BobAmplitude = 0f,
    f32 IntensityAmplitude = 0f);

/// <summary>A static or client-animated light baked into the level's render blob.</summary>
/// <param name="InnerAngle">Of a spot light, in degrees from its direction: up to here it is at its full intensity.</param>
/// <param name="OuterAngle">Of a spot light, in degrees from its direction: from here on there is no light.</param>
/// <param name="Size">Half as wide as what glows, in metres. Smooth surfaces mirror a big light as a soft spot, a small one as a sharp and bright one.</param>
/// <param name="Highlights">
/// How strongly surfaces mirror it, from 0 to 1. Less than 1 for a lamp whose model is much dimmer than its light, or is
/// mirrored itself.
/// </param>
/// <param name="ShadowBlur">
/// How wide the soft edge of its shadows is to either side, in metres. Costs more than 0, where the edge is as narrow as
/// the shadow map allows and a fine pattern shows on what is close, like a face.
/// </param>
[MemoryPackable]
public sealed partial record LevelLight(
    string Name,
    LevelLightKind Kind,
    Vector3 Position,
    Vector3 Direction,
    Vector3 Color,
    f32 Intensity,
    f32 Radius,
    bool CastShadows = true,
    LevelLightMotion? Motion = null,
    IReadOnlyList<string>? Tags = null,
    f32 InnerAngle = 0f,
    f32 OuterAngle = 45f,
    f32 Size = 0f,
    f32 Highlights = 1f,
    f32 ShadowBlur = 0f);

/// <summary>Box-projected reflection and irradiance probe for indoor rooms and alcoves.</summary>
/// <param name="SkipsInside">
/// Leaves out what stands completely inside of the box. The projection puts everything on the box's walls, so such things
/// are mirrored in the wrong place; out in the open, where little else is mirrored, that shows.
/// </param>
[MemoryPackable]
public sealed partial record LevelProbe(
    string Name,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Size,
    f32 BlendDistance = 1f,
    i32 Priority = 0,
    AssetId Cubemap = default,
    IReadOnlyList<string>? Tags = null,
    bool SkipsInside = false);

/// <summary>Spatial volume overriding part of the level environment with smooth edge blending.</summary>
[MemoryPackable]
public sealed partial record LevelZone(
    string Name,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Size,
    f32 BlendDistance,
    i32 Priority,
    LevelEnvironment Environment,
    IReadOnlyList<string>? Tags = null);

/// <summary>Coarser representation of a streamed sub-level shown beyond <see cref="Distance"/>.</summary>
[MemoryPackable]
public readonly partial record struct LevelSubLevelLod(f32 Distance, AssetId Level);

/// <summary>
/// Another level that is part of this one: whoever loads this level loads the latest version of that one, once it is
/// near. It isn't a catalog dependency of the parent level.
/// </summary>
/// <param name="Level">An <see cref="AssetType.Level"/>, or an <see cref="AssetType.Generator"/> that makes one.</param>
/// <param name="Generator">The name of what made it or makes it; null if nothing did.</param>
/// <param name="Seed">For an <see cref="AssetType.Generator"/>.</param>
/// <param name="BoundsMin">
/// In the sub-level's own space, as <paramref name="BoundsMax"/>. Measured when the parent is cooked, so they are out
/// of date once the sub-level grows.
/// </param>
/// <param name="LoadDistance"><see cref="AnyDistance"/> if it is always there with the parent.</param>
/// <param name="UsesWorldSeed">Its seed comes from that of the world and its place in there instead (<see cref="WorldRoot"/>).</param>
[MemoryPackable]
public sealed partial record LevelSubLevel(
    string Name,
    AssetId Level,
    string? Generator,
    u64 Seed,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    f32 LoadDistance,
    f32 UnloadDistance,
    IReadOnlyList<LevelSubLevelLod> Lods,
    IReadOnlyList<string>? Tags,
    Vector3 Scale,
    bool UsesWorldSeed = false)
{
    public const f32 AnyDistance = f32.PositiveInfinity;
}

/// <summary>
/// Render-channel blob of an <see cref="AssetType.Level"/> asset: flattened static meshes, lighting, environment,
/// probes, mood zones, and soft references to streamed/procedural sub-levels.
/// </summary>
/// <param name="UseDemoLights">Nothing reads it; without it, no level cooked so far could be read.</param>
[MemoryPackable]
public sealed partial record LevelRenderData(
    StaticScene Geometry,
    LevelEnvironment? Environment,
    IReadOnlyList<LevelLight> Lights,
    IReadOnlyList<LevelProbe> Probes,
    IReadOnlyList<LevelZone> Zones,
    IReadOnlyList<LevelSubLevel> SubLevels,
    bool UseDemoLights = false);

/// <summary>One static or destructible collision mesh placement in world space.</summary>
[MemoryPackable]
public sealed partial record LevelColliderInstance(
    AssetId Mesh,
    Matrix4x4 Transform,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    PhysicsBodyKind BodyKind = PhysicsBodyKind.Static,
    i32 MaterialIndex = -1,
    bool Anchor = false,
    IReadOnlyList<string>? Tags = null);

/// <summary>An oriented box trigger or physics volume (gravity, drag, encounter boundary).</summary>
/// <param name="Layers">What it notices and has an effect on; null for everything.</param>
[MemoryPackable]
public sealed partial record LevelTriggerVolume(
    string Name,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Size,
    IReadOnlyList<string>? Tags = null,
    LevelVolumeEffects? Effects = null,
    IReadOnlyList<CollisionLayer>? Layers = null);

/// <summary>
/// What a <see cref="LevelTriggerVolume"/> does to bodies in it; null leaves things as they are. Vectors are in world
/// space. Servers and clients both apply them, so what moves differently in it does so for everyone.
/// </summary>
/// <param name="Gravity">Instead of the usual gravity, in m/s².</param>
/// <param name="Wind">Speed of the air in it, in m/s.</param>
/// <param name="Drag">How hard the air holds on to bodies, per second. Without wind it brakes them, like water.</param>
/// <param name="Delete">Its server deletes what enters it, such as below the floor. Players stay.</param>
/// <param name="Priority">Where volumes overlap, the higher one decides.</param>
[MemoryPackable]
public sealed partial record LevelVolumeEffects(
    [property: PaddingFree<Vector3>] Vector3? Gravity = null,
    [property: PaddingFree<Vector3>] Vector3? Wind = null,
    [property: PaddingFree<f32>] f32? Drag = null,
    bool Delete = false,
    i32 Priority = 0);

/// <summary>Collision-channel blob of an <see cref="AssetType.Level"/> asset, consumed by server and client physics.</summary>
/// <param name="IgnoredLayers">Layers that pass through each other, from the project the level was cooked in.</param>
[MemoryPackable]
public sealed partial record LevelCollisionData(
    IReadOnlyList<PhysicsMaterialData> Materials,
    IReadOnlyList<LevelColliderInstance> Instances,
    IReadOnlyList<LevelTriggerVolume> Triggers,
    IReadOnlyList<LevelSubLevel>? SubLevels = null,
    IReadOnlyList<LayerPair>? IgnoredLayers = null);

/// <summary>A placed prefab or inline ECS entity spawned by the worker owning its region.</summary>
/// <param name="CastShadows">False turns off the shadows of all its entities, whatever the prefab says.</param>
[MemoryPackable]
public sealed partial record LevelSpawn(
    string Name,
    AssetId Prefab,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Scale,
    IReadOnlyList<PrefabComponent> Components,
    PhysicsBodyKind BodyKind = PhysicsBodyKind.Dynamic,
    string? PhysicsMaterial = null,
    bool Anchor = false,
    IReadOnlyList<string>? Tags = null,
    bool CastShadows = true);

/// <summary>A named world-space transform used by scripts and spawn logic (player spawns, boss arenas, patrols).</summary>
[MemoryPackable]
public sealed partial record LevelMarker(
    string Name,
    string Role,
    Vector3 Position,
    Quaternion Rotation,
    IReadOnlyList<string>? Tags = null);

public enum LevelSlotKind : u8
{
    Asset = 0,
    Node = 1,
    String = 2,
    Number = 3,
    Bool = 4,
    Vector3 = 5,
}

/// <summary>One typed binding for a reusable level script slot (Unity-style script reference).</summary>
[MemoryPackable]
public sealed partial record LevelSlotValue(
    LevelSlotKind Kind,
    AssetId Asset = default,
    string? Text = null,
    f64 Number = 0,
    bool Flag = false,
    Vector3 Vector = default);

/// <summary>A reusable script attached in the level with typed slot bindings.</summary>
[MemoryPackable]
public sealed partial record LevelScriptBinding(
    string Name,
    string ScriptType,
    Vector3 Position,
    Quaternion Rotation,
    IReadOnlyDictionary<string, LevelSlotValue> Slots,
    IReadOnlyList<string>? Tags = null);

/// <summary>
/// Logic-channel blob of an <see cref="AssetType.Level"/> asset: server-owned spawns, markers, script slot bindings,
/// dynamic preload alias map, and sub-level metadata.
/// </summary>
[MemoryPackable]
public sealed partial record LevelLogicData(
    IReadOnlyList<LevelSpawn> Spawns,
    IReadOnlyList<LevelMarker> Markers,
    IReadOnlyList<LevelScriptBinding> Scripts,
    IReadOnlyDictionary<string, AssetId> Preload,
    IReadOnlyList<LevelSubLevel> SubLevels);
