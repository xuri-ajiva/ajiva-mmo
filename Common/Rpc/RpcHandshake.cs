using Interception;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Common.Networking.Rpc;
using Microsoft.Extensions.Logging;

namespace Common.Rpc;

/// <summary>
/// Control-stream negotiation. The client offers every system it implements or wants to call; the server
/// answers with the systems both sides agree on, each with a stream id and which side implements it.
/// </summary>
/// <remarks>
/// All integers are little endian.
/// Offer:  magic u32, version u16, count u32, then per system: flags u8 (1 = implements, 2 = calls), hash string.
/// Answer: magic u32, version u16, status u8 (0 = accepted, 1 = rejected + reason string),
///         count u32, then per system: id u32, side flags u8, hash string.
/// Strings are a u32 byte length followed by UTF-8.
/// </remarks>
[ExcludeFromInterception]
public static class RpcHandshake
{
    public const u32 Magic = 0x4352_4A41; // "AJRC"
    public const u16 ProtocolVersion = 1;
    private const i32 MaxSystems = 4096;
    private const i32 MaxStringBytes = 64 * 1024;

    [Flags]
    private enum OfferFlags : u8
    {
        None = 0,
        Implements = 1,
        Calls = 2,
    }

    /// <summary>Client side: offer our systems and return the server's decision.</summary>
    public static async Task<List<SystemMappings>> OfferAsync(Stream control, RpcSystemRegistry registry,
        CancellationToken token)
    {
        var offers = new Dictionary<string, OfferFlags>(StringComparer.Ordinal);
        foreach (var implementation in registry.Implementations)
            offers[implementation.Descriptor.SystemHash] = OfferFlags.Implements;
        foreach (var proxy in registry.Proxies)
            offers[proxy.SystemHash] = offers.GetValueOrDefault(proxy.SystemHash) | OfferFlags.Calls;

        var writer = new ArrayBufferWriter<u8>();
        WriteU32(writer, Magic);
        WriteU16(writer, ProtocolVersion);
        WriteU32(writer, (u32)offers.Count);
        foreach (var (hash, flags) in offers)
        {
            WriteU8(writer, (u8)flags);
            WriteString(writer, hash);
        }

        await control.WriteAsync(writer.WrittenMemory, token);
        await control.FlushAsync(token);

        var reader = new Reader(control);
        await ReadPreambleAsync(reader, token);
        var status = await reader.U8Async(token);
        if (status != 0)
        {
            var reason = await reader.StringAsync(token);
            throw new RpcProtocolException($"Server rejected the RPC handshake: {reason}");
        }

        var count = await reader.CountAsync(token);
        var mappings = new List<SystemMappings>(count);
        var ids = new HashSet<u32>();
        for (var i = 0; i < count; i++)
        {
            var id = await reader.U32Async(token);
            var flags = (RpcSystemSideFlags)await reader.U8Async(token);
            var hash = await reader.StringAsync(token);

            if (!ids.Add(id))
                throw new RpcProtocolException($"Server assigned stream id {id} twice.");
            if (flags == RpcSystemSideFlags.None || (flags & ~RpcSystemSideFlags.Both) != 0)
                throw new RpcProtocolException($"Server sent invalid flags {flags} for '{hash}'.");
            if (!offers.ContainsKey(hash))
                throw new RpcProtocolException($"Server mapped system '{hash}' that was never offered.");

            mappings.Add(new SystemMappings(id, hash, flags));
        }

        return mappings;
    }

    /// <summary>Server side: read the client's offer, decide which systems to use and answer.</summary>
    public static async Task<List<SystemMappings>> AcceptAsync(Stream control, RpcSystemRegistry registry,
        ILogger logger, CancellationToken token)
    {
        var reader = new Reader(control);
        var magic = await reader.U32Async(token);
        if (magic != Magic)
            throw new RpcProtocolException($"Peer is not speaking the Ajiva RPC protocol (magic 0x{magic:X8}).");

        var version = await reader.U16Async(token);
        if (version != ProtocolVersion)
        {
            var reason = $"protocol version {version} is not supported, server speaks {ProtocolVersion}";
            await WriteRejectionAsync(control, reason, token);
            throw new RpcProtocolException($"Client {reason}.");
        }

        var count = await reader.CountAsync(token);
        var offers = new Dictionary<string, OfferFlags>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var flags = (OfferFlags)await reader.U8Async(token);
            var hash = await reader.StringAsync(token);
            offers[hash] = offers.GetValueOrDefault(hash) | flags;
        }

        var mappings = new List<SystemMappings>();
        foreach (var (hash, offer) in offers)
        {
            var flags = RpcSystemSideFlags.None;
            if (offer.HasFlag(OfferFlags.Implements) && registry.HasProxy(hash))
                flags |= RpcSystemSideFlags.ClientHasImple;
            if (offer.HasFlag(OfferFlags.Calls) && registry.HasImplementation(hash))
                flags |= RpcSystemSideFlags.ServerHasImple;

            if (offer.HasFlag(OfferFlags.Calls) && !registry.HasImplementation(hash))
                logger.LogWarning("Client wants to call RPC system {SystemHash}, but this server does not implement it", hash);

            if (flags != RpcSystemSideFlags.None)
                mappings.Add(new SystemMappings((u32)mappings.Count, hash, flags));
        }

        foreach (var proxy in registry.Proxies)
        {
            if (!offers.TryGetValue(proxy.SystemHash, out var offer) || !offer.HasFlag(OfferFlags.Implements))
                logger.LogWarning("Server can call RPC system {SystemHash}, but the client does not implement it", proxy.SystemHash);
        }

        var writer = new ArrayBufferWriter<u8>();
        WriteU32(writer, Magic);
        WriteU16(writer, ProtocolVersion);
        WriteU8(writer, 0);
        WriteU32(writer, (u32)mappings.Count);
        foreach (var mapping in mappings)
        {
            WriteU32(writer, mapping.Id);
            WriteU8(writer, (u8)mapping.Flags);
            WriteString(writer, mapping.SystemHash);
        }

        await control.WriteAsync(writer.WrittenMemory, token);
        await control.FlushAsync(token);
        return mappings;
    }

    private static async Task WriteRejectionAsync(Stream control, string reason, CancellationToken token)
    {
        var writer = new ArrayBufferWriter<u8>();
        WriteU32(writer, Magic);
        WriteU16(writer, ProtocolVersion);
        WriteU8(writer, 1);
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
        private readonly u8[] _scratch = new u8[4];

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

        public async ValueTask<i32> CountAsync(CancellationToken token)
        {
            var count = await U32Async(token);
            if (count > MaxSystems)
                throw new RpcProtocolException($"RPC handshake lists {count} systems; at most {MaxSystems} are allowed.");
            return (i32)count;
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
