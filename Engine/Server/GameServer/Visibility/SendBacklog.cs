namespace Engine.Server.GameServer.Visibility;

/// <summary>
/// Decides when a player that reads slower than the server sends is left out of a tick. A left out player gets one
/// bigger update later, with only the newest state, instead of a growing queue of outdated ones.
/// </summary>
public sealed class SendBacklog
{
    /// <summary>
    /// How much may be queued, in seconds of updates. Data counts as queued until the transport is done with it, which
    /// takes at least a round trip, so this must be longer than one.
    /// </summary>
    private const f32 MaxSeconds = 0.5f;

    /// <summary>Never a backlog. Small updates come and go in bursts.</summary>
    private const i64 MinBytes = 64 * 1024;

    private const i64 Smoothing = 8;

    private i64 _averageBytes;

    /// <summary>Notes what one tick queued for the player.</summary>
    public void Sent(i64 bytes) => _averageBytes += (bytes - _averageBytes) / Smoothing;

    /// <param name="queuedBytes">What the connection still has to send.</param>
    /// <param name="tickSeconds">Time between two ticks.</param>
    public bool IsTooMuch(i64 queuedBytes, f32 tickSeconds) =>
        queuedBytes > MinBytes && queuedBytes > _averageBytes * f32.Max(MaxSeconds / tickSeconds, 1);
}
