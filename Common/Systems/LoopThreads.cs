using System.Diagnostics;
using Interception;

namespace Common.Systems;

/// <summary>Runs loops on the calling thread and on threads of its own, one per remaining core.</summary>
/// <remarks>
/// For ticks, instead of <see cref="Parallel"/>: that waits for thread pool threads, which may all be waiting for a
/// lock the tick holds, or be busy with network callbacks.
/// </remarks>
[ExcludeFromInterception]
public sealed class LoopThreads
{
    private readonly SemaphoreSlim _start = new(0);
    private readonly ManualResetEventSlim _helpersDone = new();
    private readonly List<Exception> _exceptions = [];
    private readonly i32 _helpers;
    private bool _started;
    private i32 _busy;

    private Action<i32> _body = null!;
    private i32 _count, _next, _activeHelpers;
    private Activity? _activity;
    private Instrumentation? _instrumentation;

    /// <param name="width">Most threads that work on one loop, the caller included.</param>
    public LoopThreads(i32 width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        _helpers = width - 1;
    }

    public static LoopThreads Shared { get; } = new(Environment.ProcessorCount);

    /// <summary>Most threads that work on one loop, the caller included.</summary>
    public i32 Width => _helpers + 1;

    /// <summary>
    /// Calls <paramref name="body"/> for 0 to <paramref name="count"/> - 1 in any order and returns when all are done.
    /// Traces in the body belong to the caller's. A loop that starts while another one runs, also from inside a body,
    /// stays on its calling thread.
    /// </summary>
    /// <exception cref="AggregateException">What the body threw. Items that had not started by then are skipped.</exception>
    public void For(i32 count, Action<i32> body)
    {
        if (count <= 0) return;
        if (count == 1 || _helpers == 0 || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            RunAlone(count, body);
            return;
        }

        try
        {
            (_body, _count, _next) = (body, count, 0);
            (_activity, _instrumentation) = (Activity.Current, Instrumentation.Instance);
            _activeHelpers = i32.Min(_helpers, count - 1);
            _helpersDone.Reset();
            StartThreads();
            _start.Release(_activeHelpers);

            RunItems();
            // Don't wait for helpers the system hasn't woken yet: there is nothing left for them to do.
            while (_start.Wait(0)) HelperDone();
            _helpersDone.Wait();
            if (_exceptions.Count > 0) throw new AggregateException(_exceptions);
        }
        finally
        {
            _exceptions.Clear();
            (_body, _activity, _instrumentation) = (null!, null, null);
            Volatile.Write(ref _busy, 0);
        }
    }

    private static void RunAlone(i32 count, Action<i32> body)
    {
        try
        {
            for (var i = 0; i < count; i++) body(i);
        }
        catch (Exception e)
        {
            throw new AggregateException(e);
        }
    }

    private void RunItems()
    {
        try
        {
            while (Interlocked.Increment(ref _next) - 1 is var item && item < _count) _body(item);
        }
        catch (Exception e)
        {
            lock (_exceptions) _exceptions.Add(e);
            // Not i32.MaxValue: the other threads still increment it.
            Volatile.Write(ref _next, _count);
        }
    }

    private void StartThreads()
    {
        if (_started) return;
        _started = true;
        for (var i = 0; i < _helpers; i++)
            new Thread(Help) { IsBackground = true, Name = $"Loop {i + 1}" }.Start();
    }

    private void Help()
    {
        while (true)
        {
            _start.Wait();
            (Activity.Current, Instrumentation.Instance) = (_activity, _instrumentation);
            RunItems();
            (Activity.Current, Instrumentation.Instance) = (null, null);
            HelperDone();
        }
    }

    private void HelperDone()
    {
        if (Interlocked.Decrement(ref _activeHelpers) == 0) _helpersDone.Set();
    }
}
