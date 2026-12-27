using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Xunit;

namespace Tests.Common.Networking;

public sealed class RpcSystemIdTests
{
    [Fact]
    public void TheGeneratedIdIsTheRuntimeHashOfTheSignature()
    {
        foreach (var descriptor in new[] { RpcSystemDescriptors.Get<ILatency>(), RpcSystemDescriptors.Get<IWorldStream>() })
            Assert.Equal(RpcSystemId.FromSignature(descriptor.SystemSignature), descriptor.SystemId);
    }

    [Fact]
    public void DifferentSignaturesGetDifferentIds()
        => Assert.NotEqual(RpcSystemDescriptors.Get<ILatency>().SystemId, RpcSystemDescriptors.Get<ILatencyClient>().SystemId);

    [Fact]
    public void AnIdIsShownAsSixteenHexDigits()
    {
        Assert.Equal("00000000000000ff", new RpcSystemId(0xFF).ToString());
        Assert.Matches("^[0-9a-f]{16}$", RpcSystemDescriptors.Get<ILatency>().SystemId.ToString());
    }

    [Fact]
    public void ASecondSystemWithTheSameIdIsRefusedWithAHint()
    {
        var taken = RpcSystemDescriptors.Get<ILatency>();
        var error = Assert.Throws<InvalidOperationException>(
            () => RpcSystemDescriptors.Register(new FakeDescriptor("tests.other_v1()", taken.SystemId)));
        Assert.Contains("Bump the version", error.Message);
    }

    [Fact]
    public void AnIdThatDoesNotMatchItsSignatureIsRefused()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => RpcSystemDescriptors.Register(new FakeDescriptor("tests.mismatch_v1()", new RpcSystemId(42))));
        Assert.Contains("disagree", error.Message);
    }

    private sealed class FakeDescriptor(string signature, RpcSystemId id) : IRpcSystemDescriptor
    {
        public string SystemSignature => signature;
        public RpcSystemId SystemId => id;
        public string Name => signature;
        public IReadOnlyList<string> MethodNames => [];
        public Type SystemType => typeof(FakeDescriptor);
        public i32 MaxPayloadBytes => RpcLimits.DefaultMaxPayloadBytes;
        public i64 SendBufferBytes => 0;
        public IRpcSystem CreateProxy(IRpcContext context) => throw new NotSupportedException();
        public void Dispatch(IRpcSystem implementation, IRpcContext context, u16 methodId, ReadOnlySpan<u8> payload) { }
        public string DispatchDebug(u16 methodId, ReadOnlySpan<u8> payload) => "";
        public string MethodIdToString(u16 methodId) => "";
    }
}
