using Engine.Client.WebGpu;
using WebGpuSharp;
using Xunit;
using Buffer = WebGpuSharp.Buffer;

namespace Tests.Client.WebGpu;

public sealed class DeviceThreadingTests
{
    [Fact]
    public async Task MultiThreadedDeviceFeatures_AreGrantedOnNativeDawn()
    {
        using var context = await CreateMultiThreadedContextAsync(new ListLogger<GpuContext>());
        Assert.True((bool)context.Device.HasFeature(DawnFeatures.ImplicitDeviceSynchronization));
    }

    // Loader threads write buffers while the render thread records and submits. With implicit device synchronization
    // this must neither crash nor produce validation errors.
    [Fact]
    public async Task ConcurrentQueueWrites_WhileRecording_ProduceNoErrors()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var logger = new ListLogger<GpuContext>();
        using var context = await CreateMultiThreadedContextAsync(logger);
        var device = context.Device;
        var queue = context.Queue;

        const int writers = 4;
        const int writesPerWriter = 200;
        const ulong size = 256;
        var targets = new Buffer[writers];
        for (var i = 0; i < writers; i++)
            targets[i] = device.CreateBuffer(new BufferDescriptor
            {
                Usage = BufferUsage.CopyDst | BufferUsage.CopySrc, Size = size
            });
        using var copyTarget = device.CreateBuffer(new BufferDescriptor { Usage = BufferUsage.CopyDst, Size = size });

        try
        {
            var writes = Enumerable.Range(0, writers).Select(writer => Task.Run(() =>
            {
                Span<uint> data = stackalloc uint[(int)(size / sizeof(uint))];
                for (var i = 0; i < writesPerWriter; i++)
                {
                    data.Fill((uint)i);
                    queue.WriteBuffer(targets[writer], 0, (ReadOnlySpan<uint>)data);
                }
            }, cancellationToken)).ToArray();

            while (!Task.WhenAll(writes).IsCompleted)
            {
                using var commands = device.CreateCommandEncoder();
                foreach (var target in targets)
                    commands.CopyBufferToBuffer(target, 0, copyTarget, 0, size);
                commands.FinishAndSubmit(queue);
            }

            await Task.WhenAll(writes);
            await queue.OnSubmittedWorkDoneAsync().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        finally
        {
            foreach (var target in targets)
            {
                target.Destroy();
                target.Dispose();
            }
        }

        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.False(context.IsLost);
    }

    [Fact]
    public async Task RetiredBuffer_IsReleasedOnFlush()
    {
        using var context = await CreateMultiThreadedContextAsync(new ListLogger<GpuContext>());
        var retireQueue = new GpuRetireQueue(new ListLogger<GpuRetireQueue>());
        var buffer = context.Device.CreateBuffer(new BufferDescriptor { Usage = BufferUsage.CopyDst, Size = 16 });

        retireQueue.Retire(buffer);
        Assert.False(buffer.IsDisposed);

        Assert.Equal(1, retireQueue.Flush());
        Assert.True(buffer.IsDisposed);
    }

    internal static async Task<GpuContext> CreateMultiThreadedContextAsync(ListLogger<GpuContext> logger)
    {
        try
        {
            return await GpuContext.CreateAsync(new GpuOptions { BreakOnGpuError = false }, logger,
                DawnFeatures.ForMultiThreadedDevice, TestContext.Current.CancellationToken);
        }
        catch (GpuUnavailableException e)
        {
            Assert.Skip($"No Dawn adapter with the multi-threaded device features: {e.Message}");
            throw;
        }
    }
}
