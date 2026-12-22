using System.Numerics;
using MemoryPack;

namespace Common.Assets;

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
    Vector3? AmbientColor = null);

[MemoryPackable]
public sealed partial record LevelSun(f32? TimeOfDay = null, f32? SunriseHeading = null);

[MemoryPackable]
public sealed partial record LevelSky(bool? Enabled = null, f32? Brightness = null, AssetId Cubemap = default);

[MemoryPackable]
public sealed partial record LevelFog(
    bool? Enabled = null,
    f32? Density = null,
    f32? Height = null,
    f32? Falloff = null,
    Vector3? Color = null,
    f32? Anisotropy = null,
    f32? Distance = null,
    f32? SunStrength = null,
    f32? LampStrength = null,
    f32? SkyStrength = null,
    f32? StartDistance = null,
    f32? FadeDistance = null,
    f32? TemporalBlend = null,
    f32? BeamSaturation = null);

public enum LevelToneMapper : u8
{
    Clamp = 0,
    PbrNeutral = 1,
    AgX = 2,
}

[MemoryPackable]
public sealed partial record LevelColorGrading(f32? Exposure = null, LevelToneMapper? ToneMapper = null);

[MemoryPackable]
public sealed partial record LevelAutoExposure(
    bool? Enabled = null,
    f32? Strength = null,
    f32? Compensation = null,
    f32? Least = null,
    f32? Most = null,
    f32? BrightenSeconds = null,
    f32? DarkenSeconds = null);

[MemoryPackable]
public sealed partial record LevelBloom(
    bool? Enabled = null,
    f32? Strength = null,
    f32? Threshold = null,
    f32? Knee = null,
    f32? Spread = null,
    i32? Levels = null,
    f32? Damping = null);

[MemoryPackable]
public sealed partial record LevelIndirectLighting(
    bool? Enabled = null,
    f32? Radius = null,
    f32? Thickness = null,
    u32? SliceCount = null,
    u32? StepCount = null,
    f32? AoStrength = null,
    f32? IndirectStrength = null);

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
    IReadOnlyList<string>? Tags = null);

/// <summary>Box-projected reflection and irradiance probe for indoor rooms and alcoves.</summary>
[MemoryPackable]
public sealed partial record LevelProbe(
    string Name,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Size,
    f32 BlendDistance = 1f,
    i32 Priority = 0,
    AssetId Cubemap = default,
    IReadOnlyList<string>? Tags = null);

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
/// A streamed or procedural sub-level referenced softly by <see cref="Level"/> (or <see cref="Generator"/>).
/// Not part of the parent level's catalog dependency closure, so distant cities and rooms stream on demand.
/// </summary>
/// <param name="BoundsMin">In the sub-level's own space, as <paramref name="BoundsMax"/>.</param>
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
    Vector3 Scale);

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
[MemoryPackable]
public sealed partial record LevelTriggerVolume(
    string Name,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Size,
    IReadOnlyList<string>? Tags = null,
    LevelVolumeEffects? Effects = null);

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
    Vector3? Gravity = null,
    Vector3? Wind = null,
    f32? Drag = null,
    bool Delete = false,
    i32 Priority = 0);

/// <summary>Collision-channel blob of an <see cref="AssetType.Level"/> asset, consumed by server and client physics.</summary>
[MemoryPackable]
public sealed partial record LevelCollisionData(
    IReadOnlyList<PhysicsMaterialData> Materials,
    IReadOnlyList<LevelColliderInstance> Instances,
    IReadOnlyList<LevelTriggerVolume> Triggers,
    IReadOnlyList<LevelSubLevel>? SubLevels = null);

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
