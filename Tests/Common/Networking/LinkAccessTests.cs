using System.Net;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Xunit;

namespace Tests.Common.Networking;

public class LinkAccessTests
{
    private const string Chunks = "game.chunks";
    private const string Debug = "game.debug";
    private const string Migration = "cluster.migration";

    private static readonly IPNetwork ComputeNetwork = IPNetwork.Parse("10.10.0.0/16");
    private static readonly IPNetwork ProxyNetwork = IPNetwork.Parse("203.0.113.0/24");

    private static LinkPeerInfo From(string address)
        => new(new IPEndPoint(IPAddress.Parse(address), 50_000), new IPEndPoint(IPAddress.Any, 3300));

    private static RpcSystemId Id(string signature) => RpcSystemId.FromSignature(signature);

    private static LinkTokenClaims Claims(LinkRole roles, params string[] grants) => new(roles, grants.Select(Id).ToArray());

    private static readonly LinkAccessPolicy NetworkPolicy = new([
        new LinkNetworkRule(ComputeNetwork, LinkRole.All, AddedRoles: LinkRole.Cluster),
        new LinkNetworkRule(ProxyNetwork, AllowedRoles: LinkRole.Public),
    ]);

    [Fact]
    public void Peer_without_token_is_public_with_no_grants()
    {
        var access = LinkAccessPolicy.TrustTokens.Decide(From("198.51.100.7"), claims: null);

        Assert.Equal(LinkRole.Public, access.Roles);
        Assert.Empty(access.Grants);
    }

    [Fact]
    public void Without_rules_the_token_claim_is_taken_as_it_is()
    {
        var access = LinkAccessPolicy.TrustTokens.Decide(From("198.51.100.7"), Claims(LinkRole.Management, Debug));

        Assert.Equal(LinkRole.Management, access.Roles);
        Assert.True(access.IsGranted(Id(Debug)));
    }

    [Fact]
    public void Compute_network_adds_cluster_without_a_token()
    {
        var access = NetworkPolicy.Decide(From("10.10.4.2"), claims: null);

        Assert.Equal(LinkRole.Public | LinkRole.Cluster, access.Roles);
    }

    [Fact]
    public void Compute_network_keeps_the_claimed_roles_too()
    {
        var access = NetworkPolicy.Decide(From("10.10.4.2"), Claims(LinkRole.Management));

        Assert.Equal(LinkRole.Management | LinkRole.Cluster, access.Roles);
    }

    [Fact]
    public void Proxy_network_caps_a_token_to_its_allowed_roles()
    {
        var access = NetworkPolicy.Decide(From("203.0.113.9"), Claims(LinkRole.Public | LinkRole.Cluster, Migration));

        Assert.Equal(LinkRole.Public, access.Roles);
    }

    [Fact]
    public void Proxy_network_rejects_a_token_with_no_allowed_role()
    {
        var error = Assert.Throws<LinkAccessDeniedException>(
            () => NetworkPolicy.Decide(From("203.0.113.9"), Claims(LinkRole.Cluster)));

        Assert.Contains("Cluster", error.Message);
    }

    [Fact]
    public void Ipv4_mapped_ipv6_addresses_match_ipv4_rules()
    {
        var peer = new LinkPeerInfo(new IPEndPoint(IPAddress.Parse("203.0.113.9").MapToIPv6(), 50_000), null);

        var access = NetworkPolicy.Decide(peer, Claims(LinkRole.Public | LinkRole.Cluster));

        Assert.Equal(LinkRole.Public, access.Roles);
    }

    [Fact]
    public void First_matching_rule_wins()
    {
        var policy = new LinkAccessPolicy([
            new LinkNetworkRule(IPNetwork.Parse("10.10.4.0/24"), AllowedRoles: LinkRole.Public),
            new LinkNetworkRule(ComputeNetwork, LinkRole.All, AddedRoles: LinkRole.Cluster),
        ]);

        Assert.Equal(LinkRole.Public, policy.Decide(From("10.10.4.2"), claims: null).Roles);
        Assert.Equal(LinkRole.Public | LinkRole.Cluster, policy.Decide(From("10.10.5.2"), claims: null).Roles);
    }

