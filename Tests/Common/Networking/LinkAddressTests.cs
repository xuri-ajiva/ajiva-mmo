using System.Net;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Transport.Quic;
using Xunit;

namespace Tests.Common.Networking;

public class LinkAddressTests
{
    [Theory]
    [InlineData("quic://10.0.0.5:3300", "quic", "10.0.0.5", 3300)]
    [InlineData("10.0.0.5:3300", "quic", "10.0.0.5", 3300)]
    [InlineData("TCP://example.org:80", "tcp", "example.org", 80)]
    [InlineData("quic://[::1]:3300", "quic", "::1", 3300)]
    public void Parse_reads_scheme_host_and_port(string text, string scheme, string host, i32 port)
    {
        var address = LinkAddress.Parse(text);

        Assert.Equal(scheme, address.Scheme);
        Assert.Equal(host, address.IdnHost);
        Assert.Equal(port, address.Port);
    }

    [Theory]
    [InlineData("quic://10.0.0.5")]
    [InlineData("not an address")]
    public void Parse_rejects_addresses_without_host_and_port(string text)
    {
        Assert.Throws<FormatException>(() => LinkAddress.Parse(text));
    }

    [Fact]
    public void Parse_rejects_empty_input()
    {
        Assert.ThrowsAny<ArgumentException>(() => LinkAddress.Parse(" "));
    }

    [Fact]
    public void ToEndPoint_keeps_ip_literals()
    {
        var endPoint = LinkAddress.ToEndPoint(LinkAddress.Parse("quic://[::1]:3300"));

        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 3300), endPoint);
    }

    [Fact]
    public void ToEndPoint_maps_localhost_to_ipv4_loopback()
    {
        var endPoint = LinkAddress.ToEndPoint(LinkAddress.Parse("quic://localhost:3300"));

        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 3300), endPoint);
    }

    [Fact]
    public void ToEndPoint_resolves_host_names_later()
    {
        var endPoint = LinkAddress.ToEndPoint(LinkAddress.Parse("quic://game.example.org:3300"));

        Assert.Equal(new DnsEndPoint("game.example.org", 3300), endPoint);
    }

    [Fact]
    public void Transports_are_found_by_scheme_ignoring_case()
    {
        var quic = new QuicTransport();
        var transports = new LinkTransports([quic]);

        Assert.Same(quic, transports.Get("QUIC"));
        Assert.Throws<NotSupportedException>(() => transports.Get("tcp"));
    }

    [Fact]
    public void Two_transports_for_one_scheme_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => new LinkTransports([new QuicTransport(), new QuicTransport()]));
    }
}
