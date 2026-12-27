using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using Engine.Common.Core.Networking.Rpc;
using Engine.Common.Core.Rpc;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Common.Core.Networking.Replay;

/// <summary>One recorded call. <see cref="Received"/>: dispatched to the recording process; otherwise sent by it.</summary>
public sealed record ReplayCall(TimeSpan At, i32 Connection, string SystemSignature, u16 MethodId, bool Received, u8[] Payload);

/// <summary>
/// Plays a <see cref="LinkRecorder"/> recording back into this process's RPC implementations, without sockets or a
/// handshake. Every recorded connection becomes a <see cref="ReplayConnection"/>, which handlers see as their caller
/// (<see cref="RpcContext.Current"/>); calls they make back to it land in <see cref="Sent"/>, so a replay can be
/// compared with the calls the recording process sent (<see cref="Recorded"/>).
/// </summary>
/// <remarks>
/// Received calls are dispatched by <see cref="Poll"/>, on the caller's thread, through the generated
/// <c>Dispatch</c> of the implementation registered for the recorded system signature. Systems whose signature this process
/// doesn't implement (another version, or not implemented at all) are skipped and listed in
/// <see cref="SkippedSystems"/>. Only process-wide implementations (<see cref="RpcSystemRegistry"/>) are replayed,
/// which is what clients use.
/// </remarks>
[ExcludeFromInterception]
public sealed class LinkReplay
{
    private readonly IReadOnlyDictionary<string, RpcImplementationRegistration> _implementations;
    private readonly ILogger _logger;
    private readonly List<ReplayCall> _toDispatch;
    private readonly ConcurrentQueue<ReplayCall> _sent = new();
    private i64 _start;
    private bool _started;
    private bool _realTime;

    private LinkReplay(IReadOnlyDictionary<string, RpcImplementationRegistration> implementations, ILogger logger,
        List<ReplayConnection> connections, List<ReplayCall> recorded, IReadOnlySet<string> skipped)
    {
        _implementations = implementations;
        _logger = logger;
        Recorded = recorded;
        SkippedSystems = skipped;
        Connections = connections;
        _toDispatch = recorded.Where(c => c.Received && !skipped.Contains(c.SystemSignature)).ToList();
        foreach (var connection in connections)
            connection.Replay = this;
    }

    /// <summary>Every recorded call, both directions, in recorded order.</summary>
    public IReadOnlyList<ReplayCall> Recorded { get; }

    /// <summary>Recorded received systems this process can't dispatch; their calls are skipped.</summary>
    public IReadOnlySet<string> SkippedSystems { get; }

    public IReadOnlyList<ReplayConnection> Connections { get; }

    /// <summary>Calls the implementations made back to a replayed connection, in order.</summary>
    public IReadOnlyCollection<ReplayCall> Sent => _sent;

    /// <summary>How many of the <see cref="DispatchCount"/> calls have been dispatched.</summary>
    public i32 Position { get; private set; }

    public i32 DispatchCount => _toDispatch.Count;
    public bool Completed => Position >= _toDispatch.Count;

    /// <summary>Time until the next call is due, or <c>null</c> when nothing is left or not started.</summary>
    public TimeSpan? NextCallIn => Completed || !_started
        ? null
        : _realTime ? DueAt(_toDispatch[Position]) - Stopwatch.GetElapsedTime(_start) : TimeSpan.Zero;

    /// <summary>When <paramref name="call"/> is due after <see cref="Start"/>: the first call immediately, the rest as recorded.</summary>
    private TimeSpan DueAt(ReplayCall call) => call.At - _toDispatch[0].At;

    /// <exception cref="InvalidDataException">The stream is not a recording this version can read.</exception>
    public static LinkReplay Load(Stream input, RpcSystemRegistry registry, ILogger logger)
    {
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        Span<u8> magic = stackalloc u8[4];
        reader.BaseStream.ReadExactly(magic);
        if (!magic.SequenceEqual(LinkRecorder.Magic))
            throw new InvalidDataException("Not a Link recording.");
        var version = reader.ReadUInt16();
        if (version != LinkRecorder.Version)
            throw new InvalidDataException($"Link recording version {version} is not supported; this build reads {LinkRecorder.Version}.");

        var connections = new List<ReplayConnection>();
        var systems = new List<string>();
        var calls = new List<ReplayCall>();
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            switch (reader.ReadByte())
            {
                case LinkRecorder.ConnectionRecord:
                    var index = reader.ReadInt32();
                    if (index != connections.Count)
                        throw new InvalidDataException($"Connection {index} recorded out of order.");
                    connections.Add(new ReplayConnection(index, reader.ReadString(), registry, logger));
                    break;
                case LinkRecorder.SystemRecord:
                    if (reader.ReadInt32() != systems.Count)
                        throw new InvalidDataException("System table recorded out of order.");
                    systems.Add(reader.ReadString());
                    break;
                case LinkRecorder.CallRecord:
                    var at = TimeSpan.FromTicks(reader.ReadInt64());
                    var connection = reader.ReadInt32();
                    var system = reader.ReadInt32();
                    var received = reader.ReadByte() == LinkRecorder.Received;
                    var methodId = reader.ReadUInt16();
                    var length = reader.ReadInt32();
                    if ((u32)connection >= (u32)connections.Count || (u32)system >= (u32)systems.Count ||
                        (u32)length > RpcLimits.MaxPayloadBytesCap)
                        throw new InvalidDataException($"Corrupt call record at offset {reader.BaseStream.Position}.");
                    calls.Add(new ReplayCall(at, connection, systems[system], methodId, received,
                        reader.ReadBytes(length)));
                    break;
                case var kind:
                    throw new InvalidDataException($"Unknown record kind {kind} at offset {reader.BaseStream.Position - 1}.");
            }
        }

