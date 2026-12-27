using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Xunit;

namespace Tests.Common.Networking;

[RpcSystem("tests.dispatch.polled", 1)]
public interface IPolledCalls : IRpcSystem
{
    void Call(i32 value);
}

[RpcSystem("tests.dispatch.arrival", 1, Dispatch = RpcDispatch.OnArrival)]
public interface IArrivalCalls : IRpcSystem
{
    void Call(i32 value);
}

public sealed class LinkDispatchTests
{
    private readonly IRpcSystemDescriptor _polled = RpcSystemDescriptors.Get<IPolledCalls>();
    private readonly IRpcSystemDescriptor _arrival = RpcSystemDescriptors.Get<IArrivalCalls>();

    [Fact]
    public void The_attribute_reaches_the_descriptor()
    {
        Assert.Equal(RpcDispatch.Default, _polled.DispatchMode);
        Assert.Equal(RpcDispatch.OnArrival, _arrival.DispatchMode);
    }

    [Fact]
    public async Task An_on_arrival_system_runs_on_a_polled_connection_without_waiting_for_the_poll()
    {
        using var timeout = LinkTestPeer.TestDeadline();
        var polled = new Receiver();
        var arrival = new Receiver();
        var server = new LinkTestPeer([], []);
        var client = new LinkTestPeer([new(_polled), new(_arrival)], []);
        var served = new LinkServedSystems();
        served.AddPerConnection(_polled, LinkRole.Public, gated: false, _ => polled);
        served.AddPerConnection(_arrival, LinkRole.Public, gated: false, _ => arrival);
        await LinkTestPeer.ConnectAsync(client.Link, server.Link,
            new(served, new(), LinkAccessPolicy.TrustTokens, new NoLinkTokenValidator()), timeout.Token);

        try
        {
            server.Link.Poll(server); // the connection is polled from now on, like a game server's
            client.GetProxy<IPolledCalls>().Call(1);
            client.GetProxy<IArrivalCalls>().Call(2);
            client.GetProxy<IArrivalCalls>().Call(3);

            Assert.Equal([2, 3], await arrival.TakeAsync(2, timeout.Token));
            Assert.Empty(polled.Seen);

            while (polled.Seen.Count == 0)
            {
                server.Link.Poll(server);
                await Task.Delay(10, timeout.Token);
            }

            Assert.Equal([1], polled.Seen);
            Assert.Equal([2, 3], arrival.Seen); // polling doesn't dispatch them a second time
        }
        finally
        {
            await client.Link.DisposeAsync();
            await server.Link.DisposeAsync();
        }
    }
}

/// <summary>Keeps the values it is called with.</summary>
internal sealed class Receiver : IPolledCalls, IArrivalCalls, ISecondPolledCalls, IBulkReceiver
{
    private readonly List<i32> _seen = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<i32> Seen
    {
        get
        {
            lock (_seen) return [.. _seen];
        }
    }

    /// <summary>Set once there is one.</summary>
    public ManualResetEventSlim Any { get; } = new();

    public void Seq(i32 value) => Call(value);

    /// <summary>Keeps the length.</summary>
    public void Push(ReadOnlySpan<u8> payload) => Call(payload.Length);

    public void Call(i32 value)
    {
        lock (_seen)
        {
            _seen.Add(value);
            Any.Set();
            _changed.TrySetResult();
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public async Task<List<i32>> TakeAsync(i32 count, CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_seen)
            {
                if (_seen.Count >= count) return [.. _seen];
                changed = _changed.Task;
            }

            await changed.WaitAsync(token);
        }
    }
}
