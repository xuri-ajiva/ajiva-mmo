using System.Diagnostics;
using Engine.Common.Core.Assets;

namespace Engine.Server.Core.Assets.Cooking;

/// <summary>How a publish of the shaders ended.</summary>
/// <param name="Revision">The new revision; 0 if it failed.</param>
/// <param name="Elapsed">From the timestamp given to <see cref="ShaderPublisher.Publish"/> to the server's answer.</param>
/// <param name="Error">Why it failed, or <c>null</c>.</param>
public sealed record ShaderPublishResult(u64 Revision, TimeSpan Elapsed, string? Error);

/// <summary>
/// Cooks shaders and publishes them (<see cref="SessionPublisher"/>), one publish at a time. Shaders given while one is
/// running wait for it, and only the newest set is sent then. Thread-safe.
/// </summary>
public sealed class ShaderPublisher(SessionPublisher publisher, ILogger<ShaderPublisher> logger)
{
    private readonly Lock _lock = new();
    private (IReadOnlyList<ShaderData> Shaders, i64 Since)? _waiting;
    private bool _running;
    private Task _run = Task.CompletedTask;
    private volatile ShaderPublishResult? _last;

    public bool CanPublish => publisher.CanPublish;
    public bool IsPublishing => !_run.IsCompleted;
    public ShaderPublishResult? Last => _last;

    /// <param name="shaders">Every shader of the build; see <see cref="ShaderCooker"/>.</param>
    /// <param name="since">
    /// The <see cref="Stopwatch"/> timestamp the result's time counts from, for example of the edit. Merged publishes
    /// count from the earliest.
    /// </param>
    /// <returns>Completes when nothing is left to publish. Failures are in <see cref="Last"/>, not thrown.</returns>
    public Task Publish(IReadOnlyList<ShaderData> shaders, i64 since)
    {
        lock (_lock)
        {
            _waiting = (shaders, Math.Min(_waiting?.Since ?? since, since));
            if (_running) return _run;
            _running = true;
            return _run = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            IReadOnlyList<ShaderData> shaders;
            i64 since;
            lock (_lock)
            {
                if (_waiting is not { } next)
                {
                    _running = false;
                    return;
                }

                (shaders, since) = next;
                _waiting = null;
            }

            try
            {
                var revision = await PublishAsync(shaders);
                var elapsed = Stopwatch.GetElapsedTime(since);
                _last = new ShaderPublishResult(revision, elapsed, null);
                logger.LogInformation("Published {Count} shaders as revision {Revision} in {Elapsed:F0} ms", shaders.Count,
                    revision, elapsed.TotalMilliseconds);
            }
            catch (AssetPublishException e)
            {
                logger.LogWarning("The shaders were not published: {Reason}", e.Message);
                _last = new ShaderPublishResult(0, Stopwatch.GetElapsedTime(since), e.Message);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Publishing the shaders failed");
                _last = new ShaderPublishResult(0, Stopwatch.GetElapsedTime(since), e.Message);
            }
        }
    }

    private Task<u64> PublishAsync(IReadOnlyList<ShaderData> shaders)
    {
        var session = new CookSession(new MemoryBlobStore());
        ShaderCooker.Cook(session, shaders);
        return publisher.PublishAsync(session);
    }
}
