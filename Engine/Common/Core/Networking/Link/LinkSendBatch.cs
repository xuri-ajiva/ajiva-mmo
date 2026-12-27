using System.Collections.Concurrent;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Link;

/// <summary>
/// Holds back the calls that a tick makes to a server's clients, and has background workers hand them to the transport
/// when it ends: one packet per client instead of one per call.
/// </summary>
/// <remarks>
/// Holding is a property of the thread. Calls from other threads, such as the answer to something that is dispatched
/// on arrival, go out at once. Everything but the calls themselves happens on the thread that runs the ticks.
/// </remarks>
[ExcludeFromInterception]
internal sealed class LinkSendBatch
{
    /// <summary>Connections a worker takes at a time.</summary>
    private const i32 Portion = 8;

    /// <summary>With fewer connections than this for each, more workers cost more than they save.</summary>
    private const i32 MinPerWorker = 48;

    [ThreadStatic] private static LinkSendBatch? _current;

    private readonly ConcurrentQueue<LinkConnection> _waiting = new();
    private readonly ManualResetEventSlim _done = new(true);
    private LinkConnection[] _connections = [];
    private Round? _round;

    /// <summary>The batch that holds this thread's calls. <see cref="Engine.Common.Core.Systems.LoopThreads"/> passes it on to its helpers.</summary>
    public static LinkSendBatch? Current
    {
        get => _current;
        set => _current = value;
    }

    /// <summary>A connection has calls that wait. Any thread of the tick.</summary>
    public void Add(LinkConnection connection) => _waiting.Enqueue(connection);

    /// <summary>
    /// Has up to <paramref name="workers"/> thread pool threads send what waits. The batch before must be with the
    /// transport by then: waits for that, but not for the network, so a client that reads slowly holds up nobody.
    /// </summary>
    public void Send(i32 workers)
    {
        WaitForWorkers();
        var count = 0;
        while (_waiting.TryDequeue(out var connection))
        {
            if (count == _connections.Length) Array.Resize(ref _connections, i32.Max(64, count * 2));
            _connections[count++] = connection;
        }

        if (count == 0) return;
        _done.Reset();
        var round = _round = new Round(_connections, count, _done);
        for (var i = i32.Clamp((count + MinPerWorker - 1) / MinPerWorker, 1, workers); i > 0; i--)
            ThreadPool.UnsafeQueueUserWorkItem(round, preferLocal: false);
    }

    /// <summary>
    /// Returns when the last batch is with the transport. Sends what no worker has begun with itself, so that a busy
    /// thread pool can't stop the ticks.
    /// </summary>
    public void WaitForWorkers()
    {
        if (_round is not { } round) return;
        ((IThreadPoolWorkItem)round).Execute();
        _done.Wait();
        _round = null;
        round.Forget(); // they may be closed by now
    }

    /// <summary>
    /// One batch on its way. A worker that starts after the others have done everything finds nothing left in its round
    /// and doesn't touch the connections, which belong to the next one by then.
    /// </summary>
    private sealed class Round : IThreadPoolWorkItem
    {
        private readonly LinkConnection[] _connections;
        private readonly i32 _count;
        private readonly ManualResetEventSlim _done;
        private i32 _next, _left;

        public Round(LinkConnection[] connections, i32 count, ManualResetEventSlim done) =>
            (_connections, _count, _left, _done) = (connections, count, count, done);

        public void Forget() => Array.Clear(_connections, 0, _count);

        void IThreadPoolWorkItem.Execute()
        {
            while (Interlocked.Add(ref _next, Portion) - Portion is var start && start < _count)
            {
                var end = i32.Min(start + Portion, _count);
                for (var i = start; i < end; i++) _connections[i].SendHeld();
                if (Interlocked.Add(ref _left, start - end) == 0) _done.Set();
            }
        }
    }
}
