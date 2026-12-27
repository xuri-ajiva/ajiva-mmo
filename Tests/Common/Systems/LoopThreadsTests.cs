using Engine.Common.Core.Systems;
using Xunit;

namespace Tests.Common.Systems;

public sealed class LoopThreadsTests
{
    private readonly LoopThreads _threads = new(4);

    [Fact]
    public void Every_item_runs_once()
    {
        for (var run = 0; run < 2000; run++)
        {
            var counts = new i32[run % 50];
            _threads.For(counts.Length, item => Interlocked.Increment(ref counts[item]));
            Assert.All(counts, count => Assert.Equal(1, count));
        }
    }

    /// <summary>Loops of all sizes, right after each other and with pauses in which the helpers go to sleep.</summary>
    [Fact]
    public void Every_item_runs_once_under_stress()
    {
        var threads = new LoopThreads(Environment.ProcessorCount);
        var random = new Random(5);
        var counts = new i32[5000];
        for (var run = 0; run < 20_000; run++)
        {
            var count = random.Next(4) == 0 ? random.Next(counts.Length) : random.Next(40);
            threads.For(count, item => counts[item]++); // not interlocked: an item belongs to one thread
            for (var item = 0; item < count; item++)
            {
                if (counts[item] != 1) Assert.Fail($"Item {item} of {count} ran {counts[item]} times in loop {run}");
                counts[item] = 0;
            }

            if (random.Next(3) == 0) Thread.SpinWait(random.Next(3000));
        }
    }

    [Fact]
    public void An_exception_reaches_the_caller_and_the_next_loop_runs()
    {
        for (var run = 0; run < 200; run++)
        {
            var error = Assert.Throws<AggregateException>(() =>
                _threads.For(100, item => { if (item == 30) throw new InvalidDataException(); }));
            Assert.IsType<InvalidDataException>(Assert.Single(error.InnerExceptions));
            var sum = 0;
            _threads.For(100, item => Interlocked.Add(ref sum, item));
            Assert.Equal(4950, sum);
        }
    }

    [Fact]
    public void Loops_inside_loops_and_from_several_threads_complete()
    {
        var count = 0;
        var token = TestContext.Current.CancellationToken;
        Thread[] callers = [.. Enumerable.Range(0, 3).Select(_ => new Thread(() =>
        {
            for (var run = 0; run < 100 && !token.IsCancellationRequested; run++)
                _threads.For(10, _ => _threads.For(10, _ => Interlocked.Increment(ref count)));
        }))];
        foreach (var caller in callers) caller.Start();
        foreach (var caller in callers) caller.Join();
        Assert.Equal(3 * 100 * 100, count);
    }

    /// <summary>A server tick holds the world lock while pool threads may be waiting for it.</summary>
    [Fact]
    public void A_loop_does_not_need_the_thread_pool()
    {
        using var release = new ManualResetEventSlim();
        var blocked = Enumerable.Range(0, 4 * Environment.ProcessorCount)
            .Select(_ => Task.Run(release.Wait, TestContext.Current.CancellationToken)).ToArray();
        var sum = 0;
        _threads.For(1000, item => Interlocked.Add(ref sum, item));
        Assert.Equal(499_500, sum);
        Assert.Contains(blocked, task => !task.IsCompleted);
        release.Set();
    }
}
