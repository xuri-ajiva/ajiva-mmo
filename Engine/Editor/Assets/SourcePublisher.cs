using System.Diagnostics;
using System.Threading.Channels;
using Engine.Common.Core.Assets;
using Microsoft.Extensions.Configuration;
using Engine.Server.Core.Assets.Cooking;

namespace Engine.Editor.Assets;

/// <summary>How a <see cref="SourcePublisher"/> run ended.</summary>
/// <param name="Revision">The new revision; 0 if nothing was published.</param>
/// <param name="Elapsed">From the request, or the last file change, to the server's answer.</param>
/// <param name="Error">Why it failed, or null.</param>
internal sealed record SourcePublishResult(string Cooked, i32 Changed, u64 Revision, TimeSpan Elapsed, string? Error);

/// <summary>
/// Cooks source files in this process and publishes them over the editor's asset connection: on request, and after
/// every change to them while <see cref="Watch"/>ing. One run at a time; requests during a run become one run after it.
/// </summary>
internal sealed class SourcePublisher(
    AssetClient assets, SessionPublisher publisher, IConfiguration configuration, ILogger<SourcePublisher> logger)
    : IHostedService
{
    private const string Section = nameof(SourcePublisher);

    /// <summary>Tools save in several steps and several files at once; a run starts when nothing changed for this long.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(200);

    private sealed record Request(SourceCookInput Input, i64 Since, bool FromWatch);

    private readonly Channel<Request> _requests = Channel.CreateUnbounded<Request>(
        new UnboundedChannelOptions { SingleReader = true });

    private readonly CancellationTokenSource _stopping = new();
    private FileSystemWatcher? _watcher;
    private Task _run = Task.CompletedTask;
    private volatile bool _busy;
    private volatile SourcePublishResult? _last;

    // What the last publish of this process contained, so a save that changes nothing makes no revision.
    private Dictionary<AssetId, AssetEntry> _published = [];

    /// <summary>
    /// What to publish unless the user names something else, from the <c>SourcePublisher</c> configuration section.
    /// Its <c>Watch</c> starts watching it with the editor.
    /// </summary>
    public SourceCookInput ConfiguredInput { get; } =
        configuration.GetSection(Section).Get<SourceCookInput>() ?? new SourceCookInput("");

    public bool CanPublish => publisher.CanPublish;
    public bool IsBusy => _busy;
    public SourcePublishResult? Last => _last;
    public bool IsWatching => _watcher is not null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _run = RunAsync(_stopping.Token);
        if (configuration.GetValue<bool>($"{Section}:Watch")) Watch(ConfiguredInput);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        StopWatching();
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

    public void Publish(SourceCookInput input) =>
        _requests.Writer.TryWrite(new Request(input, Stopwatch.GetTimestamp(), FromWatch: false));

    /// <summary>Publishes <paramref name="input"/> after every change under its source folder, until <see cref="StopWatching"/>.</summary>
    /// <exception cref="ArgumentException">The source folder doesn't exist.</exception>
    public void Watch(SourceCookInput input)
    {
        StopWatching();
        var watcher = new FileSystemWatcher(SourceCook.SourceFolder(input))
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
        };
        watcher.Changed += OnChanged;
        watcher.Created += OnChanged;
        watcher.Renamed += OnChanged;
        watcher.Error += (_, e) => logger.LogError(e.GetException(), "Watching {Folder} failed", watcher.Path);
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
        logger.LogInformation("Publishing {Path} whenever something in {Folder} changes", input.Path, watcher.Path);

        void OnChanged(object sender, FileSystemEventArgs e) =>
            _requests.Writer.TryWrite(new Request(input, Stopwatch.GetTimestamp(), FromWatch: true));
    }

    public void StopWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (await _requests.Reader.WaitToReadAsync(token))
        {
            _busy = true;
            foreach (var request in await SettleAsync(token)) await PublishAsync(request, token);
            _busy = false;
        }
    }

    /// <summary>The waiting requests once no more file changes follow: the newest of each input, requested ones first.</summary>
    private async Task<IEnumerable<Request>> SettleAsync(CancellationToken token)
    {
        Dictionary<SourceCookInput, Request> newest = [];
        while (true)
        {
            var settle = false;
            while (_requests.Reader.TryRead(out var request))
            {
                settle |= request.FromWatch;
                // A requested run is done even if nothing changed, so a change after it doesn't turn it into a watched one.
                var requested = newest.TryGetValue(request.Input, out var earlier) && !earlier.FromWatch;
                newest[request.Input] = request with { FromWatch = request.FromWatch && !requested };
            }

            if (!settle) return newest.Values.OrderBy(request => request.FromWatch);
            await Task.Delay(SettleTime, token);
        }
    }

    private async Task PublishAsync(Request request, CancellationToken token)
    {
        try
        {
            if (!CanPublish) throw new AssetPublishException("There is no connection to the asset server to publish over.");

            var listing = await assets.ListAsync(AssetType.None, token: token);
            var known = listing.Assets.ToDictionary(asset => asset.Id, asset => asset.Type);
            var session = new CookSession(new MemoryBlobStore());
            var cooked = await Task.Run(() => SourceCook.Cook(session, request.Input, known,
                SourceCook.PublishedFrom(assets, token), logger), token);
            var changed = session.Entries.Count(entry =>
                !_published.TryGetValue(entry.Id, out var before) || !entry.HasSameContent(before));
            if (request.FromWatch && changed == 0) return;

            var revision = await publisher.PublishAsync(session, token);
            foreach (var entry in session.Entries) _published[entry.Id] = entry;
            var elapsed = Stopwatch.GetElapsedTime(request.Since);
            _last = new SourcePublishResult(cooked, changed, revision, elapsed, null);
            logger.LogInformation(
                "Published {Cooked} as revision {Revision}: {Changed} of {Assets} assets differ from the last publish here, {Elapsed:F0} ms",
                cooked, revision, changed, session.Entries.Count, elapsed.TotalMilliseconds);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            if (e is InvalidDataException or AssetPublishException or IOException)
                logger.LogError("{Path} was not published: {Reason}", request.Input.Path, e.Message);
            else
                logger.LogError(e, "Publishing {Path} failed", request.Input.Path);
            _last = new SourcePublishResult(request.Input.Path, 0, 0, Stopwatch.GetElapsedTime(request.Since), e.Message);
        }
    }
}
