using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Client.WebGpu;
using Common.Assets;
using MemoryPack;

namespace Client.Wgsl;

/// <summary>
/// Serves the compiled shaders, each replaced by the WGSL published for it on the asset server
/// (<see cref="ShaderAssets"/>) when the published text was generated from the same C# interface
/// (<see cref="IWgslShader.InterfaceHash"/>) and Dawn accepts it. Follows new revisions, so shader changes published
/// by the editor reach running clients without a rebuild. For game clients, which have neither shader sources nor
/// source maps; the editor compiles from source instead (<see cref="ShaderReloadManager"/>).
/// </summary>
public sealed class AssetShaderManager(
    CompiledShaderManager compiled,
    AssetClient assets,
    GpuContextHost gpu,
    ILogger<AssetShaderManager> logger) : IShaderManager, IHostedService
{
    /// <summary>What to do with one published shader; see <see cref="Decide"/>.</summary>
    internal enum Decision
    {
        /// <summary>The shader in use already has this text.</summary>
        Keep,

        /// <summary>The text is the compiled one: drop any published replacement.</summary>
        UseCompiled,

        /// <summary>Generated from different C#; the layout code of this build doesn't fit it.</summary>
        InterfaceMismatch,

        /// <summary>New text this build can use, once Dawn accepts it.</summary>
        Validate,
    }

    // Read by render threads; replaced shader by shader by the load loop. Keyed by shader class name.
    private readonly ConcurrentDictionary<string, IWgslShader> _published = [];

    // Only the newest announcement matters: a load always reads the whole set.
    private readonly Channel<(u64 Revision, i64 HeardAt)> _revisions = Channel.CreateBounded<(u64, i64)>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly CancellationTokenSource _stopping = new();
    private Task _run = Task.CompletedTask;

    public T GetCurrentShader<T>() where T : IWgslShader
    {
        var shader = compiled.GetCurrentShader<T>();
        return _published.TryGetValue(shader.GetType().Name, out var replacement) ? (T)replacement : shader;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        assets.RevisionPublished += OnRevisionPublished;
        assets.FollowRevisions(true);
        _revisions.Writer.TryWrite((0, Stopwatch.GetTimestamp()));
        _run = RunAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        assets.RevisionPublished -= OnRevisionPublished;
        await _stopping.CancelAsync();
        try
        {
            await _run;
        }
        catch (OperationCanceledException)
        {
        }

        _stopping.Dispose();
    }

    private void OnRevisionPublished(u64 revision, AssetId[] changed)
    {
        if (changed.Contains(ShaderAssets.Set)) _revisions.Writer.TryWrite((revision, Stopwatch.GetTimestamp()));
    }

    private async Task RunAsync(CancellationToken token)
    {
        await foreach (var (revision, heardAt) in _revisions.Reader.ReadAllAsync(token))
        {
            try
            {
                await LoadAsync(revision, heardAt, token);
            }
            catch (AssetLoadException e)
            {
                logger.LogInformation("No shaders from the asset server ({Reason}); using the compiled ones", e.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Loading the shaders of revision {Revision} failed; keeping the current ones", revision);
            }
        }
    }

    private async Task LoadAsync(u64 revision, i64 heardAt, CancellationToken token)
    {
        var closure = await assets.LoadAsync(ShaderAssets.Set, revision, AssetChannels.Render, token: token);
        var own = compiled.Shaders.ToDictionary(shader => shader.GetType().Name);
        var validator = new ShaderValidator(gpu.Context.Device);
        HashSet<string> named = [];
        foreach (var entry in closure.Assets.Where(entry => entry.Type == AssetType.Shader))
        {
            var data = Read(entry);
            named.Add(data.Name);
            if (!own.TryGetValue(data.Name, out var shader))
            {
                logger.LogWarning("Shader {Name} of revision {Revision} is unknown to this client", data.Name,
                    closure.Revision);
                continue;
            }

            switch (Decide(shader, _published.GetValueOrDefault(data.Name), data))
            {
                case Decision.Keep:
                    continue;
                case Decision.UseCompiled:
                    if (_published.TryRemove(data.Name, out _))
                        logger.LogInformation("Shader {Name} is back to the compiled one (revision {Revision})",
                            data.Name, closure.Revision);
                    continue;
                case Decision.InterfaceMismatch:
                    _published.TryRemove(data.Name, out _);
                    logger.LogWarning(
                        "Shader {Name} of revision {Revision} was generated from different C# (interface {Theirs:x16}, " +
                        "this client {Ours:x16}); keeping the compiled one until the client is rebuilt",
                        data.Name, closure.Revision, data.InterfaceHash, shader.InterfaceHash);
                    continue;
            }

            var candidate = shader.WithSource(data.Wgsl);
            var result = await validator.ValidateAsync(candidate, token);
            if (!result.IsValid)
            {
                logger.LogError("Shader {Name} of revision {Revision} doesn't compile; keeping the current one",
                    data.Name, closure.Revision);
                foreach (var line in result.Describe()) logger.LogError("{ShaderMessage:l}", line);
                continue;
            }

            _published[data.Name] = candidate;
            logger.LogInformation("Shader {Name} of revision {Revision} swapped in, {Elapsed:F0} ms after it was heard of",
                data.Name, closure.Revision, Stopwatch.GetElapsedTime(heardAt).TotalMilliseconds);
        }

        foreach (var name in _published.Keys.Where(name => !named.Contains(name)))
        {
            _published.TryRemove(name, out _);
            logger.LogInformation("Shader {Name} is no longer published; back to the compiled one", name);
        }

        logger.LogInformation("Shaders of revision {Revision}: {Published} published ones in use, the other {Compiled} compiled",
            closure.Revision, _published.Count, own.Count - _published.Count);
    }

    /// <param name="own">This build's shader of that name.</param>
    /// <param name="current">The published replacement in use, if any.</param>
    internal static Decision Decide(IWgslShader own, IWgslShader? current, ShaderData published) =>
        published.InterfaceHash != own.InterfaceHash ? Decision.InterfaceMismatch
        : published.Wgsl == own.ShaderSource ? Decision.UseCompiled
        : published.Wgsl == current?.ShaderSource ? Decision.Keep
        : Decision.Validate;

    private ShaderData Read(AssetEntry entry)
    {
        var blob = entry.Blobs.FirstOrDefault(blob => (blob.Channel & AssetChannels.Render) != 0);
        using var stream = assets.Blobs.OpenRead(blob.Hash)
                           ?? throw new AssetLoadException($"Blob {blob.Hash} of {entry.Name} is not in the cache.");
        var bytes = new u8[blob.Size];
        stream.ReadExactly(bytes);
        return MemoryPackSerializer.Deserialize<ShaderData>(bytes)
               ?? throw new InvalidDataException($"{entry.Name} holds no shader.");
    }
}
