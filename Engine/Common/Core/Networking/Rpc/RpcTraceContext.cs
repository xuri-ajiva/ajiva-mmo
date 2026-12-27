using System.Diagnostics;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>
/// The W3C trace id and parent span id a traced call carries (<see cref="MessageFlags.TraceContext"/>), so the
/// receiver's spans join the caller's trace. Only calls made while the sending thread traces carry one.
/// </summary>
[ExcludeFromInterception]
public readonly record struct RpcTraceContext(ActivityTraceId TraceId, ActivitySpanId SpanId)
{
    public const i32 Size = 24;

    /// <summary>
    /// The current span, if this thread traces (<see cref="Instrumentation.Instance"/> is set) and the span is
    /// recorded. Other activities, for example from HTTP instrumentation, are never sent.
    /// </summary>
    public static RpcTraceContext? Current
        => Instrumentation.Instance is not null && Activity.Current is { Recorded: true } activity
            ? new RpcTraceContext(activity.TraceId, activity.SpanId)
            : null;

    private const string FanOutProperty = "ajiva.rpc.trace.connections";

    /// <summary>
    /// Lets calls made under <paramref name="span"/>, in it or any span below it and on any thread, carry the trace
    /// to at most <paramref name="connections"/> connections: the first ones they go to. Calls to the others are sent
    /// untraced. Keeps one traced tick of a server with many players from tracing every client.
    /// </summary>
    /// <param name="span">The scope's span, as <see cref="Instrumentation.TraceScope.Activity"/> gives it; nothing happens for <c>null</c>.</param>
    public static void LimitConnections(Activity? span, i32 connections)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(connections);
        span?.SetCustomProperty(FanOutProperty, new FanOut(connections));
    }

    /// <summary>
    /// <see cref="Current"/> for a call to <paramref name="connection"/>, or <c>null</c> if a span it runs under
    /// already passed its trace to as many other connections as <see cref="LimitConnections"/> allows.
    /// </summary>
    /// <param name="connection">Identifies the connection; compared by reference.</param>
    internal static RpcTraceContext? For(object connection)
    {
        if (Instrumentation.Instance is null || Activity.Current is not { Recorded: true } activity) return null;
        for (var span = activity; span is not null; span = span.Parent)
        {
            if (span.GetCustomProperty(FanOutProperty) is not FanOut fanOut) continue;
            if (!fanOut.Admit(connection)) return null;
            break;
        }

        return new RpcTraceContext(activity.TraceId, activity.SpanId);
    }

    [ExcludeFromInterception]
    private sealed class FanOut(i32 limit)
    {
        private readonly HashSet<object> _connections = new(ReferenceEqualityComparer.Instance);

        public bool Admit(object connection)
        {
            lock (_connections)
                return _connections.Contains(connection) || (_connections.Count < limit && _connections.Add(connection));
        }
    }

    public ActivityContext ToActivityContext() => new(TraceId, SpanId, ActivityTraceFlags.Recorded, isRemote: true);

    public void Write(Span<u8> destination)
    {
        TraceId.CopyTo(destination[..16]);
        SpanId.CopyTo(destination[16..Size]);
    }

    public static RpcTraceContext Read(ReadOnlySpan<u8> source)
        => new(ActivityTraceId.CreateFromBytes(source[..16]), ActivitySpanId.CreateFromBytes(source[16..Size]));
}
