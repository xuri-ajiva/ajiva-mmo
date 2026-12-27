using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests.Common.Networking;

public sealed class LinkMetricsTests : IDisposable
{
    private const i32 Pings = 2 * (i32)LinkMetrics.DispatchSampleInterval;

    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly IMeterFactory _meterFactory;
    private readonly LinkMetrics _metrics;
    private readonly IRpcSystemDescriptor _ping = RpcSystemDescriptors.Get<ILatency>();
    private readonly IRpcSystemDescriptor _pong = RpcSystemDescriptors.Get<ILatencyClient>();

    public LinkMetricsTests()
    {
        _meterFactory = _services.GetRequiredService<IMeterFactory>();
        _metrics = new LinkMetrics(_meterFactory);
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task CallsBytesAndConnectionsAreCountedAndCallsOutliveTheConnection()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var token = timeout.Token;
        using var listener = new MetricsListener(_meterFactory);
        var replies = Channel.CreateUnbounded<i64>();
        var server = new LinkTestPeer([new(_pong)], [], _metrics);
        var client = new LinkTestPeer([new(_ping)], [new(_pong, new PongReceiver(replies.Writer))], _metrics);
        await using (var serverLink = server.Link)
        await using (var clientLink = client.Link)
        {
            var served = new LinkServedSystems();
            served.AddPerConnection(_ping, LinkRole.Public, gated: false, context => new PingResponder(context));
            var called = new LinkCalledSystems();
            called.Add(_pong.SystemId, LinkRole.Public);
            await LinkTestPeer.ConnectAsync(clientLink, serverLink,
                new(served, called, LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), token);
            serverLink.PollContinuously(server);
            clientLink.PollContinuously(client);

            var proxy = client.GetProxy<ILatency>();
            for (var i = 0; i < Pings; i++)
                proxy.Ping(i);
            for (var i = 0; i < Pings; i++)
                await replies.Reader.ReadAsync(token);

            listener.Collect();
            Assert.Equal(1, listener.Last("link.connections", ("side", "client")));
            Assert.Equal(1, listener.Last("link.connections", ("side", "server"), ("role", "Public")));
            AssertCalls(listener);

            var sent = listener.Last("link.bytes", ("system", "game.latency"), ("direction", "transmit"));
            Assert.True(sent >= Pings * (MessageHeader.Size + 1));
            Assert.Equal(sent, listener.Last("link.bytes", ("system", "game.latency"), ("direction", "receive")));

            // Every 64th received call is timed: Ping on the server, Pong on the client.
            Assert.Equal(2, listener.Count("link.dispatch.duration", ("system", "game.latency")));
            Assert.Equal(2, listener.Count("link.dispatch.duration", ("system", "game.latency.client")));
            Assert.Equal(2, listener.Count("link.handshake.duration"));
        }

        listener.Clear();
        listener.Collect();
        Assert.Equal(0, listener.Count("link.connections"));
        AssertCalls(listener);
    }

