using System.Diagnostics;
using Engine.Common.Core.Networking.Link;
using Engine.Interception;

namespace Engine.Common.Core.Systems;

/// <summary>Runs loops on the calling thread and on threads of its own, one per remaining core.</summary>
/// <remarks>
/// For ticks, instead of <see cref="Parallel"/>: that waits for thread pool threads, which may all be waiting for a
/// lock the tick holds, or be busy with network callbacks.
/// </remarks>
[ExcludeFromInterception]
public sealed class LoopThreads
{
    /// <summary>
    /// Most items a thread takes at a time. With few, the threads get in each other's way over the count; a loop always
    /// has at least four portions per thread, so that none waits long for the slowest.
    /// </summary>
    private const i32 MaxPortion = 64;

    private readonly Helper[] _helpers;
    private readonly ManualResetEventSlim _helpersDone = new();
    private readonly List<Exception> _exceptions = [];
    private bool _started;
    private i32 _busy;

    private Action<i32> _body = null!;
    private i32 _count, _next, _portion, _activeHelpers;
    private Activity? _activity;
    private Instrumentation? _instrumentation;
    private LinkSendBatch? _sendBatch;

    /// <param name="width">Most threads that work on one loop, the caller included.</param>
    public LoopThreads(i32 width)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        _helpers = new Helper[width - 1];
        for (var i = 0; i < _helpers.Length; i++) _helpers[i] = new Helper();
    }

    public static LoopThreads Shared { get; } = new(Environment.ProcessorCount);

    /// <summary>Most threads that work on one loop, the caller included.</summary>
    public i32 Width => _helpers.Length + 1;

    /// <summary>
    /// Calls <paramref name="body"/> for 0 to <paramref name="count"/> - 1 in any order and returns when all are done.
    /// Traces in the body belong to the caller's, and its calls wait like the caller's do
    /// (<see cref="LinkServer.BeginSendBatch"/>). A loop that starts while another one runs, also from inside a body,
    /// stays on its calling thread.
    /// </summary>
    /// <exception cref="AggregateException">What the body threw. Items that had not started by then are skipped.</exception>
    public void For(i32 count, Action<i32> body)
    {
        if (count <= 0) return;
        if (count == 1 || _helpers.Length == 0 || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            RunAlone(count, body);
            return;
        }

        try
        {
            (_body, _count, _next) = (body, count, 0);
            (_activity, _instrumentation) = (Activity.Current, Instrumentation.Instance);
            var helpers = _helpers.AsSpan(0, i32.Min(_helpers.Length, count - 1));
            _sendBatch = LinkSendBatch.Current;
            _activeHelpers = helpers.Length;
            _portion = i32.Clamp(count / ((helpers.Length + 1) * 4), 1, MaxPortion);
            _helpersDone.Reset();
            StartThreads();
            foreach (var helper in helpers) helper.Call();

            RunItems();
            // Don't wait for helpers the system hasn't woken yet: there is nothing left for them to do.
            foreach (var helper in helpers)
                if (helper.TakeBack()) HelperDone();
            _helpersDone.Wait();
            if (_exceptions.Count > 0) throw new AggregateException(_exceptions);
        }
        finally
        {
            _exceptions.Clear();
            (_body, _activity, _instrumentation, _sendBatch) = (null!, null, null, null);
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
            while (Interlocked.Add(ref _next, _portion) - _portion is var start && start < _count)
            {
                var end = i32.Min(start + _portion, _count);
                for (var item = start; item < end; item++) _body(item);
            }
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
        for (var i = 0; i < _helpers.Length; i++)
        {
            var helper = _helpers[i];
            new Thread(() => Help(helper)) { IsBackground = true, Name = $"Loop {i + 1}" }.Start();
        }
    }

    private void Help(Helper helper)
    {
        while (true)
        {
            helper.WaitForCall();
            (Activity.Current, Instrumentation.Instance, LinkSendBatch.Current) = (_activity, _instrumentation, _sendBatch);
            RunItems();
            (Activity.Current, Instrumentation.Instance, LinkSendBatch.Current) = (null, null, null);
            helper.Finish();
            HelperDone();
        }
    }

    private void HelperDone()
    {
        if (Interlocked.Decrement(ref _activeHelpers) == 0) _helpersDone.Set();
    }

    /// <summary>
    /// Wakes one helper thread. Each has its own signal: threads that wake up from a shared one queue for its lock, and
    /// the loop waits for them.
    /// </summary>
    private sealed class Helper
    {
        /// <summary>A tick has several loops in a row, and going to sleep between them takes longer than this.</summary>
        private static readonly i64 AwakeFor = Stopwatch.Frequency / 50_000; // 20 µs

        private const i32 Awake = 0, Asleep = 1, Called = 2, Running = 3;

        private readonly AutoResetEvent _wake = new(false);
        private i32 _state;

        /// <summary>For the loop's caller, while the helper is neither called nor running.</summary>
        public void Call()
        {
            if (Interlocked.Exchange(ref _state, Called) == Asleep) _wake.Set();
        }

        /// <summary>True if the helper has not heard the call yet, and now won't.</summary>
        public bool TakeBack() => Interlocked.CompareExchange(ref _state, Awake, Called) == Called;

        /// <summary>For the helper's own thread. <see cref="Finish"/> goes with it.</summary>
        public void WaitForCall()
        {
            while (true)
            {
                var since = Stopwatch.GetTimestamp();
                do
                {
                    if (Volatile.Read(ref _state) == Called &&
                        Interlocked.CompareExchange(ref _state, Running, Called) == Called) return;
                    Thread.SpinWait(10);
                } while (Stopwatch.GetTimestamp() - since < AwakeFor);

                if (Interlocked.CompareExchange(ref _state, Asleep, Awake) == Awake) _wake.WaitOne();
            }
        }

        public void Finish() => Volatile.Write(ref _state, Awake);
    }
}
