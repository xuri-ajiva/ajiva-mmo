using System.IO.Pipelines;
using Interception;

namespace Common.Networking.Link;

/// <summary>
/// Runs what follows on a queued call until its bytes are with the transport: the pump of a <see cref="LinkStream"/>
/// and the writer of a <see cref="Mux.LinkMuxConnection"/>. Normally those are thread pool work, so the caller never
/// waits for the network. Between <see cref="Collect"/> and <see cref="RunCollected"/> they run on the calling thread.
/// </summary>
/// <remarks>Each hand-over to the pool costs about as much as a small send, and there are two of them per call on TCP.</remarks>
[ExcludeFromInterception]
internal sealed class LinkSendScheduler : PipeScheduler
{
    public static readonly LinkSendScheduler Instance = new();

    [ThreadStatic] private static Queue<(Action<object?> Action, object? State)>? _collected;
    [ThreadStatic] private static bool _collecting;

    private LinkSendScheduler()
    {
    }

    public override void Schedule(Action<object?> action, object? state)
    {
        if (_collecting) _collected!.Enqueue((action, state));
        else ThreadPool.Schedule(action, state);
    }

    /// <summary>From now on this thread keeps what it schedules. Call <see cref="RunCollected"/> afterwards.</summary>
    public static void Collect()
    {
        _collected ??= new Queue<(Action<object?>, object?)>();
        _collecting = true;
    }

    /// <summary>
    /// Runs what this thread kept, in order and including what that schedules in turn: all pumps of a connection hand
    /// over their data before its writer sends it in one go. Call it without holding locks.
    /// </summary>
    public static void RunCollected()
    {
        try
        {
            while (_collected!.TryDequeue(out var next)) next.Action(next.State);
        }
        finally
        {
            _collecting = false;
            while (_collected!.TryDequeue(out var left)) Instance.Schedule(left.Action, left.State);
        }
    }
}
