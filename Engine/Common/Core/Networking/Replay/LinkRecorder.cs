using System.Diagnostics;
using System.Text;
using Engine.Common.Core.Networking.Link;
using Engine.Common.Core.Networking.Rpc;
using Engine.Interception;

namespace Engine.Common.Core.Networking.Replay;

/// <summary>
/// Writes the RPC calls of the connections it is attached to (<see cref="LinkClient.Record"/>) to a stream:
/// every call dispatched to this process and every call it sent, in order, with the time since recording started.
/// Thread-safe, because connections are polled and send on different threads. Read back with <see cref="LinkReplay"/>.
/// </summary>
/// <remarks>
/// Little endian; strings use <see cref="BinaryWriter.Write(string)"/>. Header: magic "AJRP", version u16. Then
/// records, each starting with a kind u8:
/// <list type="bullet">
/// <item>1 connection: index i32, label string</item>
/// <item>2 system: index i32, system signature string</item>
/// <item>3 call: elapsed ticks i64, connection i32, system i32, direction u8 (0 received, 1 sent), method u16,
/// payload length i32, payload</item>
/// </list>
/// The system signature includes the system's version and method signatures, so a replay can tell which recorded
/// systems still match its own.
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkRecorder : IAsyncDisposable
{
    internal static ReadOnlySpan<u8> Magic => "AJRP"u8;
    internal const u16 Version = 1;
    internal const u8 ConnectionRecord = 1;
    internal const u8 SystemRecord = 2;
    internal const u8 CallRecord = 3;
    internal const u8 Received = 0;
    internal const u8 Sent = 1;

    private readonly Lock _lock = new();
    private readonly Stream _output;
    private readonly bool _ownsOutput;
    private readonly BinaryWriter _writer;
    private readonly Dictionary<string, i32> _systems = new(StringComparer.Ordinal);
    private readonly i64 _start = Stopwatch.GetTimestamp();
    private i32 _connections;
    private i64 _calls;
    private bool _disposed;

    /// <param name="ownsOutput">Dispose <paramref name="output"/> with the recorder.</param>
    public LinkRecorder(Stream output, bool ownsOutput = true)
    {
        _output = output;
        _ownsOutput = ownsOutput;
        _writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        _writer.Write(Magic);
        _writer.Write(Version);
    }

    /// <summary>Records into a new file at <paramref name="path"/>, replacing an existing one.</summary>
    public static LinkRecorder Create(string path)
        => new(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024));

    /// <summary>Calls recorded so far, in both directions.</summary>
    public i64 CallCount => Interlocked.Read(ref _calls);

    /// <summary>Starts a new recorded connection; every (re)connect of a client is one.</summary>
    internal i32 AddConnection(string label)
    {
        lock (_lock)
        {
            var index = _connections++;
            if (_disposed) return index;
            _writer.Write(ConnectionRecord);
            _writer.Write(index);
            _writer.Write(label);
            return index;
        }
    }

    internal void RecordReceived(i32 connection, string systemSignature, u16 methodId, ReadOnlySpan<u8> payload)
    {
        lock (_lock)
        {
            if (_disposed) return;
            WriteCallHeader(connection, systemSignature, Received, methodId, payload.Length);
            _writer.Write(payload);
        }

        Interlocked.Increment(ref _calls);
    }

    internal void RecordSent(i32 connection, string systemSignature, u16 methodId, scoped ref SerializedMessage message)
    {
        lock (_lock)
        {
            if (_disposed) return;
            WriteCallHeader(connection, systemSignature, Sent, methodId, (i32)message.Length);
            foreach (var memory in message)
                _writer.Write(memory.Span);
        }

        Interlocked.Increment(ref _calls);
    }

    internal void RecordSent(i32 connection, string systemSignature, in RpcCall call)
    {
        lock (_lock)
        {
            if (_disposed) return;
            WriteCallHeader(connection, systemSignature, Sent, call.MethodId, call.Payload.Length);
            _writer.Write(call.Payload.Span);
        }

        Interlocked.Increment(ref _calls);
    }

    /// <summary>Call under <see cref="_lock"/>.</summary>
    private void WriteCallHeader(i32 connection, string systemSignature, u8 direction, u16 methodId, i32 length)
    {
        if (!_systems.TryGetValue(systemSignature, out var system))
        {
            system = _systems.Count;
            _systems.Add(systemSignature, system);
            _writer.Write(SystemRecord);
            _writer.Write(system);
            _writer.Write(systemSignature);
        }

        _writer.Write(CallRecord);
        _writer.Write(Stopwatch.GetElapsedTime(_start).Ticks);
        _writer.Write(connection);
        _writer.Write(system);
        _writer.Write(direction);
        _writer.Write(methodId);
        _writer.Write(length);
    }

    /// <summary>Stops recording and flushes. Connections still attached keep running; their calls are ignored.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _writer.Flush();
        }

        await _writer.DisposeAsync();
        await _output.FlushAsync();
        if (_ownsOutput)
            await _output.DisposeAsync();
    }
}

/// <summary>Which recorder a connection writes to, and under which recorded connection index.</summary>
internal sealed record LinkRecordingTarget(LinkRecorder Recorder, i32 Connection);

/// <summary>Records each call after it was handed to the real stream.</summary>
[ExcludeFromInterception]
internal sealed class RecordingOutbound(IRpcOutbound inner, LinkRecordingTarget target, string systemSignature) : IRpcOutbound
{
    public LinkRecordingTarget Target => target;

    public void WriteMessage(u16 methodId, scoped ref SerializedMessage message)
    {
        inner.WriteMessage(methodId, ref message);
        target.Recorder.RecordSent(target.Connection, systemSignature, methodId, ref message);
    }

    public void WriteMessages(ReadOnlySpan<RpcCall> calls)
    {
        inner.WriteMessages(calls);
        foreach (ref readonly var call in calls) target.Recorder.RecordSent(target.Connection, systemSignature, call);
    }
}
