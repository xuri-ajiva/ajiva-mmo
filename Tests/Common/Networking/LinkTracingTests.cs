using Engine.Common.Core;
using System.Diagnostics;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Xunit;

namespace Tests.Common.Networking;

public sealed class LinkTracingTests : IDisposable
{
    private readonly Instrumentation _client = new($"tests.tracing.client.{Guid.NewGuid():N}", "1");
    private readonly Instrumentation _server = new($"tests.tracing.server.{Guid.NewGuid():N}", "1");
    private readonly ActivityListener _listener;
    private readonly IRpcSystemDescriptor _ping = RpcSystemDescriptors.Get<ILatency>();

    public LinkTracingTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source == _client.ActivitySource || source == _server.ActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose()
    {
        _listener.Dispose();
        _client.Dispose();
        _server.Dispose();
    }

    [Fact]
    public async Task ACallMadeWhileTracingContinuesTheTraceOnTheReceiver()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var received = new TaskCompletionSource<Seen>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = await ConnectAsync(received, timeout.Token);

        ActivityTraceId traceId;
        ActivitySpanId spanId;
        using (var root = _client.BeginTrace("root"))
        {
            traceId = root.Activity!.TraceId;
            spanId = root.Activity.SpanId;
            connection.Proxy.Ping(1);
        }

        Assert.Null(Instrumentation.Instance);
        var seen = await received.Task.WaitAsync(timeout.Token);
        Assert.Equal(traceId, seen.TraceId);
        Assert.Equal(spanId, seen.ParentSpanId);
        Assert.Equal("game.latency/Ping", seen.Name);
        Assert.Same(_server, seen.Instrumentation);
    }

    [Fact]
    public async Task ACallMadeWithoutTracingCarriesNoTrace()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var received = new TaskCompletionSource<Seen>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = await ConnectAsync(received, timeout.Token);

        // An activity alone doesn't trace a call; the thread must be tracing (Instrumentation.Instance).
        using (_client.ActivitySource.StartActivity("not traced"))
            connection.Proxy.Ping(1);

        var seen = await received.Task.WaitAsync(timeout.Token);
        Assert.Equal(default, seen.TraceId);
        Assert.Null(seen.Instrumentation);
    }

    [Fact]
    public async Task ALimitedTraceReachesOnlyAsManyConnectionsAsItAllows()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var first = new TaskCompletionSource<Seen>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<Seen>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var a = await ConnectAsync(first, timeout.Token);
        await using var b = await ConnectAsync(second, timeout.Token);

        ActivityTraceId traceId;
        using (var root = _client.BeginTrace("tick"))
        {
            traceId = root.Activity!.TraceId;
            RpcTraceContext.LimitConnections(root.Activity, 1);
            // The limit holds for spans below the one it was set on.
            using (Instrumentation.NamedTrace("send"))
            {
                a.Proxy.Ping(1);
                b.Proxy.Ping(1);
            }
        }

        Assert.Equal(traceId, (await first.Task.WaitAsync(timeout.Token)).TraceId);
        var untraced = await second.Task.WaitAsync(timeout.Token);
        Assert.Equal(default, untraced.TraceId);
        Assert.Null(untraced.Instrumentation);
    }

    private async Task<Connection> ConnectAsync(TaskCompletionSource<Seen> received, CancellationToken token)
    {
        var server = new LinkTestPeer([], [], instrumentation: _server);
        var client = new LinkTestPeer([new(_ping)], [], instrumentation: _client);
        var served = new LinkServedSystems();
        served.AddPerConnection(_ping, LinkRole.Public, gated: false, _ => new PingReceiver(received));
        await LinkTestPeer.ConnectAsync(client.Link, server.Link,
            new(served, new(), LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), token);
        server.Link.PollContinuously(server);
        return new Connection(client, server);
    }

    private sealed record Connection(LinkTestPeer Client, LinkTestPeer Server) : IAsyncDisposable
    {
        public ILatency Proxy => Client.GetProxy<ILatency>();

        public async ValueTask DisposeAsync()
        {
            await Client.Link.DisposeAsync();
            await Server.Link.DisposeAsync();
        }
    }

    private sealed record Seen(ActivityTraceId TraceId, ActivitySpanId ParentSpanId, string? Name,
        Instrumentation? Instrumentation);

    private sealed class PingReceiver(TaskCompletionSource<Seen> received) : ILatency
    {
        public void Ping(i64 timestamp)
        {
            var activity = Activity.Current;
            received.TrySetResult(new Seen(activity?.TraceId ?? default, activity?.ParentSpanId ?? default,
                activity?.DisplayName, Instrumentation.Instance));
        }
    }
}
