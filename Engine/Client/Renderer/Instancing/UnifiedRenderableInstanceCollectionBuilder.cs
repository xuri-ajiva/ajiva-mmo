using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Pipelines;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Animation;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.Systems;
using Engine.Interception;

namespace Engine.Client.Renderer.Instancing;

/// <summary>
/// One instanced draw per different <see cref="Renderable"/> of the entities, plus one dedicated
/// deformable draw per animated entity with a rigged mesh so GPU skinning can write its private vertices.
/// </summary>
public class UnifiedRenderableInstanceCollectionBuilder(NClientEcsWorld world, ResourceManager loader, Scene scene,
    ICamera? camera = null)
    : IRenderableInstanceCollectionBuilder, IDisposable
{
    private readonly NClientEcsWorld _world = world;
    private readonly ICamera? _camera = camera;
    private readonly EntityAppearances _appearances = new(loader, scene);
    private readonly AnimationClipCache _clips = new(loader, scene);

    private u64 _renderableMeshVersion;
    private u64 _animatorVersion;
    private u64 _appearanceVersion;

    /// <summary>A draw per look; kept while entities look like that, so its GPU buffers aren't made again.</summary>
    private readonly Dictionary<(AssetId Mesh, AssetId Material, ShadowCasting Shadows), LookDraw> _looks = [];
    private readonly HashSet<(AssetId Mesh, AssetId Material)> _activeKeys = [];

    /// <summary>Dedicated draws for entities with <see cref="Animator"/> and a rigged mesh.</summary>
    private readonly Dictionary<EntityId, SkinnedEntityDraw> _skinnedDraws = [];
    private readonly List<SkinnedEntityDraw> _activeSkinned = [];
    private readonly HashSet<EntityId> _seenSkinned = [];

    /// <summary>The batched draws in draw order.</summary>
    private readonly List<LookDraw> _groups = [];

    /// <summary>
    /// The transform each entity was last drawn with, by entity index, to smooth from. Kept per entity, not per instance,
    /// because instances shift whenever an entity of the same look comes or goes.
    /// </summary>
    private Matrix4x4[] _shown = [];

    /// <summary>Whose <see cref="_shown"/> it is; an index can belong to a new entity by now.</summary>
    private EntityId[] _shownIds = [];

    /// <summary>What the instances were last made from, and whether every entity had arrived where it should be.</summary>
    private (u64 Position, u64 Rotation, u64 Scale, u64 Predicted) _placed;
    private bool _atRest;

    // Reusable per-frame pose evaluation buffers, grown to the largest active skeleton.
    private BonePose[] _poseA = [];
    private BonePose[] _poseB = [];
    private BonePose[] _poseBlended = [];
    private Matrix4x4[] _modelMatrices = [];
    private Matrix4x4[] _skinMatrices = [];

    public bool HasPendingAssets => _appearances.HasLoading || _clips.HasLoading;

    [TraceInterception]
    public void PrepareDrawEntities(RenderableInstanceCollection target)
    {
        using var sync = _world.Sync.EnterScope();
        if (target.Meshes.Count != _groups.Count + _activeSkinned.Count)
        {
            // The renderer was torn down, which disposed the draws in target.Meshes.
            _looks.Clear();
            _groups.Clear();
            foreach (var skinned in _skinnedDraws.Values) skinned.RestMesh.Dispose();
            _skinnedDraws.Clear();
            _activeSkinned.Clear();
            _renderableMeshVersion = 0;
            _animatorVersion = 0;
        }

        if (_renderableMeshVersion == _world.Renderable.Revision &&
            _animatorVersion == _world.Animator.Revision &&
            _appearanceVersion == _appearances.Version)
        {
            _appearances.TrimUnused();
            return;
        }

        _renderableMeshVersion = _world.Renderable.Revision;
        _animatorVersion = _world.Animator.Revision;
        if (_appearanceVersion != _appearances.Version)
        {
            // A look arrived or changed: its draws have to be made from the new one.
            _appearanceVersion = _appearances.Version;
            foreach (var look in _looks.Values) look.Draw.Dispose();
            _looks.Clear();
            foreach (var skinned in _skinnedDraws.Values) skinned.Dispose();
            _skinnedDraws.Clear();
        }

        _atRest = false;
        foreach (var look in _looks.Values) look.Entities.Clear();
        _seenSkinned.Clear();
        ForwardScan(_world);

        _groups.Clear();
        _activeSkinned.Clear();
        target.Meshes.Clear();
        _activeKeys.Clear();

        foreach (var (key, look) in _looks)
        {
            if (look.Entities.Count == 0)
            {
                look.Draw.Dispose();
                _looks.Remove(key);
                continue;
            }

            _activeKeys.Add((key.Mesh, key.Material));
            _groups.Add(look);
            target.Meshes.Add(look.Draw);
        }

        List<EntityId>? staleSkinned = null;
        foreach (var (entity, skinned) in _skinnedDraws)
        {
            if (!_seenSkinned.Contains(entity))
            {
                (staleSkinned ??= []).Add(entity);
                continue;
            }

            _activeKeys.Add((skinned.Key.Mesh, skinned.Key.Material));
            _activeSkinned.Add(skinned);
            target.Meshes.Add(skinned.Draw);
        }

        if (staleSkinned is not null)
        {
            foreach (var entity in staleSkinned)
            {
                _skinnedDraws[entity].Dispose();
                _skinnedDraws.Remove(entity);
            }
        }

        _appearances.UpdateActive(_activeKeys);
        _appearances.TrimUnused();

        var indices = _world.Renderable.PageCount * EntityPage.Size;
        if (_shown.Length < indices)
        {
            Array.Resize(ref _shown, indices);
            Array.Resize(ref _shownIds, indices);
        }
    }

    internal void ForwardScan(NClientEcsWorld ecs) => _ForwardScan(ecs);

    [ExcludeFromInterception]
    private void _ForwardScan(NClientEcsWorld ecs)
    {
        foreach (var entity in ecs.Query(ecs.Renderable))
        {
            ref readonly var renderable = ref ecs.Renderable.Get(entity);
            var key = (renderable.Mesh, renderable.Material, renderable.Shadows);

            if (ecs.Animator.Has(entity))
            {
                if (_skinnedDraws.TryGetValue(entity, out var existing))
                {
                    if (existing.Key == key)
                    {
                        _seenSkinned.Add(entity);
                        continue;
                    }

                    existing.Dispose();
                    _skinnedDraws.Remove(entity);
                }

                if (_appearances.TryCreateSkinnedDraw((key.Mesh, key.Material), key.Shadows, $"Skinned::{entity}", out var restMesh) is { } draw)
                {
                    _skinnedDraws[entity] = new SkinnedEntityDraw(entity, key, restMesh!, draw);
                    _seenSkinned.Add(entity);
                    continue;
                }
            }

            if (!_looks.TryGetValue(key, out var look))
                _looks[key] = look = new LookDraw(_appearances.CreateDraw((key.Mesh, key.Material), key.Shadows));

            look.Entities.Add(entity);
        }
    }

    [TraceInterception]
    public void UpdateDrawEntities(UpdateInfo info, RenderableInstanceCollection target)
    {
        using var sync = _world.Sync.EnterScope();
        var placed = (_world.Position.Revision, _world.Rotation.Revision, _world.Scale.Revision, _world.PredictedPosition.Revision);
        // The own entity comes and goes with first person.
        var hidesOwn = _camera is { IsFirstPerson: true } && _world.OwnNetEntities.Count > 0;
        if (_atRest && placed == _placed && !hidesOwn) return;
        (_placed, _atRest) = (placed, !hidesOwn);

        f32 sFrame = 1f - MathF.Pow(0.01f, info.DeltaTime * _smoothingFrames);
        foreach (var (draw, entities) in _groups)
        {
            var changed = draw._instanceInfos.Count != entities.Count;
            if (draw._instanceInfos.Count < entities.Count)
            {
                draw._instanceInfos.AddRange(Enumerable.Repeat(new SceneInstance(),
                    entities.Count - draw._instanceInfos.Count));
            }
            else if (draw._instanceInfos.Count > entities.Count)
            {
                draw._instanceInfos.RemoveRange(entities.Count, draw._instanceInfos.Count - entities.Count);
            }

            changed |= CoreLoop(entities, draw, _world, sFrame);
            if (!changed) continue;
            draw.CountInstancesChange();
            _atRest = false;
        }

        foreach (var skinned in _activeSkinned)
        {
            var draw = skinned.Draw;
            if (draw._instanceInfos.Count != 1)
            {
                draw._instanceInfos.Clear();
                draw._instanceInfos.Add(new SceneInstance());
            }

            if (!UpdateSingleInstance(skinned.Entity, draw, _world, sFrame)) continue;
            draw.CountInstancesChange();
            _atRest = false;
        }
    }

    public void CollectDraws(EntityDraws draws)
    {
        foreach (var (draw, entities) in _groups) draws.Add(draw, entities);
        foreach (var skinned in _activeSkinned) draws.Add(skinned.Draw, skinned.Entity);
    }

    [ExcludeFromInterception]
    public void EvaluateAnimations(UpdateInfo info, SkinningPipeline skinning)
    {
        skinning.BeginFrame();
        if (_activeSkinned.Count == 0) return;

        using var sync = _world.Sync.EnterScope();
        foreach (var skinned in _activeSkinned)
        {
            if (!_world.Animator.Has(skinned.Entity)) continue;
            var skinInfo = skinned.RestMesh.Skin;
            if (skinInfo is null) continue;

            var skeleton = skinInfo.Skeleton;
            var boneCount = skeleton.Bones.Count;
            if (boneCount == 0) continue;

            EnsurePoseScratch(boneCount);
            ref readonly var animator = ref _world.Animator.Get(skinned.Entity);
            skinned.SyncAndAdvance(in animator, info.DeltaTime);

            var poseA = _poseA.AsSpan(0, boneCount);
            var poseFinal = poseA;

            var clip = _clips.Get(animator.Clip);
            if (clip is not null)
            {
                var binding = _clips.GetBinding(skeleton, clip);
                PoseEvaluator.SampleClip(skeleton, clip, binding, skinned.LocalTime, animator.Loop, poseA);
            }
            else
            {
                PoseEvaluator.SetBindPose(skeleton, poseA);
            }

            if (!animator.BlendFromClip.IsEmpty && skinned.LocalBlendWeight < 1f)
            {
                var blendClip = _clips.Get(animator.BlendFromClip);
                if (blendClip is not null)
                {
                    var poseB = _poseB.AsSpan(0, boneCount);
                    var poseBlended = _poseBlended.AsSpan(0, boneCount);
                    var fromBinding = _clips.GetBinding(skeleton, blendClip);
                    PoseEvaluator.SampleClip(skeleton, blendClip, fromBinding, skinned.LocalBlendTime, animator.Loop, poseB);
                    PoseEvaluator.BlendPoses(poseB, poseA, skinned.LocalBlendWeight, poseBlended);
                    poseFinal = poseBlended;
                }
            }

            var modelMatrices = _modelMatrices.AsSpan(0, boneCount);
            var skinMatrices = _skinMatrices.AsSpan(0, boneCount);
            PoseEvaluator.ComputeSkinningMatrices(skeleton, poseFinal, modelMatrices, skinMatrices);

            var restGeo = skinned.RestMesh.Geometry;
            var bounds = PoseEvaluator.ComputePoseBounds(skeleton, modelMatrices, (restGeo.Center, restGeo.Radius));
            skinning.Queue(skinned.RestMesh, skinned.Draw.Mesh, skinMatrices, bounds);
        }
    }

    private void EnsurePoseScratch(i32 boneCount)
    {
        if (_poseA.Length >= boneCount) return;
        Array.Resize(ref _poseA, boneCount);
        Array.Resize(ref _poseB, boneCount);
        Array.Resize(ref _poseBlended, boneCount);
        Array.Resize(ref _modelMatrices, boneCount);
        Array.Resize(ref _skinMatrices, boneCount);
    }

    /// <returns>Whether any instance changed.</returns>
    internal bool CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame) => _CoreLoop(entities, dynamicMesh, ecs, sFrame);

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private bool _CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame)
    {
        var changed = false;
        for (var i = 0; i < entities.Count; i++)
            changed |= WriteInstance(entities[i], ref dynamicMesh.InstanceInfos[i], ecs, sFrame);
        return changed;
    }

    [ExcludeFromInterception]
    private bool UpdateSingleInstance(EntityId entity, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs, f32 sFrame) =>
        WriteInstance(entity, ref dynamicMesh.InstanceInfos[0], ecs, sFrame);

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private bool WriteInstance(EntityId entity, ref SceneInstance instance, NClientEcsWorld ecs, f32 sFrame)
    {
        var next = default(Matrix4x4);
        if (ecs.TryGetPlacement(entity, out var transform) && !(_camera is { IsFirstPerson: true } && ecs.IsOwnEntity(entity)))
        {
            ref var shown = ref _shown[entity.Index];
            if (_shownIds[entity.Index] != entity) (shown, _shownIds[entity.Index]) = (default, entity);
            // What this client moves itself is where it should be already.
            next = shown = SmoothStep(shown, transform.Scale, transform.Rotation, transform.Position,
                ecs.PredictedPosition.Has(entity) ? 1 : sFrame);
        }

        if (instance.GetTransform() == next) return false;
        instance.SetTransform(next);
        return true;
    }

    private f32 _smoothingFrames = 10f;
    public ref f32 SmoothingFrames => ref _smoothingFrames;

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static Matrix4x4 SmoothStep(Matrix4x4 current, Vector3 tarScale, Quaternion tarRot, Vector3 tarPos, f32 t)
    {
        var target = Matrix4x4.CreateScale(tarScale) *
                     Matrix4x4.CreateFromQuaternion(tarRot) *
                     Matrix4x4.CreateTranslation(tarPos);
        if (current == default || current == target || IsNear(current, target)) return target;
        // Decompose matrices into components
        Matrix4x4.Decompose(current, out var curScale, out var curRot, out var curPos);

        // Interpolate position, scale, and rotation
        var newPos = Vector3.Lerp(curPos, tarPos, t);
        var newScale = Vector3.Lerp(curScale, tarScale, t);
        var newRot = Quaternion.Slerp(curRot, tarRot, t);

        // Recompose
        return Matrix4x4.CreateScale(newScale) *
               Matrix4x4.CreateFromQuaternion(newRot) *
               Matrix4x4.CreateTranslation(newPos);
    }

    /// <summary>Whether the rest of the way is too short to see.</summary>
    private static bool IsNear(in Matrix4x4 current, in Matrix4x4 target)
    {
        const f32 share = 1e-4f; // Of the entity's size.
        // Far out, steps smaller than this get lost in the position's last digits.
        var away = MathF.Max(1e-4f, target.Translation.Length() * 1e-6f);
        return Vector3.DistanceSquared(current.Translation, target.Translation) <= away * away &&
               IsNearRow(current.X.AsVector3(), target.X.AsVector3()) &&
               IsNearRow(current.Y.AsVector3(), target.Y.AsVector3()) &&
               IsNearRow(current.Z.AsVector3(), target.Z.AsVector3());

        static bool IsNearRow(Vector3 current, Vector3 target) =>
            Vector3.DistanceSquared(current, target) <= share * share * target.LengthSquared();
    }

    public void RequestReBuild()
    {
        _renderableMeshVersion = 0;
    }

    public string Stats()
    {
        return $"Groups: {_groups.Count}, Skinned: {_activeSkinned.Count}, Meshes: {string.Join(", ", _groups.Select(group => group.Entities.Count))}";
    }

    /// <summary>The draws belong to the <see cref="RenderableInstanceCollection"/> they were handed to.</summary>
    public void Dispose()
    {
        foreach (var skinned in _skinnedDraws.Values) skinned.RestMesh.Dispose();
        _skinnedDraws.Clear();
        _activeSkinned.Clear();
        _clips.Dispose();
        _appearances.Dispose();
    }

    // Internal, not private: the trace interceptors are generated outside this class.
    [ExcludeFromInterception]
    internal sealed record LookDraw(PbrInstancedMeshBuffer Draw)
    {
        public List<EntityId> Entities { get; } = [];

        public void Deconstruct(out PbrInstancedMeshBuffer draw, out List<EntityId> entities) =>
            (draw, entities) = (Draw, Entities);
    }

    [ExcludeFromInterception]
    internal sealed record SkinnedEntityDraw(
        EntityId Entity,
        (AssetId Mesh, AssetId Material, ShadowCasting Shadows) Key,
        PbrMesh RestMesh,
        PbrInstancedMeshBuffer Draw) : IDisposable
    {
        private bool _initialized;
        private Animator _lastSeen;
        public f32 LocalTime;
        public f32 LocalBlendTime;
        public f32 LocalBlendWeight;

        /// <summary>
        /// Resets client-side playback clocks whenever the authoritative ECS <see cref="Animator"/> changes, then
        /// advances them by <paramref name="deltaTime"/> without mutating the ECS store.
        /// </summary>
        public void SyncAndAdvance(in Animator animator, f32 deltaTime)
        {
            if (!_initialized || !SameState(in animator, in _lastSeen))
            {
                _initialized = true;
                _lastSeen = animator;
                LocalTime = animator.Time;
                LocalBlendTime = animator.BlendFromTime;
                LocalBlendWeight = animator.BlendWeight;
            }

            if (deltaTime == 0f) return;
            if (animator.Speed != 0f) LocalTime += deltaTime * animator.Speed;
            if (!animator.BlendFromClip.IsEmpty)
            {
                if (animator.Speed != 0f) LocalBlendTime += deltaTime * animator.Speed;
                if (animator.BlendDuration > 0f)
                    LocalBlendWeight = MathF.Min(1f, LocalBlendWeight + deltaTime / animator.BlendDuration);
            }
        }

        private static bool SameState(in Animator a, in Animator b) =>
            a.Clip == b.Clip && a.Time == b.Time && a.Speed == b.Speed && a.Loop == b.Loop &&
            a.BlendFromClip == b.BlendFromClip && a.BlendFromTime == b.BlendFromTime &&
            a.BlendWeight == b.BlendWeight && a.BlendDuration == b.BlendDuration;

        public void Dispose()
        {
            Draw.Dispose();
            RestMesh.Dispose();
        }
    }
}
