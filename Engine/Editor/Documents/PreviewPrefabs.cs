using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Engine.Editor.Assets;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Ecs;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Documents;

/// <summary>
/// The prefabs that documents contain, put together as a cook would: files as they are on disk now, others as the
/// catalog has them.
/// </summary>
/// <param name="assets">Null without an asset source: only files can be read then.</param>
[RequiresUnreferencedCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
[RequiresDynamicCode("Reads components through reflection-based System.Text.Json; editor tooling only.")]
internal sealed class PreviewPrefabs(PreviewAssets? assets)
{
    private const string FileSuffix = PrefabCooker.Suffix;

    /// <summary>What a reference in a file means.</summary>
    /// <param name="reference">Without an alias.</param>
    public delegate AssetId Resolver(string reference, string file);

    private readonly Dictionary<string, FilePrefab> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AssetId, PreviewPrefab> _catalog = [];
    private readonly HashSet<string> _reading = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads files again when they are asked for next, such as when the catalog has new parts for them.</summary>
    public void Forget() => _files.Clear();

    /// <summary>The prefab a document names, or null while it loads. The same object as long as nothing in it changed.</summary>
    /// <param name="reference">Without an alias.</param>
    /// <exception cref="InvalidDataException">There is no such prefab, or it wouldn't cook.</exception>
    public PreviewPrefab? Find(string reference, string documentPath, Resolver resolve)
    {
        if (reference.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var path = AssetPreviewResolver.ResolveFilePath(reference, documentPath)!;
            return File.Exists(path) ? Read(path, resolve) : throw new InvalidDataException($"There is no prefab file {path}.");
        }

        var id = resolve(reference, documentPath);
        string? problem = null;
        if (assets?.Prefab(id, out problem) is not { } data)
            return problem is null ? null : throw new InvalidDataException($"The prefab {reference} can't be shown: {problem}");
        if (_catalog.TryGetValue(id, out var known) && ReferenceEquals(known.Data, data)) return known;
        return _catalog[id] = new PreviewPrefab(data);
    }

    private PreviewPrefab? Read(string path, Resolver resolve)
    {
        if (!_reading.Add(path)) throw new InvalidDataException($"The prefab {path} contains itself.");
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            var known = _files.GetValueOrDefault(path);
            if (known is not null && known.Written == written &&
                known.Contains.All(nested => ReferenceEquals(Find(nested.Reference, path, resolve), nested.Prefab))) return known.Prefab;

            List<(string, PreviewPrefab)> contains = [];
            var waits = false;
            var components = known?.Components ?? new ComponentReader(reference => resolve(reference, path));
            var data = PrefabDocument.Load(path).ToData(components, reference =>
            {
                if (Find(reference, path, resolve) is not { } nested)
                {
                    waits = true;
                    return null;
                }

                contains.Add((reference, nested));
                return nested.Data;
            });
            if (waits) return null;
            var prefab = new PreviewPrefab(data);
            _files[path] = new FilePrefab(written, prefab, contains, components);
            return prefab;
        }
        finally
        {
            _reading.Remove(path);
        }
    }

    private sealed record FilePrefab(DateTime Written, PreviewPrefab Prefab,
        List<(string Reference, PreviewPrefab Prefab)> Contains, ComponentReader Components);
}

/// <summary>A prefab that a document contains.</summary>
internal sealed class PreviewPrefab(PrefabData data)
{
    public PrefabData Data => data;

    /// <summary>What a cook bakes of the prefab into a level: its meshes, relative to the node.</summary>
    public IReadOnlyList<(Renderable Look, Matrix4x4 Transform)> Baked => field ??= Bake(data);

    private static List<(Renderable Look, Matrix4x4 Transform)> Bake(PrefabData prefab)
    {
        List<(Renderable, Matrix4x4)> baked = [];
        var scratch = new EcsWorld(EcsSide.Client);
        var entities = PrefabSpawner.Spawn(scratch, prefab, Vector3.Zero, Quaternion.Identity);
        foreach (var entity in entities)
        {
            if (!scratch.Store<Renderable>().TryGet(entity, out var look) || look.Mesh.IsEmpty) continue;
            baked.Add((look, Matrix4x4.CreateScale(scratch.Store<Scale>().Get(entity).Value) *
                             Matrix4x4.CreateFromQuaternion(scratch.Store<Rotation>().Get(entity).Value) *
                             Matrix4x4.CreateTranslation(scratch.Store<Position>().Get(entity).Value)));
        }

        return baked;
    }
}
