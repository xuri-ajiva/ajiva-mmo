using Engine.Interception;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Link.Auth;
using Engine.Common.Core.Networking.Rpc;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Rpc;

/// <summary>
/// Control-stream negotiation. The client offers its access token and every system it implements or wants to call;
/// the server decides the peer's access and answers with the systems both sides agree on and the peer may use, each
/// with a stream id and which side implements it.
/// </summary>
/// <remarks>
/// All integers are little endian.
/// Offer:  magic u32, version u16, token length u32 (0 = no token) and token bytes,
///         count u32, then per system: flags u8 (1 = implements, 2 = calls), system id u64.
/// Answer: magic u32, version u16, status u8 (0 = accepted, 1 = rejected, 2 = access denied; both followed by a
///         reason string), count u32, then per system: stream id u32, side flags u8, system id u64.
/// Strings are a u32 byte length followed by UTF-8.
/// </remarks>
[ExcludeFromInterception]
public static class RpcHandshake
{
    public const u32 Magic = 0x4352_4A41; // "AJRC"
    public const u16 ProtocolVersion = 3;
    private const i32 MaxSystems = 4096;
    private const i32 MaxStringBytes = 64 * 1024;

    private const u8 StatusAccepted = 0;
    private const u8 StatusRejected = 1;
    private const u8 StatusAccessDenied = 2;

    [Flags]
    private enum OfferFlags : u8
    {
        None = 0,
        Implements = 1,
        Calls = 2,
    }

    /// <summary>Client side: offer our token and systems and return the server's decision.</summary>
    /// <exception cref="LinkAccessDeniedException">The server refused the token or this peer.</exception>
    public static async Task<List<SystemMappings>> OfferAsync(Stream control, RpcSystemRegistry registry,
        LinkAccessToken? accessToken, CancellationToken token)
    {
        var offers = new Dictionary<RpcSystemId, OfferFlags>();
        foreach (var implementation in registry.Implementations)
            offers[implementation.Descriptor.SystemId] = OfferFlags.Implements;
        foreach (var proxy in registry.Proxies)
            offers[proxy.SystemId] = offers.GetValueOrDefault(proxy.SystemId) | OfferFlags.Calls;

        var writer = new ArrayBufferWriter<u8>();
        WriteU32(writer, Magic);
        WriteU16(writer, ProtocolVersion);
        if (accessToken is null)
        {
            WriteU32(writer, 0);
        }
        else
        {
            WriteU32(writer, (u32)accessToken.Bytes.Length);
            writer.Write(accessToken.Bytes.Span);
        }

        WriteU32(writer, (u32)offers.Count);
        foreach (var (system, flags) in offers)
        {
            WriteU8(writer, (u8)flags);
            WriteU64(writer, system.Value);
        }

        await control.WriteAsync(writer.WrittenMemory, token);
        await control.FlushAsync(token);

        var reader = new Reader(control);
        await ReadPreambleAsync(reader, token);
        var status = await reader.U8Async(token);
        if (status != StatusAccepted)
        {
            var reason = await reader.StringAsync(token);
            throw status == StatusAccessDenied
                ? new LinkAccessDeniedException($"Server denied access: {reason}")
                : new RpcProtocolException($"Server rejected the RPC handshake: {reason}");
        }

        var count = await reader.CountAsync(token);
        var mappings = new List<SystemMappings>(count);
        var ids = new HashSet<u32>();
        for (var i = 0; i < count; i++)
        {
            var id = await reader.U32Async(token);
            var flags = (RpcSystemSideFlags)await reader.U8Async(token);
            var system = new RpcSystemId(await reader.U64Async(token));

            if (!ids.Add(id))
                throw new RpcProtocolException($"Server assigned stream id {id} twice.");
            if (flags == RpcSystemSideFlags.None || (flags & ~RpcSystemSideFlags.Both) != 0)
                throw new RpcProtocolException($"Server sent invalid flags {flags} for {registry.Describe(system)}.");
            if (!offers.ContainsKey(system))
                throw new RpcProtocolException($"Server mapped system {system} that was never offered.");

            mappings.Add(new SystemMappings(id, system, flags));
        }

        return mappings;
    }

