using System.Net;

namespace Engine.Common.Core.Networking.Link;

/// <summary>
/// Link addresses are URIs whose scheme names the transport: <c>quic://10.0.0.5:3300</c>,
/// <c>quic://game.example.org:3300</c>. Without a scheme, <see cref="LinkTransports.DefaultScheme"/> is used.
/// </summary>
public static class LinkAddress
{
    public static Uri Parse(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        var withScheme = address.Contains("://", StringComparison.Ordinal)
            ? address
            : $"{LinkTransports.DefaultScheme}://{address}";

        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out var uri) || uri.Port < 0 || uri.HostNameType == UriHostNameType.Unknown)
            throw new FormatException($"'{address}' is not a Link address; expected scheme://host:port.");
        return uri;
    }

    public static Uri From(string scheme, IPEndPoint endPoint) => new($"{scheme}://{endPoint}");

    /// <summary>
    /// The endpoint to dial for <paramref name="address"/>. <c>localhost</c> maps to the IPv4 loopback address
    /// because servers bind IPv4 by default, and on Windows <c>localhost</c> resolves to <c>::1</c> first.
    /// </summary>
    public static EndPoint ToEndPoint(Uri address)
    {
        if (IPAddress.TryParse(address.IdnHost, out var ip))
            return new IPEndPoint(ip, address.Port);
        if (address.IsLoopback)
            return new IPEndPoint(IPAddress.Loopback, address.Port);
        return new DnsEndPoint(address.IdnHost, address.Port);
    }
}
