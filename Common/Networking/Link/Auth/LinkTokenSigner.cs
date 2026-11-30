using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Common.Networking.Link.Auth;

/// <summary>Mints access tokens. Only processes that hold the cluster's token key have one.</summary>
public interface ILinkTokenIssuer
{
    LinkAccessToken Issue(LinkTokenClaims claims, TimeSpan lifetime);
}

/// <summary>
/// HMAC-SHA256 signed tokens with an expiry. Every holder of the key can mint any token, so the key is a cluster
/// secret: the Aspire app host generates one per run and hands it to every process it launches.
/// </summary>
/// <remarks>
/// Format (little endian): roles u8, expiry i64 (Unix seconds), grant count u16, then per grant a u16 byte length
/// and UTF-8, then the 32-byte HMAC-SHA256 of everything before it.
/// </remarks>
public sealed class LinkTokenSigner : ILinkTokenIssuer, ILinkTokenValidator
{
    /// <summary>Where <see cref="LinkBuilder.UseTokenKey(Microsoft.Extensions.Configuration.IConfiguration)"/> reads the key (env var <c>Link__TokenKey</c>).</summary>
    public const string ConfigurationKey = "Link:TokenKey";

    public const i32 MinKeyBytes = 32;
    private const i32 HeaderBytes = 1 + 8 + 2;
    private const i32 MacBytes = HMACSHA256.HashSizeInBytes;

    private readonly u8[] _key;
    private readonly TimeProvider _time;

    public LinkTokenSigner(ReadOnlySpan<u8> key, TimeProvider time)
    {
        if (key.Length < MinKeyBytes)
            throw new ArgumentException($"A token key needs at least {MinKeyBytes} bytes, got {key.Length}.", nameof(key));
        _key = key.ToArray();
        _time = time;
    }

    /// <summary>Uses the UTF-8 bytes of <paramref name="secret"/> as the key.</summary>
    public static LinkTokenSigner FromSecret(string secret, TimeProvider? time = null)
        => new(Encoding.UTF8.GetBytes(secret), time ?? TimeProvider.System);

    public LinkAccessToken Issue(LinkTokenClaims claims, TimeSpan lifetime)
    {
        if (claims.Roles == LinkRole.None || (claims.Roles & ~LinkRole.All) != 0)
            throw new ArgumentException($"A token needs at least one known role, got {claims.Roles}.", nameof(claims));
        if (lifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, "A token must live for a positive time.");
        if (claims.Grants.Count > u16.MaxValue)
            throw new ArgumentException("A token lists too many grants.", nameof(claims));

        var size = HeaderBytes + MacBytes;
        foreach (var grant in claims.Grants)
            size += 2 + Encoding.UTF8.GetByteCount(grant);
        if (size > LinkAccessToken.MaxBytes)
            throw new ArgumentException($"The token would be {size} bytes, at most {LinkAccessToken.MaxBytes} are allowed.", nameof(claims));

        var bytes = new u8[size];
        var span = bytes.AsSpan();
        span[0] = (u8)claims.Roles;
        BinaryPrimitives.WriteInt64LittleEndian(span[1..], (_time.GetUtcNow() + lifetime).ToUnixTimeSeconds());
        BinaryPrimitives.WriteUInt16LittleEndian(span[9..], (u16)claims.Grants.Count);
        var rest = span[HeaderBytes..];
        foreach (var grant in claims.Grants)
        {
            var length = Encoding.UTF8.GetBytes(grant, rest[2..]);
            if (length > u16.MaxValue)
                throw new ArgumentException("A grant is too long.", nameof(claims));
            BinaryPrimitives.WriteUInt16LittleEndian(rest, (u16)length);
            rest = rest[(2 + length)..];
        }

        HMACSHA256.HashData(_key, span[..^MacBytes], span[^MacBytes..]);
        return new LinkAccessToken(bytes);
    }

    public LinkTokenClaims Validate(LinkAccessToken token)
    {
        var span = token.Bytes.Span;
        if (span.Length < HeaderBytes + MacBytes)
            throw new LinkAccessDeniedException("access token is truncated");

        Span<u8> expected = stackalloc u8[MacBytes];
        HMACSHA256.HashData(_key, span[..^MacBytes], expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, span[^MacBytes..]))
            throw new LinkAccessDeniedException("access token signature is invalid");

        // Signed by a key holder from here on; the checks below catch issuer bugs, not forgeries.
        var roles = (LinkRole)span[0];
        if (roles == LinkRole.None || (roles & ~LinkRole.All) != 0)
            throw new LinkAccessDeniedException($"access token claims invalid roles 0x{span[0]:X2}");

        var expires = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64LittleEndian(span[1..]));
        if (_time.GetUtcNow() >= expires)
            throw new LinkAccessDeniedException($"access token expired at {expires:O}");

        var count = BinaryPrimitives.ReadUInt16LittleEndian(span[9..]);
        var rest = span[HeaderBytes..^MacBytes];
        var grants = new string[count];
        for (var i = 0; i < count; i++)
        {
            if (rest.Length < 2 || rest.Length < 2 + BinaryPrimitives.ReadUInt16LittleEndian(rest))
                throw new LinkAccessDeniedException("access token is truncated");
            var length = BinaryPrimitives.ReadUInt16LittleEndian(rest);
            grants[i] = Encoding.UTF8.GetString(rest.Slice(2, length));
            rest = rest[(2 + length)..];
        }

        if (!rest.IsEmpty)
            throw new LinkAccessDeniedException("access token has trailing bytes");
        return new LinkTokenClaims(roles, grants);
    }
}

/// <summary>The validator of a process without a token key: peers can still connect without a token.</summary>
public sealed class NoLinkTokenValidator : ILinkTokenValidator
{
    public LinkTokenClaims Validate(LinkAccessToken token)
        => throw new LinkAccessDeniedException($"this server accepts no tokens (no {LinkTokenSigner.ConfigurationKey} configured)");
}