    [Fact]
    public void Peer_without_an_ip_endpoint_matches_no_rule()
    {
        var access = NetworkPolicy.Decide(new LinkPeerInfo(null, null), Claims(LinkRole.Cluster));

        Assert.Equal(LinkRole.Cluster, access.Roles);
    }

    private static LinkServedSystems Served()
    {
        var served = new LinkServedSystems();
        served.Add(Id(Chunks), LinkRole.Public | LinkRole.Cluster, gated: false);
        served.Add(Id(Debug), LinkRole.Public | LinkRole.Management, gated: true);
        served.Add(Id(Migration), LinkRole.Cluster, gated: false);
        return served;
    }

    private static LinkAccess Access(LinkRole roles, params string[] grants) => new(roles, grants.Select(Id).ToHashSet());

    [Theory]
    [InlineData("game.unknown", LinkRole.All, LinkSystemAvailability.NotServed)]
    [InlineData(Chunks, LinkRole.Public, LinkSystemAvailability.Available)]
    [InlineData(Chunks, LinkRole.Management, LinkSystemAvailability.RoleNotAllowed)]
    [InlineData(Migration, LinkRole.Public | LinkRole.Management, LinkSystemAvailability.RoleNotAllowed)]
    [InlineData(Migration, LinkRole.Public | LinkRole.Cluster, LinkSystemAvailability.Available)]
    [InlineData(Debug, LinkRole.Management, LinkSystemAvailability.NotGranted)]
    public void Served_systems_check_serving_then_role_then_grant(string system, LinkRole roles,
        LinkSystemAvailability expected)
    {
        Assert.Equal(expected, Served().Check(Id(system), Access(roles)));
    }

    [Fact]
    public void Gated_system_is_available_with_a_grant()
    {
        Assert.Equal(LinkSystemAvailability.Available, Served().Check(Id(Debug), Access(LinkRole.Public, Debug)));
    }

    [Fact]
    public void A_grant_does_not_bypass_the_role_check()
    {
        Assert.Equal(LinkSystemAvailability.RoleNotAllowed, Served().Check(Id(Debug), Access(LinkRole.Cluster, Debug)));
    }

    [Fact]
    public void Serving_a_system_twice_or_to_no_role_is_a_mistake()
    {
        var served = Served();

        Assert.Throws<InvalidOperationException>(() => served.Add(Id(Chunks), LinkRole.Public, gated: false));
        Assert.Throws<ArgumentException>(() => served.Add(Id("game.other"), LinkRole.None, gated: false));
    }

    private sealed class FakeDescriptor(string hash) : IRpcSystemDescriptor
    {
        public string SystemSignature => hash;
        public RpcSystemId SystemId => Id(hash);
        public string Name => hash;
        public IReadOnlyList<string> MethodNames => [];
        public Type SystemType => typeof(IRpcSystem);
        public i32 MaxPayloadBytes => RpcLimits.DefaultMaxPayloadBytes;
        public i64 SendBufferBytes => 0;
        public IRpcSystem CreateProxy(IRpcContext context) => throw new NotSupportedException();
        public void Dispatch(IRpcSystem implementation, IRpcContext context, u16 methodId, ReadOnlySpan<u8> payload) { }
        public string DispatchDebug(u16 methodId, ReadOnlySpan<u8> payload) => "";
        public string MethodIdToString(u16 methodId) => "";
    }

    private sealed class FakeSystem : IRpcSystem;

    private sealed class FakeConnection : IRpcContext
    {
        public IStreamHandler StreamHandler => throw new NotSupportedException();
        public Microsoft.Extensions.Logging.ILogger Logger => throw new NotSupportedException();
        public T GetProxy<T>() where T : IRpcSystem => throw new NotSupportedException();
    }

