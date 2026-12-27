using System.Security.Cryptography;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Xunit;

namespace Tests.Common.Networking;

public class LinkTokenSignerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly u8[] Key = RandomNumberGenerator.GetBytes(LinkTokenSigner.MinKeyBytes);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static LinkTokenSigner At(DateTimeOffset now, u8[]? key = null) => new(key ?? Key, new FixedTime(now));

    private static readonly LinkTokenClaims Claims = new(LinkRole.Management | LinkRole.Public,
        [RpcSystemId.FromSignature("game.debug"), new RpcSystemId(u64.MaxValue)]);

    [Fact]
    public void Issued_token_validates_with_the_same_key()
    {
        var signer = At(Now);

        var read = signer.Validate(signer.Issue(Claims, TimeSpan.FromMinutes(5)));

        Assert.Equal(Claims.Roles, read.Roles);
        Assert.Equal(Claims.Grants, read.Grants);
    }

    [Fact]
    public void Token_survives_base64_configuration()
    {
        var signer = At(Now);
        var token = signer.Issue(Claims, TimeSpan.FromMinutes(5));

        var read = signer.Validate(LinkAccessToken.FromBase64(token.ToBase64()));

        Assert.Equal(Claims.Roles, read.Roles);
    }

    [Fact]
    public void Token_from_another_key_is_rejected()
    {
        var token = At(Now, RandomNumberGenerator.GetBytes(LinkTokenSigner.MinKeyBytes)).Issue(Claims, TimeSpan.FromMinutes(5));

        var error = Assert.Throws<LinkAccessDeniedException>(() => At(Now).Validate(token));

        Assert.Contains("signature", error.Message);
    }

    [Theory]
    [InlineData(0)]  // roles: a public token raised to cluster
    [InlineData(4)]  // expiry
    [InlineData(12)] // grant length
    [InlineData(-1)] // signature
    public void Any_changed_byte_is_rejected(i32 index)
    {
        var bytes = At(Now).Issue(Claims, TimeSpan.FromMinutes(5)).Bytes.ToArray();
        bytes[index < 0 ? bytes.Length + index : index] ^= 0x04;

        Assert.Throws<LinkAccessDeniedException>(() => At(Now).Validate(new LinkAccessToken(bytes)));
    }

    [Fact]
    public void Token_is_valid_until_it_expires()
    {
        var token = At(Now).Issue(Claims, TimeSpan.FromMinutes(5));

        At(Now + TimeSpan.FromMinutes(4)).Validate(token);
        var error = Assert.Throws<LinkAccessDeniedException>(() => At(Now + TimeSpan.FromMinutes(5)).Validate(token));

        Assert.Contains("expired", error.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    public void Truncated_tokens_are_rejected(i32 length)
    {
        Assert.Throws<LinkAccessDeniedException>(() => At(Now).Validate(new LinkAccessToken(new u8[length])));
    }

    [Fact]
    public void Short_keys_and_bad_claims_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new LinkTokenSigner(new u8[LinkTokenSigner.MinKeyBytes - 1], TimeProvider.System));
        Assert.Throws<ArgumentException>(() => At(Now).Issue(new LinkTokenClaims(LinkRole.None, []), TimeSpan.FromMinutes(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => At(Now).Issue(Claims, TimeSpan.Zero));
    }

    [Fact]
    public void Process_without_a_key_rejects_every_token()
    {
        var token = At(Now).Issue(Claims, TimeSpan.FromMinutes(5));

        Assert.Throws<LinkAccessDeniedException>(() => new NoLinkTokenValidator().Validate(token));
    }
}
