using Engine.Client.WebGpu;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WebGpuSharp;
using WebGpuSharp.Marshalling;
using Xunit;

namespace Tests.Client.WebGpu;

public sealed class DeviceLossTests
{
    [Fact]
    public async Task Loss_IsReportedInsideTheCallThatCausedIt()
    {
        var logger = new ListLogger<GpuContext>();
        GpuContext context;
        try
        {
            context = await GpuContext.CreateAsync(new GpuOptions { BreakOnGpuError = false }, logger,
                cancellationToken: TestContext.Current.CancellationToken);
        }
        catch (GpuUnavailableException e)
        {
            Assert.Skip($"No Dawn adapter: {e.Message}");
            throw;
        }

        using (context)
        {
            LoseDevice(context.Device);

            Assert.True(context.IsLost);
            var report = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Critical).Message;
            TestContext.Current.TestOutputHelper?.WriteLine(report);
            Assert.Contains("lost for a test", report);
            Assert.Contains(nameof(LoseDevice), report);
            Assert.Contains("WebGPU objects:", report);
            if (OperatingSystem.IsWindows()) Assert.Contains("Video memory:", report);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void LoseDevice(Device device)
    {
        fixed (byte* message = "lost for a test"u8)
        {
            ForceLoss((nuint)WebGPUMarshal.GetHandle(device), DeviceLostReason.Unknown,
                new StringView { Data = message, Length = 15 });
        }
    }

    private unsafe struct StringView
    {
        public byte* Data;
        public nuint Length;
    }

    // Only for tests, so WebGPUSharp has no binding for it.
    [DllImport("webgpu_dawn", EntryPoint = "wgpuDeviceForceLoss", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ForceLoss(nuint device, DeviceLostReason reason, StringView message);
}