    /// <summary>
    /// Server side: read the client's offer, decide its access and which systems to map, and answer. A system is
    /// mapped for calling only if <paramref name="access"/> serves it to this peer.
    /// </summary>
    /// <exception cref="LinkAccessDeniedException">The peer was refused; it has been told why.</exception>
    public static async Task<(List<SystemMappings> Mappings, LinkAccess Access)> AcceptAsync(Stream control,
        RpcSystemRegistry registry, LinkServerAccess access, LinkPeerInfo peer, ILogger logger, CancellationToken token)
    {
        var reader = new Reader(control);
        var magic = await reader.U32Async(token);
        if (magic != Magic)
            throw new RpcProtocolException($"Peer is not speaking the Ajiva RPC protocol (magic 0x{magic:X8}).");

        var version = await reader.U16Async(token);
        if (version != ProtocolVersion)
        {
            var reason = $"protocol version {version} is not supported, server speaks {ProtocolVersion}";
            await WriteRejectionAsync(control, StatusRejected, reason, token);
            throw new RpcProtocolException($"Client {reason}.");
        }

        var tokenLength = await reader.U32Async(token);
        if (tokenLength > LinkAccessToken.MaxBytes)
            throw new RpcProtocolException($"Access token of {tokenLength} bytes exceeds {LinkAccessToken.MaxBytes}.");
        LinkAccessToken? accessToken = null;
        if (tokenLength > 0)
            accessToken = new LinkAccessToken(await reader.BytesAsync((i32)tokenLength, token));

        var count = await reader.CountAsync(token);
        var offers = new Dictionary<RpcSystemId, OfferFlags>(count);
        for (var i = 0; i < count; i++)
        {
            var flags = (OfferFlags)await reader.U8Async(token);
            var system = new RpcSystemId(await reader.U64Async(token));
            offers[system] = offers.GetValueOrDefault(system) | flags;
        }

        LinkAccess peerAccess;
        try
        {
            peerAccess = access.Resolve(peer, accessToken);
        }
        catch (LinkAccessDeniedException e)
        {
            await WriteRejectionAsync(control, StatusAccessDenied, e.Message, token);
            throw;
        }

        var mappings = new List<SystemMappings>();
        foreach (var (system, offer) in offers)
        {
            var flags = RpcSystemSideFlags.None;
            if (offer.HasFlag(OfferFlags.Implements) && access.Called.Calls(system, peerAccess) && registry.HasProxy(system))
                flags |= RpcSystemSideFlags.ClientHasImple;
            if (offer.HasFlag(OfferFlags.Calls))
            {
                var availability = access.Served.Check(system, peerAccess);
                if (availability == LinkSystemAvailability.Available && access.Served.Implements(system))
                    flags |= RpcSystemSideFlags.ServerHasImple;
                else if (availability == LinkSystemAvailability.NotServed)
                    logger.LogDebug("Client wants to call RPC system {System}, but this server does not serve it",
                        registry.Describe(system));
                else
                    logger.LogWarning("Client {Remote} ({Access}) may not call RPC system {System}: {Availability}",
                        peer.RemoteEndPoint, peerAccess, registry.Describe(system), availability);
            }

            if (flags != RpcSystemSideFlags.None)
                mappings.Add(new SystemMappings((u32)mappings.Count, system, flags));
        }

        foreach (var (system, roles) in access.Called.Systems)
        {
            if ((roles & peerAccess.Roles) == 0) continue;
            if (!offers.TryGetValue(system, out var offer) || !offer.HasFlag(OfferFlags.Implements))
                logger.LogWarning("Server calls RPC system {System} on {Roles} peers, but client {Remote} ({Access}) does not implement it",
                    registry.Describe(system), roles, peer.RemoteEndPoint, peerAccess);
        }

        var writer = new ArrayBufferWriter<u8>();
        WriteU32(writer, Magic);
        WriteU16(writer, ProtocolVersion);
        WriteU8(writer, StatusAccepted);
        WriteU32(writer, (u32)mappings.Count);
        foreach (var mapping in mappings)
        {
            WriteU32(writer, mapping.Id);
            WriteU8(writer, (u8)mapping.Flags);
            WriteU64(writer, mapping.SystemId.Value);
        }

        await control.WriteAsync(writer.WrittenMemory, token);
        await control.FlushAsync(token);
        return (mappings, peerAccess);
    }

