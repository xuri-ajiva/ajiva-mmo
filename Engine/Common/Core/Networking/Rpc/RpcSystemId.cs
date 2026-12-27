using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Engine.Common.Core.Networking.Rpc;

/// <summary>
/// Fixed-size identity of an RPC system in the handshake and in token grants: the SHA-256 of its
/// <see cref="IRpcSystemDescriptor.SystemSignature"/>, folded to 64 bits by XORing its four words. It is public, like
/// the signature; what is signed is the token that lists it. Always shown as 16 hex digits.
/// </summary>
/// <remarks>
/// The generator computes it at build time. <see cref="FromSignature"/> is the same function at run time; it must
/// stay in step with <c>RpcSourceGenerator.SystemIdOf</c>, which <see cref="RpcSystemDescriptors.Register"/> checks.
/// </remarks>
public readonly record struct RpcSystemId(u64 Value)
{
    public static RpcSystemId FromSignature(string signature)
    {
        Span<u8> hash = stackalloc u8[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(signature), hash);
        return new RpcSystemId(BinaryPrimitives.ReadUInt64LittleEndian(hash) ^
                               BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]) ^
                               BinaryPrimitives.ReadUInt64LittleEndian(hash[16..]) ^
                               BinaryPrimitives.ReadUInt64LittleEndian(hash[24..]));
    }

    public override string ToString() => Value.ToString("x16");
}
