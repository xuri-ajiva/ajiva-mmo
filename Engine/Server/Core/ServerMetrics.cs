using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Engine.Server.Core;

public enum TransactionOutcome
{
    /// <summary>Prepared and reported ready to the coordinator.</summary>
    Prepared,

    /// <summary>The preparation failed; the coordinator was told.</summary>
    Failed,

    /// <summary>The coordinator was gone when the preparation finished.</summary>
    Dropped,

    Aborted,

    /// <summary>Executed on the agreed tick.</summary>
    Executed,

    /// <summary>Executed after the agreed tick.</summary>
    Late,
}

/// <summary>
/// The <c>Ajiva.Server</c> meter of a worker: tick time per system, world lock waits, players and entities, chunk
/// updates and transactions. Everything is recorded from the tick thread.
/// </summary>
public sealed class ServerMetrics
{
    public const string MeterName = "Ajiva.Server";

    private readonly Histogram<f64> _systemTick;
    private readonly Histogram<f64> _worldLockWait;
    private readonly Counter<i64> _chunkUpdates;
    private readonly Counter<i64> _chunkUpdateBytes;
    private readonly Counter<i64> _playersBehind;
    private readonly Counter<i64> _transactions;
    private readonly Histogram<i64> _transactionLateTicks;
    private readonly Counter<i64> _handovers;
    private i64 _players;
    private i64 _entities;
    private f64 _tickSlip;
    private readonly Counter<f64> _tickTimeLost;

    public ServerMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _systemTick = meter.CreateHistogram<f64>("server.tick.system.duration", "s", "Time one system takes per tick.");
        _worldLockWait = meter.CreateHistogram<f64>("server.world_lock.wait", "s",
            "Time spent waiting for the world lock.");
        meter.CreateObservableGauge("server.players", () => Volatile.Read(ref _players), "{player}",
            "Players connected to the game port.");
        meter.CreateObservableGauge("server.entities", () => Volatile.Read(ref _entities), "{entity}",
            "Entities in this worker's world.");
        meter.CreateObservableGauge("server.tick.slip", () => Volatile.Read(ref _tickSlip), "s",
            "How far this worker's ticks are behind the cluster's, because it was overloaded.");
        _tickTimeLost = meter.CreateCounter<f64>("server.tick.time_lost", "s",
            "Time that ticks gave up on catching up with. More than nothing means the worker is overloaded.");
        _chunkUpdates = meter.CreateCounter<i64>("server.chunk_updates", "{call}",
            "Chunk update calls sent to players, one per player and dirty chunk.");
        _chunkUpdateBytes = meter.CreateCounter<i64>("server.chunk_update.bytes", "By",
            "Payload of the chunk updates sent, before framing.");
        _playersBehind = meter.CreateCounter<i64>("server.players_behind", "{player}",
            "Players left out of a tick's chunk updates because too much was still queued for them.");
        _transactions = meter.CreateCounter<i64>("server.transactions", "{transaction}",
            "Transaction steps by outcome.");
        _handovers = meter.CreateCounter<i64>("server.handovers", "{entity}",
            "Entities other workers offered to this one, by outcome.");
        _transactionLateTicks = meter.CreateHistogram<i64>("server.transaction.late_ticks", "{tick}",
            "Ticks a transaction executed after the agreed tick; 0 when on time.");
    }

    /// <summary>False while nobody listens, so callers can skip taking timestamps.</summary>
    public bool MeasuresSystemTicks => _systemTick.Enabled;

    public void SystemTicked(string system, i64 startedTimestamp)
        => _systemTick.Record(Stopwatch.GetElapsedTime(startedTimestamp).TotalSeconds,
            new KeyValuePair<string, object?>("system", system));

    public void WorldLockAcquired(i64 waitStartedTimestamp)
        => _worldLockWait.Record(Stopwatch.GetElapsedTime(waitStartedTimestamp).TotalSeconds);

    public void SetWorldSize(i64 players, i64 entities)
    {
        Volatile.Write(ref _players, players);
        Volatile.Write(ref _entities, entities);
    }

    /// <param name="lost">What it grew by since the last tick; it also shrinks again.</param>
    public void SetTickSlip(TimeSpan slip, TimeSpan lost)
    {
        Volatile.Write(ref _tickSlip, slip.TotalSeconds);
        if (lost > TimeSpan.Zero) _tickTimeLost.Add(lost.TotalSeconds);
    }

    /// <param name="bytes">Payload of all <paramref name="calls"/> together.</param>
    /// <param name="playersBehind">Players that were left out.</param>
    public void ChunkUpdatesSent(i64 calls, i64 bytes, i64 playersBehind)
    {
        if (playersBehind > 0) _playersBehind.Add(playersBehind);
        if (calls == 0) return;
        _chunkUpdates.Add(calls);
        _chunkUpdateBytes.Add(bytes);
    }

    /// <param name="outcome">"took", or why not.</param>
    public void Handover(string outcome) => _handovers.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Transaction(TransactionOutcome outcome)
        => _transactions.Add(1, new KeyValuePair<string, object?>("outcome", outcome switch
        {
            TransactionOutcome.Prepared => "prepared",
            TransactionOutcome.Failed => "failed",
            TransactionOutcome.Dropped => "dropped",
            TransactionOutcome.Aborted => "aborted",
            TransactionOutcome.Executed => "executed",
            TransactionOutcome.Late => "late",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
        }));

    public void TransactionExecuted(u64 lateTicks)
    {
        _transactionLateTicks.Record((i64)lateTicks);
        Transaction(lateTicks == 0 ? TransactionOutcome.Executed : TransactionOutcome.Late);
    }
}
