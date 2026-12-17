using System.Numerics;
using System.Runtime.CompilerServices;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common.Assets;
using Common.Ecs;
using Common.Systems;
using Interception;

namespace Client.Renderer.Instancing;

/// <summary>One instanced draw per (mesh, material) pair of the entities' <see cref="Renderable"/>.</summary>
public class UnifiedRenderableInstanceCollectionBuilder(NClientEcsWorld world, ResourceManager loader, Scene scene)
    : IRenderableInstanceCollectionBuilder, IDisposable
{
    private readonly NClientEcsWorld _world = world;
    private readonly EntityAppearances _appearances = new(loader, scene);

    private u64 _renderableMeshVersion;
    private u64 _appearanceVersion;
    private readonly Dictionary<(AssetId Mesh, AssetId Material), List<EntityId>> _entitiesByLook = [];

    /// <summary>The entities of each draw, in draw order; a draw's object id is its index plus one.</summary>
    private readonly List<List<EntityId>> _groups = [];

    [TraceInterception]
    public void PrepareDrawEntities(RenderableInstanceCollection target)
    {
        if (_renderableMeshVersion == _world.RenderEntityVersion && _appearanceVersion == _appearances.Version) return;
        _renderableMeshVersion = _world.RenderEntityVersion;
        _appearanceVersion = _appearances.Version;

        _entitiesByLook.Clear();
        _groups.Clear();
        ForwardScan(_world);

        foreach (var mesh in target.OpaqueMeshes) mesh.Dispose();
        target.OpaqueMeshes.Clear();
        foreach (var (look, entities) in _entitiesByLook)
        {
            _groups.Add(entities);
            target.OpaqueMeshes.Add(_appearances.CreateDraw(look));
        }
    }

    internal void ForwardScan(NClientEcsWorld ecs) => _ForwardScan(ecs);

    [ExcludeFromInterception]
    private void _ForwardScan(NClientEcsWorld ecs)
    {
        foreach (var kv in ecs.Renderable)
        {
            var look = (kv.Value.Mesh, kv.Value.Material);
            if (!_entitiesByLook.TryGetValue(look, out var list))
                _entitiesByLook[look] = list = [];

            list.Add(kv.Key);
        }
    }

    [TraceInterception]
    public void UpdateDrawEntities(UpdateInfo info, RenderableInstanceCollection target)
    {
        //UpdateScene(queue, _sceneRenderCollection.StaticMeshes);
        f32 sFrame = 1f - MathF.Pow(0.01f, info.DeltaTime * _smoothingFrames);
        var index = 0;
        foreach (var entities in _groups)
        {
            var dynamicMesh = target.OpaqueMeshes[index++];
            dynamicMesh.MaterialUniform.ObjectId = (u32)index;

            if (dynamicMesh._instanceInfos.Count < entities.Count)
            {
                dynamicMesh._instanceInfos.AddRange(Enumerable.Repeat(new PbrGBufferShader.Instance(),
                    entities.Count - dynamicMesh._instanceInfos.Count));
            }
            else if (dynamicMesh._instanceInfos.Count > entities.Count)
            {
                dynamicMesh._instanceInfos.RemoveRange(entities.Count,
                    dynamicMesh._instanceInfos.Count - entities.Count);
            }

            CoreLoop(entities, dynamicMesh, _world, sFrame);
        }
    }

    internal void CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame) => _CoreLoopV2(entities, dynamicMesh, ecs, sFrame);

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void _CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame)
    {
        for (var i = 0; i < entities.Count; i++)
        {
            var entity = entities[i];
            ref var instance = ref dynamicMesh.InstanceInfos[i];
            if (ecs.Position.TryGet(entity, out var pos) &&
                ecs.Rotation.TryGet(entity, out var rot) &&
                ecs.Scale.TryGet(entity, out var scale))
            {
                var cc = _world.Grid!.GetChunkCoord(pos.Value, 0);
                const f32 max = 10.0f;
                instance.HighlightColorRef = _chunkColors ? new Vector4(cc.X / max, cc.Y / max, cc.Z / max, 1f) : default;
                var currentTransform = instance.GetTransform();
                var blended = SmoothStep(currentTransform, scale.Value, rot.Value, pos.Value, sFrame);
                instance.SetTransform(blended);
            }
            else
            {
                instance.SetTransform(default);
            }
        }
    }

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void _CoreLoopV2(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame)
    {
        for (var i = 0; i < entities.Count; i++)
        {
            var entity = entities[i];
            ref var instance = ref dynamicMesh.InstanceInfos[i];
            if (ecs.Transform.TryGet(entity, out var transform))
            {
                var cc = _world.Grid!.GetChunkCoord(transform.Position, 0);
                const f32 max = 10.0f;
                instance.HighlightColorRef = _chunkColors ? new Vector4(cc.X / max, cc.Y / max, cc.Z / max, 1f) : default;
                var currentTransform = instance.GetTransform();
                var blended = SmoothStep(currentTransform, transform.Scale, transform.Rotation,
                    transform.Position, sFrame);
                instance.SetTransform(blended);
            }
            else
            {
                instance.SetTransform(default);
            }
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
        return $"Groups: {_groups.Count}, Meshes: {string.Join(", ", _groups.Select(group => group.Count))}";
    }

    public EntityId GetEntityId(u32 selectedObjectId, u32 selectedInstanceId)
    {
        return selectedObjectId - 1 < (u32)_groups.Count && selectedInstanceId < _groups[(i32)selectedObjectId - 1].Count
            ? _groups[(i32)selectedObjectId - 1][(i32)selectedInstanceId]
            : EntityId.Invalid;
    }

    public void Dispose() => _appearances.Dispose();
}