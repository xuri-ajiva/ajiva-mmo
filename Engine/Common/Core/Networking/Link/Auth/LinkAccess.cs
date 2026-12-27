using System.Diagnostics.CodeAnalysis;
using System.Net;
using Engine.Common.Core.Networking.Rpc;

namespace Engine.Common.Core.Networking.Link.Auth;

/// <summary>Who a peer is. A connection holds a set of roles; a served system lists the roles that may use it.</summary>
[Flags]
public enum LinkRole : u8
{
    None = 0,

    /// <summary>Game clients.</summary>
    Public = 1,

    /// <summary>Editor and tools.</summary>
    Management = 2,

    /// <summary>Worker servers and the cluster manager.</summary>
    Cluster = 4,

    All = Public | Management | Cluster,
}

/// <summary>What a token claims: the peer's roles and the gated systems it unlocks.</summary>
public sealed record LinkTokenClaims(LinkRole Roles, IReadOnlyList<RpcSystemId> Grants);

/// <summary>The roles and grants a connection was given by the server's <see cref="ILinkAccessPolicy"/>.</summary>
public sealed record LinkAccess(LinkRole Roles, IReadOnlySet<RpcSystemId> Grants)
{
    public bool IsGranted(RpcSystemId system) => Grants.Contains(system);

    public override string ToString() => Grants.Count == 0 ? $"{Roles}" : $"{Roles} + {Grants.Count} grants";
}

/// <summary>An access token as it travels in the handshake. Opaque to the client; the server's validator reads it.</summary>
public sealed class LinkAccessToken
{
    public const i32 MaxBytes = 16 * 1024;
    private readonly u8[] _bytes;

    public LinkAccessToken(ReadOnlySpan<u8> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaxBytes)
            throw new ArgumentException($"An access token is 1 to {MaxBytes} bytes, got {bytes.Length}.", nameof(bytes));
        _bytes = bytes.ToArray();
    }

    public ReadOnlyMemory<u8> Bytes => _bytes;

    /// <summary>Tokens are handed out as base64 text (configuration, environment variables).</summary>
    public static LinkAccessToken FromBase64(string text) => new(Convert.FromBase64String(text));

    public string ToBase64() => Convert.ToBase64String(_bytes);
}

/// <summary>Reads an access token on the server. Rejects tokens that are malformed, forged or expired.</summary>
public interface ILinkTokenValidator
{
    /// <exception cref="LinkAccessDeniedException">The token is not valid.</exception>
    LinkTokenClaims Validate(LinkAccessToken token);
}

/// <summary>What the server knows about a connecting peer besides its token.</summary>
public readonly record struct LinkPeerInfo(IPEndPoint? RemoteEndPoint, IPEndPoint? LocalEndPoint);

/// <summary>
/// Decides which roles and grants a connection gets. The token is only a claim: the policy may add or remove roles
/// based on what the server knows about the connection.
/// </summary>
public interface ILinkAccessPolicy
{
    /// <param name="claims">The validated token, or <c>null</c> if the peer sent none.</param>
    /// <exception cref="LinkAccessDeniedException">The peer may not connect at all.</exception>
    LinkAccess Decide(LinkPeerInfo peer, LinkTokenClaims? claims);
}

/// <summary>
/// Peers whose remote address is in <paramref name="Network"/> get <paramref name="AddedRoles"/> on top of what their
/// token claims, and are then limited to <paramref name="AllowedRoles"/>.
/// </summary>
public sealed record LinkNetworkRule(IPNetwork Network, LinkRole AllowedRoles, LinkRole AddedRoles = LinkRole.None);

/// <summary>
/// Network rules over token claims. A peer without a token claims <see cref="LinkRole.Public"/>. The first rule whose
/// network contains the peer's address applies; with no matching rule the claim is taken as it is.
/// </summary>
public sealed class LinkAccessPolicy(IReadOnlyList<LinkNetworkRule> rules) : ILinkAccessPolicy
{
    /// <summary>No rules: every peer gets what its token claims.</summary>
    public static LinkAccessPolicy TrustTokens { get; } = new([]);

    public IReadOnlyList<LinkNetworkRule> Rules { get; } = rules;

    public LinkAccess Decide(LinkPeerInfo peer, LinkTokenClaims? claims)
    {
        var claimed = claims?.Roles ?? LinkRole.Public;
        var roles = claimed;
        var address = peer.RemoteEndPoint?.Address;
        if (address is not null && Match(address) is { } rule)
            roles = (roles | rule.AddedRoles) & rule.AllowedRoles;

        if (roles == LinkRole.None)
            throw new LinkAccessDeniedException($"role {claimed} is not allowed from {address}");

        return new LinkAccess(roles, claims is null ? EmptyGrants : claims.Grants.ToHashSet());
    }

    private LinkNetworkRule? Match(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        foreach (var rule in Rules)
        {
            if (rule.Network.Contains(address))
                return rule;
        }

        return null;
    }

    private static readonly IReadOnlySet<RpcSystemId> EmptyGrants = new HashSet<RpcSystemId>();
}

