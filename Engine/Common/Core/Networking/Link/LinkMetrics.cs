using System.Diagnostics;
using System.Diagnostics.Metrics;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Link;

public enum LinkDirection
{
    Receive,
    Transmit,
}

/// <summary>
/// The <c>Ajiva.Link</c> meter: connections, handshakes, calls, bytes, dispatch time and queued sends of every Link
/// connection in the process. Calls and bytes are counted per channel (<see cref="LinkChannelCounters"/>) and only
/// summed here when the meter is collected, so a call costs one increment whether anyone listens or not.
/// </summary>
[ExcludeFromInterception]
public sealed class LinkMetrics
{
    public const string MeterName = "Ajiva.Link";

    /// <summary>One received call in this many is timed per channel.</summary>
    public const u32 DispatchSampleInterval = 64;

    private readonly Lock _lock = new();
    private readonly HashSet<LinkConnection> _connections = [];
    private readonly Dictionary<LinkChannelKey, LinkTraffic> _closedTraffic = [];
    private readonly Histogram<f64> _handshakeDuration;
    private readonly Counter<i64> _handshakeRejected;
    private readonly Histogram<f64> _dispatchDuration;

    public LinkMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        meter.CreateObservableUpDownCounter("link.connections", ObserveConnections, "{connection}",
            "Open Link connections that completed the handshake.");
        _handshakeDuration = meter.CreateHistogram<f64>("link.handshake.duration", "s",
            "Time from transport connected to systems negotiated.");
        _handshakeRejected = meter.CreateCounter<i64>("link.handshake.rejected", "{handshake}",
            "Handshakes that were refused or failed.");
        meter.CreateObservableCounter("link.calls", ObserveCalls, "{call}", "RPC calls sent and received.");
        meter.CreateObservableCounter("link.bytes", ObserveBytes, "By",
            "RPC bytes sent and received, message header included.");
        _dispatchDuration = meter.CreateHistogram<f64>("link.dispatch.duration", "s",
            $"Handler time of one in {DispatchSampleInterval} received calls per channel.");
        meter.CreateObservableGauge("link.send.buffered", ObserveSendBuffered, "By",
            "Outbound bytes queued on all connections that the transports have not taken yet, per send budget: " +
            "'shared', or the name of a system with its own budget. The sum over budgets is everything queued.");
        meter.CreateObservableGauge("link.send.congested", ObserveSendCongested, "{connection}",
            "Connections per send budget that are congested: the shared budget above " +
            "LinkConnection.SendCongestionThreshold, a system's own budget more than half full.");
    }

    internal void HandshakeCompleted(LinkConnection connection, i64 startedTimestamp)
    {
        _handshakeDuration.Record(Stopwatch.GetElapsedTime(startedTimestamp).TotalSeconds,
            new KeyValuePair<string, object?>("side", Side(connection)),
            new KeyValuePair<string, object?>("transport", connection.Transport));

        lock (_lock)
        {
            // A connection that closed during the handshake already passed ConnectionClosed.
            if (!connection.IsClosed)
                _connections.Add(connection);
        }
    }

    internal void HandshakeFailed(LinkConnection connection, Exception exception)
        => _handshakeRejected.Add(1,
            new KeyValuePair<string, object?>("side", Side(connection)),
            new KeyValuePair<string, object?>("transport", connection.Transport),
            new KeyValuePair<string, object?>("reason", exception switch
            {
                LinkAccessDeniedException => "access_denied",
                TimeoutException => "timeout",
                RpcProtocolException => "protocol",
                _ => "transport",
            }));

    /// <summary>Keeps the connection's final counts and stops observing it. Call once its channels are done.</summary>
    internal void ConnectionClosed(LinkConnection connection)
    {
        lock (_lock)
        {
            if (!_connections.Remove(connection)) return;
            foreach (var counters in connection.ChannelCounters)
                counters.AddTo(TrafficFor(_closedTraffic, counters.Key));
        }
    }

    /// <summary>A timestamp to pass to <see cref="DispatchTimed"/> if this call is sampled, otherwise 0.</summary>
    internal i64 StartDispatchTiming(LinkChannelCounters counters)
        => _dispatchDuration.Enabled && counters.NextCallIsSampled() ? Stopwatch.GetTimestamp() : 0;

    internal void DispatchTimed(IRpcSystemDescriptor descriptor, i64 startedTimestamp)
        => _dispatchDuration.Record(Stopwatch.GetElapsedTime(startedTimestamp).TotalSeconds,
            new KeyValuePair<string, object?>("system", descriptor.Name));

    private static string Side(LinkConnection connection) => connection.IsClient ? "client" : "server";

    private static string Direction(LinkDirection direction)
        => direction == LinkDirection.Receive ? "receive" : "transmit";

    private static LinkTraffic TrafficFor(Dictionary<LinkChannelKey, LinkTraffic> traffic, LinkChannelKey key)
    {
        if (!traffic.TryGetValue(key, out var totals))
            traffic[key] = totals = new LinkTraffic(key.Descriptor.MethodNames.Count);
        return totals;
    }

    /// <summary>Closed connections plus the current counts of open ones, per system and direction.</summary>
    private Dictionary<LinkChannelKey, LinkTraffic> TrafficSnapshot()
    {
        lock (_lock)
        {
            var snapshot = new Dictionary<LinkChannelKey, LinkTraffic>(_closedTraffic.Count);
            foreach (var (key, closed) in _closedTraffic)
                closed.AddTo(TrafficFor(snapshot, key));
            foreach (var connection in _connections)
            foreach (var counters in connection.ChannelCounters)
                counters.AddTo(TrafficFor(snapshot, counters.Key));
            return snapshot;
        }
    }

    private IEnumerable<Measurement<i64>> ObserveCalls()
    {
        foreach (var (key, traffic) in TrafficSnapshot())
        {
            for (var i = 0; i < traffic.Calls.Length; i++)
            {
                if (traffic.Calls[i] == 0) continue;
                yield return new Measurement<i64>(traffic.Calls[i],
                    new KeyValuePair<string, object?>("system", key.Descriptor.Name),
                    new KeyValuePair<string, object?>("method", key.Descriptor.MethodNames[i]),
                    new KeyValuePair<string, object?>("direction", Direction(key.Direction)));
            }
        }
    }

    private IEnumerable<Measurement<i64>> ObserveBytes()
    {
        foreach (var (key, traffic) in TrafficSnapshot())
            yield return new Measurement<i64>(traffic.Bytes,
                new KeyValuePair<string, object?>("system", key.Descriptor.Name),
                new KeyValuePair<string, object?>("direction", Direction(key.Direction)));
    }

    private IEnumerable<Measurement<i64>> ObserveConnections()
    {
        Dictionary<(string Side, string Transport, string? Role), i64> counts = [];
        lock (_lock)
        {
            foreach (var connection in _connections)
            {
                var key = (Side(connection), connection.Transport, connection.PeerAccess?.Roles.ToString());
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        foreach (var ((side, transport, role), count) in counts)
        {
            yield return role is null
                ? new Measurement<i64>(count,
                    new KeyValuePair<string, object?>("side", side),
                    new KeyValuePair<string, object?>("transport", transport))
                : new Measurement<i64>(count,
                    new KeyValuePair<string, object?>("side", side),
                    new KeyValuePair<string, object?>("transport", transport),
                    new KeyValuePair<string, object?>("role", role));
        }
    }

    private const string SharedBudget = "shared";

    /// <summary>A system's own budget counts as congested above this fraction of its limit, close to SendBufferFull.</summary>
    private const f64 SystemCongestionFraction = 0.5;

    private IEnumerable<Measurement<i64>> ObserveSendBuffered()
        => SendBudgetSnapshot().Select(budget => new Measurement<i64>(budget.Value.Buffered,
            new KeyValuePair<string, object?>("budget", budget.Key)));

    private IEnumerable<Measurement<i64>> ObserveSendCongested()
        => SendBudgetSnapshot().Select(budget => new Measurement<i64>(budget.Value.Congested,
            new KeyValuePair<string, object?>("budget", budget.Key)));

    /// <summary>Queued bytes and congested connections per budget, summed over open connections.</summary>
    private Dictionary<string, (i64 Buffered, i64 Congested)> SendBudgetSnapshot()
    {
        var budgets = new Dictionary<string, (i64 Buffered, i64 Congested)> { [SharedBudget] = default };
        lock (_lock)
        {
            foreach (var connection in _connections)
            {
                var shared = connection.SharedSendBuffer.Buffered;
                Add(SharedBudget, shared, shared > LinkConnection.SendCongestionThreshold);

                foreach (var (descriptor, buffer) in connection.SystemSendBuffers)
                {
                    var buffered = buffer.Buffered;
                    Add(descriptor.Name, buffered, buffered > buffer.Limit * SystemCongestionFraction);
                }
            }
        }

        return budgets;

        void Add(string budget, i64 buffered, bool congested)
        {
            var (total, count) = budgets.GetValueOrDefault(budget);
            budgets[budget] = (total + buffered, count + (congested ? 1 : 0));
        }
    }
}

internal readonly record struct LinkChannelKey(IRpcSystemDescriptor Descriptor, LinkDirection Direction);

/// <summary>
/// Calls and bytes of one system on one connection in one direction. Only one thread writes at a time (the channel's
/// dispatcher, or a sender holding the stream's write lock), so plain increments suffice. <see cref="LinkMetrics"/>
/// reads them when the meter is collected and may see a slightly old value.
/// </summary>
[ExcludeFromInterception]
internal sealed class LinkChannelCounters(IRpcSystemDescriptor descriptor, LinkDirection direction)
{
    private readonly i64[] _calls = new i64[descriptor.MethodNames.Count];
    private i64 _bytes;
    private u32 _sinceSample;

    public LinkChannelKey Key { get; } = new(descriptor, direction);

    /// <param name="frameBytes">Header and payload.</param>
    public void Count(u16 methodId, i64 frameBytes)
    {
        var index = methodId - 1;
        if ((u32)index < (u32)_calls.Length)
            _calls[index]++;
        _bytes += frameBytes;
    }

    public bool NextCallIsSampled()
    {
        if (++_sinceSample < LinkMetrics.DispatchSampleInterval) return false;
        _sinceSample = 0;
        return true;
    }

    public void AddTo(LinkTraffic totals)
    {
        for (var i = 0; i < _calls.Length; i++)
            totals.Calls[i] += Volatile.Read(ref _calls[i]);
        totals.Bytes += Volatile.Read(ref _bytes);
    }
}

internal sealed class LinkTraffic(i32 methods)
{
    public readonly i64[] Calls = new i64[methods];
    public i64 Bytes;

    public void AddTo(LinkTraffic totals)
    {
        for (var i = 0; i < Calls.Length; i++)
            totals.Calls[i] += Calls[i];
        totals.Bytes += Bytes;
    }
}
