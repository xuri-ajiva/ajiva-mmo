using Engine.Server.Core.Assets;
using Xunit;

namespace Tests.Common.Assets;

public sealed class StoreLockTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ajiva-lock-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_second_writer_is_told_who_holds_the_store_until_it_is_released()
    {
        using (StoreLock.Acquire(_folder, "asset server"))
        {
            var error = Assert.Throws<StoreLockedException>(() => StoreLock.Acquire(_folder, "cook"));
            Assert.Contains("asset server", error.Message);
            Assert.Contains($"process {Environment.ProcessId}", error.Message);
        }

        using var again = StoreLock.Acquire(_folder, "cook");
    }
}