/// <summary>Why a system is or isn't mapped for a connection.</summary>
public enum LinkSystemAvailability
{
    Available,
    NotServed,
    RoleNotAllowed,
    NotGranted,
}

/// <summary>
/// The systems one server offers, each with the roles that may use it, whether it needs a token grant, and how the
/// server gets the instance that implements it: shared by every connection, or created per connection.
/// </summary>
public sealed class LinkServedSystems
{
    private readonly Dictionary<RpcSystemId, (LinkRole Roles, bool Gated, Func<IRpcContext, RpcImplementationRegistration>? Resolve)> _byId = [];

    public IEnumerable<RpcSystemId> Systems => _byId.Keys;

    /// <param name="implementation">Shared by every connection; <c>null</c> for a system that is only checked, never called.</param>
    public void Add(RpcSystemId system, LinkRole roles, bool gated, RpcImplementationRegistration? implementation = null)
    {
        if (implementation is not null && implementation.Descriptor.SystemId != system)
            throw new ArgumentException($"Implementation is for {implementation.Descriptor.SystemId}, not {system}.",
                nameof(implementation));
        Add(system, roles, gated, implementation is null ? null : _ => implementation);
    }

    /// <summary>Serves <paramref name="descriptor"/> with an implementation <paramref name="create"/> makes for each connection.</summary>
    public void AddPerConnection(IRpcSystemDescriptor descriptor, LinkRole roles, bool gated,
        Func<IRpcContext, IRpcSystem> create)
        => Add(descriptor.SystemId, roles, gated,
            connection => new RpcImplementationRegistration(descriptor, create(connection)));

    private void Add(RpcSystemId system, LinkRole roles, bool gated,
        Func<IRpcContext, RpcImplementationRegistration>? resolve)
    {
        if (roles == LinkRole.None || (roles & ~LinkRole.All) != 0)
            throw new ArgumentException($"A served system needs at least one known role, got {roles}.", nameof(roles));
        if (!_byId.TryAdd(system, (roles, gated, resolve)))
            throw new InvalidOperationException($"RPC system {system} is already served.");
    }

    /// <summary>Whether this server has an implementation for <paramref name="system"/>.</summary>
    public bool Implements(RpcSystemId system) => _byId.TryGetValue(system, out var served) && served.Resolve is not null;

    /// <summary>
    /// The implementation for <paramref name="connection"/>: the shared one, or a new one for a per-connection system.
    /// False if the system isn't served or has no implementation.
    /// </summary>
    public bool TryResolveImplementation(RpcSystemId system, IRpcContext connection,
        [NotNullWhen(true)] out RpcImplementationRegistration? implementation)
    {
        implementation = _byId.TryGetValue(system, out var served) ? served.Resolve?.Invoke(connection) : null;
        return implementation is not null;
    }

    public LinkSystemAvailability Check(RpcSystemId system, LinkAccess access)
    {
        if (!_byId.TryGetValue(system, out var served))
            return LinkSystemAvailability.NotServed;
        if ((served.Roles & access.Roles) == 0)
            return LinkSystemAvailability.RoleNotAllowed;
        if (served.Gated && !access.IsGranted(system))
            return LinkSystemAvailability.NotGranted;
        return LinkSystemAvailability.Available;
    }
}

/// <summary>
/// The systems a server calls on its peers (their callbacks), each with the roles of the peers it calls it on. A
/// client's implementation is only mapped for a system the server calls on that client.
/// </summary>
public sealed class LinkCalledSystems
{
    private readonly Dictionary<RpcSystemId, LinkRole> _byId = [];

    public IReadOnlyDictionary<RpcSystemId, LinkRole> Systems => _byId;

    public void Add(RpcSystemId system, LinkRole roles)
    {
        if (roles == LinkRole.None || (roles & ~LinkRole.All) != 0)
            throw new ArgumentException($"A called system needs at least one known role, got {roles}.", nameof(roles));
        if (!_byId.TryAdd(system, roles))
            throw new InvalidOperationException($"RPC system {system} is already called.");
    }

    /// <summary>Whether this server calls <paramref name="system"/> on a peer with <paramref name="access"/>.</summary>
    public bool Calls(RpcSystemId system, LinkAccess access)
        => _byId.TryGetValue(system, out var roles) && (roles & access.Roles) != 0;
}

/// <summary>Everything the server side of the handshake needs to decide what a peer gets.</summary>
public sealed record LinkServerAccess(LinkServedSystems Served, LinkCalledSystems Called, ILinkAccessPolicy Policy,
    ILinkTokenValidator Validator)
{
    /// <exception cref="LinkAccessDeniedException">The token is invalid or the policy rejects the peer.</exception>
    public LinkAccess Resolve(LinkPeerInfo peer, LinkAccessToken? token)
        => Policy.Decide(peer, token is null ? null : Validator.Validate(token));
}

/// <summary>The server refused the connection: invalid token, or no role allowed for this peer.</summary>
public sealed class LinkAccessDeniedException(string message) : RpcException(message);
