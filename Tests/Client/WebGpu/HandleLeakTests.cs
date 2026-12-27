using Engine.Client.WebGpu;
using WebGpuSharp;
using Xunit;

namespace Tests.Client.WebGpu;

public sealed class HandleLeakTests
{
    /// <summary>
    /// D3D12 has room for about 131,000 bind groups at a time and then loses the device. Editors and clients that run
    /// for hours make far more, so a disposed one must be gone.
    /// </summary>
    [Fact]
    public async Task Disposed_bind_groups_make_room_for_new_ones()
    {
        const int count = 140_000;
        const uint textures = 16; // With the buffer more than 16 descriptors, for which D3D12 sets 32 aside.
        const ulong size = 256;
        var logger = new ListLogger<GpuContext>();
        using var context = await DeviceThreadingTests.CreateMultiThreadedContextAsync(logger);
        var device = context.Device;
        using var buffer = device.CreateBuffer(new BufferDescriptor { Usage = BufferUsage.Uniform, Size = size });
        using var texture = device.CreateTexture(new TextureDescriptor
        {
            Size = new Extent3D(1, 1, 1), Format = TextureFormat.RGBA8Unorm, Usage = TextureUsage.TextureBinding,
        });
        using var view = texture.CreateView();
        using var layout = device.CreateBindGroupLayout(new BindGroupLayoutDescriptor
        {
            Entries =
            [
                new BindGroupLayoutEntry
                {
                    Binding = textures, Visibility = ShaderStage.Compute,
                    Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform },
                },
                .. Enumerable.Range(0, (int)textures).Select(i => new BindGroupLayoutEntry
                {
                    Binding = (uint)i, Visibility = ShaderStage.Compute,
                    Texture = new TextureBindingLayout { SampleType = TextureSampleType.Float },
                }),
            ],
        });
        BindGroupEntry[] entries =
        [
            new() { Binding = textures, Buffer = buffer, Size = size },
            .. Enumerable.Range(0, (int)textures).Select(i => new BindGroupEntry { Binding = (uint)i, TextureView = view }),
        ];

        for (var i = 0; i < count && !context.IsLost; i++)
        {
            using var group = device.CreateBindGroup(new BindGroupDescriptor { Layout = layout, Entries = entries });
        }

        await context.Queue.OnSubmittedWorkDoneAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.False(context.IsLost);
    }
}
