using Engine.Server.GameServer.Visibility;
using Xunit;

namespace Tests.Server;

public sealed class SendBacklogTests
{
    private const i64 Update = 40_000;
    private readonly SendBacklog _backlog = new();

    public SendBacklogTests()
    {
        for (var i = 0; i < 100; i++) _backlog.Sent(Update);
    }

    [Theory]
    [InlineData(0.1f, 5)]
    [InlineData(0.02f, 25)]
    public void Half_a_second_of_updates_may_be_queued(f32 tickSeconds, i32 updates)
    {
        Assert.False(_backlog.IsTooMuch((updates - 1) * Update, tickSeconds));
        Assert.True(_backlog.IsTooMuch((updates + 1) * Update, tickSeconds));
    }

    [Fact]
    public void One_update_may_always_be_queued() => Assert.False(_backlog.IsTooMuch(Update, 2));

    [Fact]
    public void A_little_is_never_too_much()
    {
        var idle = new SendBacklog();
        Assert.False(idle.IsTooMuch(60_000, 0.1f));
        Assert.True(idle.IsTooMuch(100_000, 0.1f));
    }

    /// <summary>The average follows the size of the updates, so a player in a dense place isn't left out for good.</summary>
    [Fact]
    public void Bigger_updates_allow_a_bigger_queue()
    {
        Assert.True(_backlog.IsTooMuch(20 * Update, 0.1f));
        for (var i = 0; i < 20; i++) _backlog.Sent(10 * Update);
        Assert.False(_backlog.IsTooMuch(20 * Update, 0.1f));
    }
}