    private static async Task WriteRejectionAsync(Stream control, u8 status, string reason, CancellationToken token)
    {
        var writer = new ArrayBufferWriter<u8>();
        WriteU32(writer, Magic);
        WriteU16(writer, ProtocolVersion);
        WriteU8(writer, status);
        WriteString(writer, reason);
        await control.WriteAsync(writer.WrittenMemory, token);
        await control.FlushAsync(token);
    }

    private static async Task ReadPreambleAsync(Reader reader, CancellationToken token)
    {
        var magic = await reader.U32Async(token);
        if (magic != Magic)
            throw new RpcProtocolException($"Peer is not speaking the Ajiva RPC protocol (magic 0x{magic:X8}).");
        var version = await reader.U16Async(token);
        if (version != ProtocolVersion)
            throw new RpcProtocolException($"Peer speaks RPC protocol version {version}, expected {ProtocolVersion}.");
    }

    private static void WriteU8(ArrayBufferWriter<u8> writer, u8 value)
    {
        writer.GetSpan(1)[0] = value;
        writer.Advance(1);
    }

    private static void WriteU16(ArrayBufferWriter<u8> writer, u16 value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(writer.GetSpan(2), value);
        writer.Advance(2);
    }

    private static void WriteU32(ArrayBufferWriter<u8> writer, u32 value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(writer.GetSpan(4), value);
        writer.Advance(4);
    }

    private static void WriteU64(ArrayBufferWriter<u8> writer, u64 value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(writer.GetSpan(8), value);
        writer.Advance(8);
    }

    private static void WriteString(ArrayBufferWriter<u8> writer, string value)
    {
        var length = Encoding.UTF8.GetByteCount(value);
        if (length > MaxStringBytes)
            throw new InvalidOperationException($"RPC handshake string is too long ({length} bytes).");
        WriteU32(writer, (u32)length);
        Encoding.UTF8.GetBytes(value, writer.GetSpan(length));
        writer.Advance(length);
    }

    [ExcludeFromInterception]
    private sealed class Reader(Stream stream)
    {
        private readonly u8[] _scratch = new u8[8];

        private async ValueTask FillAsync(i32 count, CancellationToken token)
        {
            try
            {
                await stream.ReadExactlyAsync(_scratch.AsMemory(0, count), token);
            }
            catch (EndOfStreamException e)
            {
                throw new RpcProtocolException("Peer closed the control stream during the RPC handshake.", e);
            }
        }

        public async ValueTask<u8> U8Async(CancellationToken token)
        {
            await FillAsync(1, token);
            return _scratch[0];
        }

        public async ValueTask<u16> U16Async(CancellationToken token)
        {
            await FillAsync(2, token);
            return BinaryPrimitives.ReadUInt16LittleEndian(_scratch);
        }

        public async ValueTask<u32> U32Async(CancellationToken token)
        {
            await FillAsync(4, token);
            return BinaryPrimitives.ReadUInt32LittleEndian(_scratch);
        }

        public async ValueTask<u64> U64Async(CancellationToken token)
        {
            await FillAsync(8, token);
            return BinaryPrimitives.ReadUInt64LittleEndian(_scratch);
        }

        public async ValueTask<i32> CountAsync(CancellationToken token)
        {
            var count = await U32Async(token);
            if (count > MaxSystems)
                throw new RpcProtocolException($"RPC handshake lists {count} systems; at most {MaxSystems} are allowed.");
            return (i32)count;
        }

        public async ValueTask<u8[]> BytesAsync(i32 length, CancellationToken token)
        {
            var buffer = new u8[length];
            try
            {
                await stream.ReadExactlyAsync(buffer, token);
            }
            catch (EndOfStreamException e)
            {
                throw new RpcProtocolException("Peer closed the control stream during the RPC handshake.", e);
            }

            return buffer;
        }

        public async ValueTask<string> StringAsync(CancellationToken token)
        {
            var length = await U32Async(token);
            if (length > MaxStringBytes)
                throw new RpcProtocolException($"RPC handshake string of {length} bytes exceeds {MaxStringBytes}.");

            var buffer = ArrayPool<u8>.Shared.Rent((i32)length);
            try
            {
                try
                {
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, (i32)length), token);
                }
                catch (EndOfStreamException e)
                {
                    throw new RpcProtocolException("Peer closed the control stream during the RPC handshake.", e);
                }

                return Encoding.UTF8.GetString(buffer, 0, (i32)length);
            }
            finally
            {
                ArrayPool<u8>.Shared.Return(buffer);
            }
        }
    }
}