    [Fact]
    public void Served_systems_hand_out_the_implementation_they_were_served_with()
    {
        var implementation = new RpcImplementationRegistration(new FakeDescriptor(Chunks), new FakeSystem());
        var served = new LinkServedSystems();
        served.Add(Id(Chunks), LinkRole.Public, gated: false, implementation);
        served.Add(Id(Debug), LinkRole.Public, gated: false);
        var connection = new FakeConnection();

        Assert.True(served.Implements(Id(Chunks)));
        Assert.True(served.TryResolveImplementation(Id(Chunks), connection, out var found));
        Assert.Same(implementation, found);
        Assert.False(served.Implements(Id(Debug)));
        Assert.False(served.TryResolveImplementation(Id(Debug), connection, out _));
        Assert.False(served.TryResolveImplementation(Id(Migration), connection, out _));
    }

    [Fact]
    public void A_per_connection_system_gets_a_new_instance_for_each_connection()
    {
        var created = new List<(IRpcContext Connection, FakeSystem System)>();
        var served = new LinkServedSystems();
        served.AddPerConnection(new FakeDescriptor(Chunks), LinkRole.Public, gated: false, connection =>
        {
            var system = new FakeSystem();
            created.Add((connection, system));
            return system;
        });
        var first = new FakeConnection();
        var second = new FakeConnection();

        Assert.True(served.Implements(Id(Chunks)));
        Assert.True(served.TryResolveImplementation(Id(Chunks), first, out var forFirst));
        Assert.True(served.TryResolveImplementation(Id(Chunks), second, out var forSecond));
        Assert.Equal(Chunks, forFirst.Descriptor.SystemSignature);
        Assert.NotSame(forFirst.Implementation, forSecond.Implementation);
        Assert.Equal([first, second], created.Select(c => c.Connection));
    }

    [Fact]
    public void A_served_instance_must_be_for_the_served_system()
    {
        var other = new RpcImplementationRegistration(new FakeDescriptor(Debug), new FakeSystem());

        Assert.Throws<ArgumentException>(() => new LinkServedSystems().Add(Id(Chunks), LinkRole.Public, gated: false, other));
    }

    [Fact]
    public void A_callback_is_only_called_on_peers_with_one_of_its_roles()
    {
        var called = new LinkCalledSystems();
        called.Add(Id(Chunks), LinkRole.Public | LinkRole.Management);
        called.Add(Id(Migration), LinkRole.Cluster);

        Assert.True(called.Calls(Id(Chunks), Access(LinkRole.Management)));
        Assert.False(called.Calls(Id(Migration), Access(LinkRole.Public | LinkRole.Management)));
        Assert.True(called.Calls(Id(Migration), Access(LinkRole.Cluster)));
        Assert.False(called.Calls(Id(Debug), Access(LinkRole.All)));
        Assert.Throws<InvalidOperationException>(() => called.Add(Id(Chunks), LinkRole.Public));
        Assert.Throws<ArgumentException>(() => called.Add(Id("game.other"), LinkRole.None));
    }

    [Fact]
    public void Server_access_resolves_token_through_validator_then_policy()
    {
        var signer = LinkTokenSigner.FromSecret(new string('k', LinkTokenSigner.MinKeyBytes));
        var access = new LinkServerAccess(Served(), new LinkCalledSystems(), NetworkPolicy, signer);
        var token = signer.Issue(Claims(LinkRole.Management, Debug), TimeSpan.FromHours(1));

        var fromOutside = access.Resolve(From("198.51.100.7"), token);
        var fromProxy = Assert.Throws<LinkAccessDeniedException>(() => access.Resolve(From("203.0.113.9"), token));

        Assert.Equal(LinkSystemAvailability.Available, access.Served.Check(Id(Debug), fromOutside));
        Assert.Contains("Management", fromProxy.Message);
    }
}
