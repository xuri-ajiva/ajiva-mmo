using Engine.Client.WebGpu;
using Xunit;

namespace Tests.Client.WebGpu;

public sealed class GpuRetireQueueTests
{
    private sealed class Resource(List<string> log, string name, Action? onDispose = null) : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            log.Add(name);
            onDispose?.Invoke();
        }
    }

    [Fact]
    public void Retire_DoesNotDisposeUntilFlush()
    {
        var queue = new GpuRetireQueue(new ListLogger<GpuRetireQueue>());
        var resource = new Resource([], "a");

        queue.Retire(resource);

        Assert.Equal(0, resource.DisposeCount);
        Assert.Equal(1, queue.PendingCount);
    }

    [Fact]
    public void Flush_DisposesInRetireOrderExactlyOnce()
    {
        var queue = new GpuRetireQueue(new ListLogger<GpuRetireQueue>());
        List<string> log = [];
        Resource a = new(log, "a"), b = new(log, "b"), c = new(log, "c");
        queue.Retire(a);
        queue.Retire(b);
        queue.Retire(c);

        Assert.Equal(3, queue.Flush());
        Assert.Equal(0, queue.Flush());

        Assert.Equal(["a", "b", "c"], log);
        Assert.All([a, b, c], resource => Assert.Equal(1, resource.DisposeCount));
    }

    [Fact]
    public void Flush_LogsFailureAndKeepsDisposingTheRest()
    {
        var logger = new ListLogger<GpuRetireQueue>();
        var queue = new GpuRetireQueue(logger);
        List<string> log = [];
        var failure = new InvalidOperationException("boom");
        queue.Retire(new Resource(log, "a", () => throw failure));
        queue.Retire(new Resource(log, "b"));

        Assert.Equal(1, queue.Flush());

        Assert.Equal(["a", "b"], log);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(failure, entry.Exception);
    }

    [Fact]
    public void Flush_LeavesResourcesRetiredDuringFlushForTheNextFlush()
    {
        var queue = new GpuRetireQueue(new ListLogger<GpuRetireQueue>());
        List<string> log = [];
        var child = new Resource(log, "child");
        queue.Retire(new Resource(log, "owner", () => queue.Retire(child)));

        queue.Flush();
        Assert.Equal(["owner"], log);
        Assert.Equal(1, queue.PendingCount);

        queue.Flush();
        Assert.Equal(["owner", "child"], log);
    }

    [Fact]
    public void Dispose_FlushesChainedRetirementsToTheEnd()
    {
        var queue = new GpuRetireQueue(new ListLogger<GpuRetireQueue>());
        List<string> log = [];
        var grandchild = new Resource(log, "grandchild");
        var child = new Resource(log, "child", () => queue.Retire(grandchild));
        queue.Retire(new Resource(log, "owner", () => queue.Retire(child)));

        queue.Dispose();

        Assert.Equal(["owner", "child", "grandchild"], log);
        Assert.Equal(0, queue.PendingCount);
    }

    [Fact]
    public async Task Retire_FromManyThreads_LosesNothing()
    {
        var queue = new GpuRetireQueue(new ListLogger<GpuRetireQueue>());
        var disposed = 0;
        const int threads = 8, perThread = 1000;

        await Task.WhenAll(Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < perThread; i++)
                queue.Retire(new CountingResource(() => Interlocked.Increment(ref disposed)));
        }, TestContext.Current.CancellationToken)));

        Assert.Equal(threads * perThread, queue.Flush());
        Assert.Equal(threads * perThread, disposed);
    }

    private sealed class CountingResource(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
