using Engine.Server.Core.Rpc;

namespace Engine.Server.Core.Management.Transactions;

/// <summary>
/// Work that several workers prepare on their own and then execute on the same tick. The owning system decides the
/// ticks; a transaction only prepares and executes.
/// </summary>
public interface IServerTransaction
{
    public TransactionId Id { get; }

    /// <summary>
    /// Load everything <see cref="Execute"/> needs. Runs off the tick thread and must not touch the world. A fault
    /// fails the transaction; its message is reported to whoever requested it.
    /// </summary>
    public Task PrepareAsync(CancellationToken cancellationToken);

    /// <summary>Called on the tick thread, without the world lock, at the agreed tick. Should do minimal work.</summary>
    public void Execute(u64 currentTick);
}
