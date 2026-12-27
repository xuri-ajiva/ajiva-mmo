using System.Collections.Concurrent;
using Engine.Client.Renderer.Resources;
using Engine.Common.Core.Assets;
using Engine.Interception;

namespace Engine.Client.Renderer.Detail;

/// <summary>An asset on the GPU whose finer parts are blobs of their own.</summary>
public abstract class StreamedAsset(AssetEntry entry, u64 firstBytes, params DetailStep[] steps) : DetailItem(firstBytes, steps)
{
    public AssetEntry Entry { get; } = entry;

    /// <summary>
    /// How far it was off before steps arrived that <see cref="DetailWalk"/> hasn't told the shadow maps of; 0 if there are none.
    /// </summary>
    internal f32 ErrorBefore { get; set; }

    /// <summary>What becomes <see cref="ErrorBefore"/> when looking begins again.</summary>
    internal f32 ErrorUntilNow { get; set; }

    /// <summary>Nothing uses it any more, not even the cache.</summary>
    protected internal abstract bool IsGone { get; }

    /// <summary>A handle that keeps it from being released.</summary>
    protected internal abstract IDisposable Keep();

    /// <summary>Puts <paramref name="target"/> steps on the GPU, without showing them yet.</summary>
    /// <returns>Shows them. Called between two frames.</returns>
    protected internal abstract Task<Action> PrepareAsync(i32 target);
}

/// <summary>
/// Keeps those finer parts of meshes and textures on the GPU that <see cref="DetailPlan"/> chooses, within
/// <see cref="Budget"/>. Parts swap in between two frames. Whoever draws sets what each is looked at with
/// (<see cref="DetailItem.Sight"/>, see <see cref="DetailWalk"/>) and calls <see cref="Update"/>, several times a second.
/// Use from the render thread, except for <see cref="Add"/>.
/// </summary>
[ExcludeFromInterception]
public sealed class DetailStreamer(ResourceManager loader, u64? budget = null)
{
    /// <summary>So little that something near never waits long behind what was asked for before it.</summary>
    private const u64 MostLoading = 32 << 20;

    private readonly DetailPlan _plan = new();
    private readonly ConcurrentQueue<StreamedAsset> _added = new();
    private readonly List<StreamedAsset> _assets = [];
    private readonly List<DetailItem> _changed = [];
    private i32 _firstLoading;
    private bool _arrived, _arrivedBefore; // Since, and before, the last BeginLook.

    /// <summary>
    /// The most memory for meshes and textures of assets, in bytes. WebGPU doesn't say how much a GPU has.
    /// </summary>
    public u64 Budget { get; set; } = budget ?? (OperatingSystem.IsBrowser() ? 512u << 20 : 1u << 30);

    /// <summary>As of the last <see cref="Update"/>.</summary>
    public DetailState State { get; private set; }

    /// <summary>Whether something that shows is still to come. What doesn't fit isn't.</summary>
    public bool IsLoading => State.Waiting > 0 || _arrived || _arrivedBefore || !_added.IsEmpty;

    public IReadOnlyList<StreamedAsset> Assets => _assets;

    /// <summary>Any thread.</summary>
    internal void Add(StreamedAsset asset) => _added.Enqueue(asset);

    /// <summary>
    /// Lets finer parts wait for <paramref name="load"/>, which gets an asset's first blobs: all of a scene should show
    /// before some of it gets sharp. Any thread.
    /// </summary>
    internal async Task<T> FirstAsync<T>(Func<Task<T>> load)
    {
        Interlocked.Increment(ref _firstLoading);
        try
        {
            return await load();
        }
        finally
        {
            Interlocked.Decrement(ref _firstLoading);
        }
    }

    /// <summary>Takes note of what came and went, and forgets who looked at what.</summary>
    internal void BeginLook()
    {
        while (_added.TryDequeue(out var asset)) _assets.Add(asset);
        _assets.RemoveAll(static asset => asset.IsGone);
        foreach (var asset in _assets)
        {
            asset.Sight = 0;
            (asset.ErrorBefore, asset.ErrorUntilNow) = (asset.ErrorUntilNow, 0);
        }

        (_arrivedBefore, _arrived) = (_arrived, false);
    }

    /// <summary>Loads and drops what the plan says.</summary>
    public void Update()
    {
        _arrivedBefore = false;
        State = _plan.Decide(_assets, Budget, Volatile.Read(ref _firstLoading) > 0 ? 0 : MostLoading, _changed);
        foreach (var item in _changed)
        {
            var asset = (StreamedAsset)item;
            var (target, handle) = (asset.Target, asset.Keep());
            _ = Task.Run(() => ApplyAsync(asset, target, handle));
        }
    }

    private async Task ApplyAsync(StreamedAsset asset, i32 target, IDisposable handle)
    {
        try
        {
            var show = await asset.PrepareAsync(target);
            loader.AfterFrame(() =>
            {
                show();
                if (target > asset.Loaded && asset.ErrorUntilNow == 0) asset.ErrorUntilNow = asset.Steps[asset.Loaded].Error;
                asset.Complete();
                handle.Dispose();
                _arrived = true;
            });
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException) loader.Logger.LogWarning(e, "{Asset} stays as it is", asset.Entry.Name);
            loader.AfterFrame(() =>
            {
                asset.Fail();
                handle.Dispose();
            });
        }
    }
}
