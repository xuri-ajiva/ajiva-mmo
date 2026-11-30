using System.Diagnostics;

namespace Common.Networking.Rpc;

/// <summary>
/// The W3C trace id and parent span id a traced call carries (<see cref="MessageFlags.TraceContext"/>), so the
/// receiver's spans join the caller's trace. Only calls made while the sending thread traces carry one.
/// </summary>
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

    public ActivityContext ToActivityContext() => new(TraceId, SpanId, ActivityTraceFlags.Recorded, isRemote: true);

    public void Write(Span<u8> destination)
    {
        TraceId.CopyTo(destination[..16]);
        SpanId.CopyTo(destination[16..Size]);
    }

    public static RpcTraceContext Read(ReadOnlySpan<u8> source)
        => new(ActivityTraceId.CreateFromBytes(source[..16]), ActivitySpanId.CreateFromBytes(source[16..Size]));
}
