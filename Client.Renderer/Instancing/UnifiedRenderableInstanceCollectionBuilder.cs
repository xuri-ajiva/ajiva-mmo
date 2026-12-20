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

    /// <summary>A draw per look; kept while entities look like that, so its GPU buffers aren't made again.</summary>
    private readonly Dictionary<(AssetId Mesh, AssetId Material), LookDraw> _looks = [];
    private readonly HashSet<(AssetId Mesh, AssetId Material)> _activeKeys = [];

    /// <summary>The draws in draw order; a draw's object id is its index plus one.</summary>
    private readonly List<LookDraw> _groups = [];

    /// <summary>
    /// The transform each entity was last drawn with, by entity index, to smooth from. Kept per entity, not per instance,
    /// because instances shift whenever an entity of the same look comes or goes.
    /// </summary>
    private Matrix4x4[] _shown = [];

    /// <summary>Whose <see cref="_shown"/> it is; an index can belong to a new entity by now.</summary>
    private EntityId[] _shownIds = [];

    [TraceInterception]
    public void PrepareDrawEntities(RenderableInstanceCollection target)
    {
        using var sync = _world.Sync.EnterScope();
        if (target.Meshes.Count != _groups.Count)
        {
            // The renderer was torn down, which disposed the draws.
            _looks.Clear();
            _groups.Clear();
            _renderableMeshVersion = 0;
        }

        if (_renderableMeshVersion == _world.Renderable.Revision && _appearanceVersion == _appearances.Version)
        {
            _appearances.TrimUnused();
            return;
        }
        _renderableMeshVersion = _world.Renderable.Revision;
        if (_appearanceVersion != _appearances.Version)
        {
            // A look arrived or changed: its draws have to be made from the new one.
            _appearanceVersion = _appearances.Version;
            foreach (var look in _looks.Values) look.Draw.Dispose();
            _looks.Clear();
        }

        foreach (var look in _looks.Values) look.Entities.Clear();
        ForwardScan(_world);

        _groups.Clear();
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
    }

    internal void CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame) => _CoreLoop(entities, dynamicMesh, ecs, sFrame);

    [ExcludeFromInterception]
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private void _CoreLoop(List<EntityId> entities, PbrInstancedMeshBuffer dynamicMesh, NClientEcsWorld ecs,
        f32 sFrame)
    {
        for (var i = 0; i < entities.Count; i++)
        {
            var entity = entities[i];
            ref var instance = ref dynamicMesh.InstanceInfos[i];
            if (ecs.TryGetPlacement(entity, out var transform))
            {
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
        return $"Groups: {_groups.Count}, Meshes: {string.Join(", ", _groups.Select(group => group.Entities.Count))}";
    }

    public EntityId GetEntityId(u32 selectedObjectId, u32 selectedInstanceId)
    {
        return selectedObjectId - 1 < (u32)_groups.Count &&
               selectedInstanceId < _groups[(i32)selectedObjectId - 1].Entities.Count
            ? _groups[(i32)selectedObjectId - 1].Entities[(i32)selectedInstanceId]
            : EntityId.Invalid;
    }

    /// <summary>The draws belong to the <see cref="RenderableInstanceCollection"/> they were handed to.</summary>
    public void Dispose() => _appearances.Dispose();

    // Internal, not private: the trace interceptors are generated outside this class.
    [ExcludeFromInterception]
    internal sealed record LookDraw(PbrInstancedMeshBuffer Draw)
    {
        public List<EntityId> Entities { get; } = [];

        public void Deconstruct(out PbrInstancedMeshBuffer draw, out List<EntityId> entities) =>
            (draw, entities) = (Draw, Entities);
    }
}