    [Fact]
    public async Task SendBuffersAreReportedPerBudget()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        using var listener = new MetricsListener(_meterFactory);
        var small = RpcSystemDescriptors.Get<ISmallPayload>();
        var server = new LinkTestPeer([], [], _metrics);
        var client = new LinkTestPeer([new(small)], [], _metrics);
        await using (var serverLink = server.Link)
        await using (var clientLink = client.Link)
        {
            var served = new LinkServedSystems();
            served.AddPerConnection(small, LinkRole.Public, gated: false, _ => new IgnoreSmallPayload());
            await LinkTestPeer.ConnectAsync(clientLink, serverLink,
                new(served, new(), LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), timeout.Token);

            listener.Collect();
            Assert.Equal(1, listener.Count("link.send.buffered", ("budget", "shared")));
            Assert.Equal(1, listener.Count("link.send.buffered", ("budget", "tests.limits.small")));
            Assert.Equal(0, listener.Last("link.send.buffered", ("budget", "tests.limits.small")));
            Assert.Equal(0, listener.Last("link.send.congested", ("budget", "tests.limits.small")));
            Assert.Equal(0, listener.Last("link.send.congested", ("budget", "shared")));
        }
    }

    private sealed class IgnoreSmallPayload : ISmallPayload
    {
        public void Data(ReadOnlySpan<u8> bytes) { }
    }

    [Fact]
    public async Task ARefusedHandshakeIsCountedOnBothSidesWithItsReason()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var token = timeout.Token;
        using var listener = new MetricsListener(_meterFactory);
        var server = new LinkTestPeer([], [], _metrics);
        var client = new LinkTestPeer([], [], _metrics);
        await using var serverLink = server.Link;
        await using var clientLink = client.Link;
        var signer = new LinkTokenSigner(new u8[LinkTokenSigner.MinKeyBytes], TimeProvider.System);
        var accessToken = signer.Issue(new(LinkRole.Management, []), TimeSpan.FromMinutes(1));

        await Assert.ThrowsAsync<LinkAccessDeniedException>(() => LinkTestPeer.ConnectAsync(clientLink, serverLink,
            new(new(), new(), LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), token, accessToken));

        Assert.Equal(1, listener.Sum("link.handshake.rejected", ("side", "server"), ("reason", "access_denied")));
        Assert.Equal(1, listener.Sum("link.handshake.rejected", ("side", "client"), ("reason", "access_denied")));
        listener.Collect();
        Assert.Equal(0, listener.Count("link.connections"));
    }

    private static void AssertCalls(MetricsListener listener)
    {
        Assert.Equal(Pings, listener.Last("link.calls",
            ("system", "game.latency"), ("method", "Ping"), ("direction", "transmit")));
        Assert.Equal(Pings, listener.Last("link.calls",
            ("system", "game.latency"), ("method", "Ping"), ("direction", "receive")));
        Assert.Equal(Pings, listener.Last("link.calls",
            ("system", "game.latency.client"), ("method", "Pong"), ("direction", "transmit")));
        Assert.Equal(Pings, listener.Last("link.calls",
            ("system", "game.latency.client"), ("method", "Pong"), ("direction", "receive")));
    }

    /// <summary>Records every measurement of the <c>Ajiva.Link</c> meter created by one meter factory.</summary>
    private sealed class MetricsListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Lock _lock = new();
        private readonly List<(string Instrument, f64 Value, KeyValuePair<string, object?>[] Tags)> _measurements = [];

        public MetricsListener(IMeterFactory factory)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == LinkMetrics.MeterName && instrument.Meter.Scope == factory)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<i64>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<f64>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        public void Collect() => _listener.RecordObservableInstruments();

        public void Clear()
        {
            lock (_lock) _measurements.Clear();
        }

        public i32 Count(string instrument, params (string Key, string Value)[] tags) => Matching(instrument, tags).Count();

        public f64 Sum(string instrument, params (string Key, string Value)[] tags) => Matching(instrument, tags).Sum();

        public f64 Last(string instrument, params (string Key, string Value)[] tags) => Matching(instrument, tags).Last();

        private IEnumerable<f64> Matching(string instrument, (string Key, string Value)[] tags)
        {
            lock (_lock)
            {
                return _measurements
                    .Where(m => m.Instrument == instrument &&
                                tags.All(t => m.Tags.Any(kv => kv.Key == t.Key && Equals(kv.Value, t.Value))))
                    .Select(m => m.Value)
                    .ToArray();
            }
        }

        private void Add(Instrument instrument, f64 value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            lock (_lock) _measurements.Add((instrument.Name, value, tags.ToArray()));
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class PingResponder(IRpcContext context) : ILatency
    {
        public void Ping(i64 timestamp) => context.GetProxy<ILatencyClient>().Pong(timestamp);
    }

    private sealed class PongReceiver(ChannelWriter<i64> replies) : ILatencyClient
    {
        public void Pong(i64 timestamp) => replies.TryWrite(timestamp);
    }
}
