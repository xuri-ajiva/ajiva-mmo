using System.Numerics;
using System.Runtime.CompilerServices;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Pipelines;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common.Animation;
using Common.Assets;
using Common.Ecs;
using Common.Systems;
using Interception;

namespace Client.Renderer.Instancing;

/// <summary>
/// One instanced draw per (mesh, material) pair of the entities' <see cref="Renderable"/>, plus one dedicated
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
    private readonly Dictionary<(AssetId Mesh, AssetId Material), LookDraw> _looks = [];
    private readonly HashSet<(AssetId Mesh, AssetId Material)> _activeKeys = [];

    /// <summary>Dedicated draws for entities with <see cref="Animator"/> and a rigged mesh.</summary>
    private readonly Dictionary<EntityId, SkinnedEntityDraw> _skinnedDraws = [];
    private readonly List<SkinnedEntityDraw> _activeSkinned = [];
    private readonly HashSet<EntityId> _seenSkinned = [];

    /// <summary>The batched draws in draw order; a draw's object id is its index plus one.</summary>
    private readonly List<LookDraw> _groups = [];

    /// <summary>
    /// The transform each entity was last drawn with, by entity index, to smooth from. Kept per entity, not per instance,
    /// because instances shift whenever an entity of the same look comes or goes.
    /// </summary>
    private Matrix4x4[] _shown = [];

    /// <summary>Whose <see cref="_shown"/> it is; an index can belong to a new entity by now.</summary>
    private EntityId[] _shownIds = [];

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

            _activeKeys.Add(key);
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

            _activeKeys.Add(skinned.Key);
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
            var key = (renderable.Mesh, renderable.Material);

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

                if (_appearances.TryCreateSkinnedDraw(key, $"Skinned::{entity}", out var restMesh) is { } draw)
                {
                    _skinnedDraws[entity] = new SkinnedEntityDraw(entity, key, restMesh!, draw);
                    _seenSkinned.Add(entity);
                    continue;
                }
            }

            if (!_looks.TryGetValue(key, out var look))
                _looks[key] = look = new LookDraw(_appearances.CreateDraw(key));

            look.Entities.Add(entity);
        }
    }

    [TraceInterception]
    public void UpdateDrawEntities(UpdateInfo info, RenderableInstanceCollection target)
    {
        using var sync = _world.Sync.EnterScope();
        f32 sFrame = 1f - MathF.Pow(0.01f, info.DeltaTime * _smoothingFrames);
        var index = 0;
        foreach (var (draw, entities) in _groups)
        {
            index++;
            draw.Material.ObjectId = (u32)index;

            if (draw._instanceInfos.Count < entities.Count)
            {
                draw._instanceInfos.AddRange(Enumerable.Repeat(new SceneInstance(),
                    entities.Count - draw._instanceInfos.Count));
            }
            else if (draw._instanceInfos.Count > entities.Count)
            {
                draw._instanceInfos.RemoveRange(entities.Count, draw._instanceInfos.Count - entities.Count);
            }

            CoreLoop(entities, draw, _world, sFrame);
        }

        foreach (var skinned in _activeSkinned)
        {
            index++;
            var draw = skinned.Draw;
            draw.Material.ObjectId = (u32)index;
            if (draw._instanceInfos.Count != 1)
            {
                draw._instanceInfos.Clear();
                draw._instanceInfos.Add(new SceneInstance());
            }

            UpdateSingleInstance(skinned.Entity, draw, _world, sFrame);
        }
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

    internal void CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame) => _CoreLoop(entities, dynamicMesh, ecs, sFrame);

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void _CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame)
    {
        for (var i = 0; i < entities.Count; i++)
            WriteInstance(entities[i], ref dynamicMesh.InstanceInfos[i], ecs, sFrame);
    }

    [ExcludeFromInterception]
    private void UpdateSingleInstance(EntityId entity, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs, f32 sFrame) =>
        WriteInstance(entity, ref dynamicMesh.InstanceInfos[0], ecs, sFrame);

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void WriteInstance(EntityId entity, ref SceneInstance instance, NClientEcsWorld ecs, f32 sFrame)
    {
        if (ecs.TryGetPlacement(entity, out var transform))
        {
            if (_camera is not null && ecs.IsOwnEntity(entity) &&
                Vector3.DistanceSquared(_camera.Views.Shown.Position, transform.Position) < 1.1f * 1.1f)
            {
                instance.SetTransform(default);
                return;
            }

            ref var shown = ref _shown[entity.Index];
            if (_shownIds[entity.Index] != entity) (shown, _shownIds[entity.Index]) = (default, entity);
            var cc = _world.Grid!.GetChunkCoord(transform.Position, 0);
            const f32 max = 10.0f;
            instance.HighlightColorRef = _chunkColors ? new Vector4(cc.X / max, cc.Y / max, cc.Z / max, 1f) : default;
            shown = SmoothStep(shown, transform.Scale, transform.Rotation, transform.Position, sFrame);
            instance.SetTransform(shown);
        }
        else
        {
            instance.SetTransform(default);
        }
    }

    private f32 _smoothingFrames = 10f;
    public ref f32 SmoothingFrames => ref _smoothingFrames;

    private bool _chunkColors;
    public ref bool ChunkColors => ref _chunkColors;

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static Matrix4x4 SmoothStep(Matrix4x4 current, Vector3 tarScale, Quaternion tarRot, Vector3 tarPos, f32 t)
    {
        if (current == default)
            return Matrix4x4.CreateScale(tarScale) *
                   Matrix4x4.CreateFromQuaternion(tarRot) *
                   Matrix4x4.CreateTranslation(tarPos);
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

    public void RequestReBuild()
    {
        _renderableMeshVersion = 0;
    }

    public string Stats()
    {
        return $"Groups: {_groups.Count}, Skinned: {_activeSkinned.Count}, Meshes: {string.Join(", ", _groups.Select(group => group.Entities.Count))}";
    }

    public EntityId GetEntityId(u32 selectedObjectId, u32 selectedInstanceId)
    {
        var idx = (i32)selectedObjectId - 1;
        if (idx < 0) return EntityId.Invalid;
        if (idx < _groups.Count)
            return selectedInstanceId < _groups[idx].Entities.Count
                ? _groups[idx].Entities[(i32)selectedInstanceId]
                : EntityId.Invalid;

        var skinnedIdx = idx - _groups.Count;
        return skinnedIdx < _activeSkinned.Count && selectedInstanceId == 0
            ? _activeSkinned[skinnedIdx].Entity
            : EntityId.Invalid;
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
        (AssetId Mesh, AssetId Material) Key,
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
