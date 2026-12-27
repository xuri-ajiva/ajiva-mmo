using System.Runtime.InteropServices;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Common.Networking;

public sealed class RpcCallBufferTests
{
    private readonly RpcCallBuffer<IReplayWorld> _buffer = new(new RpcSystemRegistry(
        NullLogger<RpcSystemRegistry>.Instance, [new RpcProxyRegistration(RpcSystemDescriptors.Get<IReplayWorld>())], []));

    [Fact]
    public void A_call_that_is_too_big_throws_and_leaves_the_others_alone()
    {
        _buffer.Proxy.Chunk(1, [7]);
        var first = _buffer.Last;
        var limit = RpcSystemDescriptors.Get<IReplayWorld>().MaxPayloadBytes;
        Assert.Throws<RpcException>(() => _buffer.Proxy.Chunk(2, new i32[limit / sizeof(i32) + 1]));
        Assert.Equal(first, _buffer.Last);

        _buffer.Proxy.Chunk(3, [8]);
        Assert.Equal([7], MemoryMarshal.Cast<u8, i32>(first.Payload.Span[^sizeof(i32)..]).ToArray());
        Assert.Equal([8], MemoryMarshal.Cast<u8, i32>(_buffer.Last.Payload.Span[^sizeof(i32)..]).ToArray());
    }

    /// <summary>Calls of any size, also ones that don't fit the rest of a block or a whole one, stay as they were.</summary>
    [Fact]
    public void Earlier_calls_stay_valid_until_cleared()
    {
        var random = new Random(3);
        for (var round = 0; round < 3; round++)
        {
            _buffer.Clear();
            var calls = new List<(RpcCall Call, i32[] Members)>();
            for (var i = 0; i < 300; i++)
            {
                var members = new i32[random.Next(20) == 0 ? random.Next(100_000) : random.Next(2000)];
                foreach (ref var member in members.AsSpan()) member = random.Next();
                _buffer.Proxy.Chunk(i, members);
                calls.Add((_buffer.Last, members));
            }

            foreach (var (call, members) in calls)
            {
                // The members are the last argument.
                var sent = MemoryMarshal.Cast<u8, i32>(call.Payload.Span[^(members.Length * sizeof(i32))..]);
                Assert.True(sent.SequenceEqual(members));
            }
        }
    }
}
