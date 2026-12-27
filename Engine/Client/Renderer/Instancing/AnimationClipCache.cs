using Engine.Client.Renderer.Resources;
using Engine.Common.Core.Animation;
using Engine.Common.Core.Assets;
using Engine.Interception;

namespace Engine.Client.Renderer.Instancing;

/// <summary>
/// Async cache for <see cref="AnimationClipData"/> assets and their compiled bindings to specific skeletons, following
/// catalog revisions so hot-reloaded animations swap in between frames. Use from the render thread only.
/// </summary>
[ExcludeFromInterception]
public sealed class AnimationClipCache : IAssetRevisionListener, IDisposable
{
    private readonly ResourceManager _loader;
    private readonly AssetResources? _assets;
    private readonly Dictionary<AssetId, ClipSlot> _clips = [];
    private readonly Dictionary<(SkeletonData Skeleton, AnimationClipData Clip), CompiledClipBinding> _bindings = [];
    private readonly CancellationTokenSource _disposed = new();

    public AnimationClipCache(ResourceManager loader, Scene scene)
    {
        _loader = loader;
        _assets = scene.Assets;
        _assets?.Source.Follow(this);
    }

    public bool HasLoading
    {
        get
        {
            foreach (var slot in _clips.Values)
                if (slot.Loading) return true;
            return false;
        }
    }

    /// <summary>Returns the clip if loaded, otherwise starts an async load and returns null until it arrives.</summary>
    public AnimationClipData? Get(AssetId id)
    {
        if (id.IsEmpty) return null;
        if (_clips.TryGetValue(id, out var slot)) return slot.Clip;

        _clips[id] = slot = new ClipSlot();
        StartLoad(id, slot);
        return null;
    }

    public CompiledClipBinding GetBinding(SkeletonData skeleton, AnimationClipData clip)
    {
        var key = (skeleton, clip);
        if (!_bindings.TryGetValue(key, out var binding))
            _bindings[key] = binding = CompiledClipBinding.Bind(skeleton, clip);
        return binding;
    }

    public void OnRevision(u64 revision, IReadOnlySet<AssetId>? changed)
    {
        _loader.AfterFrame(() =>
        {
            if (_disposed.IsCancellationRequested) return;
            foreach (var (id, slot) in _clips)
            {
                if (changed is not null && !changed.Contains(id)) continue;
                if (slot.Loading) slot.Reload = true;
                else StartLoad(id, slot);
            }
        });
    }

    private void StartLoad(AssetId id, ClipSlot slot)
    {
        if (_assets is not { } assets) return;
        slot.Loading = true;
        _ = Task.Run(() => LoadAsync(assets, id, slot, _disposed.Token), CancellationToken.None);
    }

    private async Task LoadAsync(AssetResources assets, AssetId id, ClipSlot slot, CancellationToken token)
    {
        AnimationClipData? clip = null;
        try
        {
            var closure = await assets.Source.LoadAsync(id, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token);
            var entry = closure.Assets.FirstOrDefault(a => a.Id == id)
                        ?? throw new InvalidDataException($"Animation asset {id} not found in closure.");
            if (entry.Type != AssetType.SkeletalAnimation)
                throw new InvalidDataException($"Expected SkeletalAnimation for {id}, got {entry.Type}.");
            clip = await assets.AnimationClipAsync(entry, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            _loader.Logger.LogError(e, "Loading animation clip {Clip} failed", id);
        }

        _loader.AfterFrame(() =>
        {
            if (token.IsCancellationRequested || !_clips.TryGetValue(id, out var live) || !ReferenceEquals(live, slot))
                return;

            slot.Loading = false;
            if (clip is not null)
            {
                if (slot.Clip is { } previous)
                {
                    foreach (var key in _bindings.Keys.Where(k => ReferenceEquals(k.Clip, previous)).ToArray())
                        _bindings.Remove(key);
                }

                slot.Clip = clip;
            }

            if (!slot.Reload) return;
            slot.Reload = false;
            StartLoad(id, slot);
        });
    }

    public void Dispose()
    {
        _assets?.Source.Unfollow(this);
        _disposed.Cancel();
        _clips.Clear();
        _bindings.Clear();
    }

    private sealed class ClipSlot
    {
        public AnimationClipData? Clip;
        public bool Loading;
        public bool Reload;
    }
}