        var implementations = new Dictionary<string, RpcImplementationRegistration>(StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var signature in calls.Where(c => c.Received).Select(c => c.SystemSignature).Distinct())
        {
            if (registry.TryGetImplementation(RpcSystemId.FromSignature(signature), out var registration) &&
                registration.Descriptor.SystemSignature == signature)
            {
                implementations[signature] = registration;
                continue;
            }

            skipped.Add(signature);
            logger.LogWarning("Replay skips RPC system {SystemSignature}: this build doesn't implement that version", signature);
        }

        return new LinkReplay(implementations, logger, connections, calls, skipped);
    }

    /// <summary>
    /// Starts (or restarts) dispatching from the first call. <paramref name="realTime"/>: each call is due at its
    /// recorded time, counted from the first one; otherwise every <see cref="Poll"/> dispatches everything left.
    /// </summary>
    public void Start(bool realTime = true)
    {
        Position = 0;
        _sent.Clear();
        _realTime = realTime;
        _start = Stopwatch.GetTimestamp();
        _started = true;
    }

    /// <summary>Dispatches the calls that are due, on the calling thread. Returns how many were dispatched.</summary>
    public i32 Poll()
    {
        if (!_started) throw new InvalidOperationException("Call Start first.");
        var elapsed = Stopwatch.GetElapsedTime(_start);
        var dispatched = 0;
        while (!Completed && (!_realTime || DueAt(_toDispatch[Position]) <= elapsed))
        {
            Dispatch(_toDispatch[Position]);
            Position++;
            dispatched++;
        }

        return dispatched;
    }

    private void Dispatch(ReplayCall call)
    {
        if (!_implementations.TryGetValue(call.SystemSignature, out var registration)) return;
        try
        {
            // A copy: handlers may write into Span<T> views, and a replay can be started again.
            registration.Descriptor.Dispatch(registration.Implementation, Connections[call.Connection],
                call.MethodId, call.Payload.AsSpan().ToArray());
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Replayed call {Method} on {System} threw", registration.Descriptor.MethodIdToString(call.MethodId),
                registration.Descriptor.SystemType.Name);
        }
    }

    internal void AddSent(ReplayCall call) => _sent.Enqueue(call with { At = Stopwatch.GetElapsedTime(_start) });
}

/// <summary>
/// A recorded connection during replay: the caller handlers see. Proxies created from it (for example
/// <c>this.GetProxy&lt;T&gt;()</c> in a handler) send into <see cref="LinkReplay.Sent"/>.
/// </summary>
[ExcludeFromInterception]
public sealed class ReplayConnection(i32 index, string label, RpcSystemRegistry registry, ILogger logger)
    : IRpcContext, IStreamHandler
{
    private readonly ConcurrentDictionary<Type, IRpcSystem> _proxies = new();
    private readonly ConcurrentDictionary<Type, IRpcOutbound> _outbound = new();

    public i32 Index { get; } = index;
    public string Label { get; } = label;
    internal LinkReplay Replay { get; set; } = null!;

    public IStreamHandler StreamHandler => this;
    public ILogger Logger { get; } = logger;

    public T GetProxy<T>() where T : IRpcSystem
        => (T)_proxies.GetOrAdd(typeof(T), _ => registry.CreateProxy<T>(this));

    public IRpcOutbound GetStreamFor<T>() where T : IRpcSystem
        => _outbound.GetOrAdd(typeof(T), _ => new SinkOutbound(this, RpcSystemDescriptors.Get<T>().SystemSignature));

    public i64 SendBufferedBytes => 0;

    public void Poll(IRpcContext context)
    {
    }

    public void PollContinuously(IRpcContext context)
    {
    }

    public override string ToString() => $"Replayed connection {Index} ({Label})";

    private sealed class SinkOutbound(ReplayConnection connection, string systemSignature) : IRpcOutbound
    {
        public void WriteMessage(u16 methodId, scoped ref SerializedMessage message)
        {
            var payload = new u8[message.Length];
            var offset = 0;
            foreach (var memory in message)
            {
                memory.Span.CopyTo(payload.AsSpan(offset));
                offset += memory.Length;
            }

            connection.Replay.AddSent(new ReplayCall(TimeSpan.Zero, connection.Index, systemSignature, methodId, false, payload));
        }

        public void WriteMessages(ReadOnlySpan<RpcCall> calls)
        {
            foreach (ref readonly var call in calls)
            {
                connection.Replay.AddSent(new ReplayCall(TimeSpan.Zero, connection.Index, systemSignature, call.MethodId,
                    false, call.Payload.ToArray()));
            }
        }
    }
}
