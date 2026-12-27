using System.Collections.Concurrent;
using System.Numerics;
using Engine.Common.Core.Assets;
using Engine.Interception;

namespace Engine.Client.Core.Game;

/// <summary>
/// The collision of the level a client is in, with the levels it streams near the camera. Everything loads in the
/// background and follows the catalog; <see cref="Update"/> hands out a new set when some of it has come or gone.
/// </summary>
/// <remarks>All but <see cref="OnRevision"/> belong to one thread.</remarks>
[ExcludeFromInterception]
public sealed class ClientLevelColliders : IStreamedLevelHost, IAssetRevisionListener, IDisposable
{
    /// <summary>A level that is wanted, from its first load until it is no longer.</summary>
    /// <param name="level">Null for the one the client is in.</param>
    private sealed class Part(StreamedLevel? level)
    {
        public StreamedLevel? Level => level;
        public LevelColliderSet? Colliders { get; set; }
        public CancellationTokenSource Load { get; set; } = new();
    }

    private readonly IAssetSource _assets;
    private readonly ILogger _logger;
    private readonly LevelStreaming _streaming;
    private readonly Dictionary<StreamedLevel, Part> _streamed = [];
    private readonly ConcurrentQueue<(Part Part, CancellationTokenSource Load, LevelColliderSet Colliders)> _loaded = new();
    private readonly ConcurrentQueue<IReadOnlySet<AssetId>?> _revisions = new();
    private Part? _root;
    private WorldRoot _rootId;
    private bool _changed;

    public ClientLevelColliders(IAssetSource assets, ILogger logger)
    {
        _assets = assets;
        _logger = logger;
        _streaming = new LevelStreaming(this);
        assets.Follow(this);
    }

    /// <summary>The level the client is in; null for none.</summary>
    public string? LevelName { get; private set; }

    /// <summary>Goes to another level. What there is of the one before stays until the new one has loaded.</summary>
    public void SetLevel(string? name, u64 worldSeed = 0)
    {
        if (name == LevelName && worldSeed == _rootId.Seed) return;
        LevelName = name;
        _streaming.SetOuter([]);
        _root?.Load.Cancel();
        _root = null;
        _rootId = name is null ? default : WorldRoot.Of(name, worldSeed);
        if (name is null) return;
        Start(_root = new Part(null));
    }

    /// <param name="reach">Streamed levels are loaded at least this near, so that bodies simulated there have a ground.</param>
    /// <returns>Null if nothing changed since the last call.</returns>
    public LevelColliderSet? Update(Vector3 camera, f32 reach)
    {
        while (_revisions.TryDequeue(out var changed))
        {
            if (_root is { } root && IsAffected(root, changed)) Start(root);
            foreach (var part in _streamed.Values)
                if (IsAffected(part, changed)) Start(part);
        }

        while (_loaded.TryDequeue(out var loaded))
        {
            if (loaded.Load.IsCancellationRequested) continue;
            loaded.Part.Colliders = loaded.Colliders;
            if (loaded.Part.Level is { } level) _streaming.SetInner(level, loaded.Colliders.Streamed);
            else _streaming.SetOuter(loaded.Colliders.Streamed);
            _changed = true;
        }

        _streaming.Update(camera, reach);
        if (!_changed || _root?.Colliders is not { } outer) return null;
        _changed = false;
        return LevelColliderSet.Combine([outer, .. _streamed.Values.Select(part => part.Colliders).OfType<LevelColliderSet>()]);
    }

    public void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed) => _revisions.Enqueue(changed);

    void IStreamedLevelHost.Load(StreamedLevel level) => Start(_streamed[level] = new Part(level));

    void IStreamedLevelHost.Unload(StreamedLevel level)
    {
        if (!_streamed.Remove(level, out var part)) return;
        part.Load.Cancel();
        _changed |= part.Colliders is not null;
    }

    public void Dispose()
    {
        _assets.Unfollow(this);
        _root?.Load.Cancel();
        foreach (var part in _streamed.Values) part.Load.Cancel();
    }

    private bool IsAffected(Part part, IReadOnlySet<AssetId>? changed) =>
        changed is null || changed.Contains(part.Level?.Level ?? _rootId.Level) || part.Colliders?.ClosureAssets.Overlaps(changed) == true;

    private void Start(Part part)
    {
        part.Load.Cancel();
        var load = part.Load = new CancellationTokenSource();
        var (root, name) = (_rootId, part.Level?.Name ?? LevelName);
        _ = Task.Run(async () =>
        {
            try
            {
                var colliders = await LevelColliders.LoadOneAsync(_assets, root, part.Level, token: load.Token);
                foreach (var generated in colliders.Generated) _logger.LogInformation("Collision is generated of {Generated}", generated);
                _loaded.Enqueue((part, load, colliders));
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Level {Level} has no collision here: it could not be loaded", name);
            }
        }, CancellationToken.None);
    }
}
