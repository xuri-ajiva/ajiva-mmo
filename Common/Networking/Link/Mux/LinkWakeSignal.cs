using System.Threading.Tasks.Sources;
using Interception;

namespace Common.Networking.Link.Mux;

/// <summary>
/// Wakes the one task that waits for it, by way of <see cref="LinkSendScheduler"/>. Set while nobody waits, it lets the
/// next wait through; setting it twice is the same as once.
/// </summary>
[ExcludeFromInterception]
internal sealed class LinkWakeSignal : IValueTaskSource
{
    private static readonly Action<object?> Complete = static signal => ((LinkWakeSignal)signal!)._source.SetResult(true);

    private readonly Lock _lock = new();
    private ManualResetValueTaskSourceCore<bool> _source;
    private bool _set, _waiting;

    public void Set()
    {
        lock (_lock)
        {
            if (!_waiting)
            {
                _set = true;
                return;
            }

            _waiting = false;
        }

        LinkSendScheduler.Instance.Schedule(Complete, this);
    }

    public ValueTask WaitAsync()
    {
        lock (_lock)
        {
            if (_set)
            {
                _set = false;
                return default;
            }

            _source.Reset();
            _waiting = true;
            return new ValueTask(this, _source.Version);
        }
    }

    void IValueTaskSource.GetResult(short token) => _source.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _source.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags) => _source.OnCompleted(continuation, state, token, flags);
}
