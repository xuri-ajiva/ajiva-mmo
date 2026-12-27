using Engine.Client.WebGpu;
using Xunit;

namespace Tests.Client.WebGpu;

/// <summary>The pacing rules of <see cref="GpuUploadQueue"/>; the uploads are plain functions, no GPU needed.</summary>
public sealed class GpuUploadQueueTests
{
    private readonly GpuUploadQueue _queue = new();
    private readonly List<string> _ran = [];

    private Task<string> Upload(string name, u64 bytes = 1) =>
        _queue.Upload(name, bytes, () => Run(name), TestContext.Current.CancellationToken);

    private string Run(string name)
    {
        _ran.Add(name);
        return name;
    }

    [Fact]
    public async Task Frame_stage_uploads_wait_for_the_frame_and_keep_their_order()
    {
        var a = Upload("a", 10);
        var b = Upload("b", 20);

        Assert.Empty(_ran);
        Assert.Equal(new UploadFrame(2, 30, 0), _queue.RunFrame() with { Milliseconds = 0 });
        Assert.Equal(["a", "b"], _ran);
        Assert.Equal("b", await b);
        Assert.Equal("a", await a);
    }

    [Fact]
    public void The_upload_limit_spreads_uploads_over_frames()
    {
        _queue.MaxUploadsPerFrame = 1;
        _ = Upload("a");
        _ = Upload("b");

        Assert.Equal(1, _queue.RunFrame().Uploads);
        Assert.Equal(1, _queue.PendingCount);
        Assert.Equal(1, _queue.RunFrame().Uploads);
        Assert.True(_queue.RunFrame().IsEmpty);
    }

    [Fact]
    public void An_upload_over_the_byte_limit_runs_alone_in_its_frame()
    {
        _queue.MaxBytesPerFrame = 100;
        _ = Upload("big", 500);
        _ = Upload("small", 10);

        Assert.Equal(500ul, _queue.RunFrame().Bytes);
        Assert.Equal(10ul, _queue.RunFrame().Bytes);
    }

    [Fact]
    public void Held_uploads_run_only_when_stepped_or_released()
    {
        _queue.Paused = true;
        _queue.MaxUploadsPerFrame = 1;
        _ = Upload("a");
        _ = Upload("b");
        _ = Upload("c");

        Assert.True(_queue.RunFrame().IsEmpty);
        _queue.StepOnce = true;
        Assert.Equal(1, _queue.RunFrame().Uploads);
        Assert.True(_queue.RunFrame().IsEmpty);

        _queue.Paused = false;
        _queue.MaxUploadsPerFrame = 0;
        Assert.Equal(2, _queue.RunFrame().Uploads);
        Assert.Equal(["a", "b", "c"], _ran);
    }

    [Fact]
    public async Task Immediate_uploads_run_inline_and_count_toward_the_next_frame()
    {
        _queue.Pacing = UploadPacing.Immediate;

        var result = Upload("a", 64);

        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal("a", await result);
        var frame = _queue.RunFrame();
        Assert.Equal((1, 64ul), (frame.Uploads, frame.Bytes));
        Assert.True(_queue.RunFrame().IsEmpty);
    }

    [Fact]
    public async Task Immediate_uploads_queue_behind_held_ones()
    {
        _queue.Paused = true;
        _ = Upload("held");
        _queue.Pacing = UploadPacing.Immediate;
        _queue.Paused = false;

        var later = Upload("later");

        Assert.False(later.IsCompleted);
        _queue.RunFrame();
        Assert.Equal(["held", "later"], _ran);
        Assert.Equal("later", await later);
    }

    [Fact]
    public async Task Cancelled_uploads_are_skipped_and_not_counted()
    {
        using var cancel = new CancellationTokenSource();
        var skipped = _queue.Upload("skipped", 100, () => Run("skipped"), cancel.Token);
        _ = Upload("kept", 1);
        await cancel.CancelAsync();

        Assert.Equal(new UploadFrame(1, 1, 0), _queue.RunFrame() with { Milliseconds = 0 });
        Assert.True(skipped.IsCanceled);
        Assert.Equal(["kept"], _ran);
    }

    [Fact]
    public async Task A_failing_upload_fails_its_task_only()
    {
        var failing = _queue.Upload<string>("failing", 1, () => throw new InvalidOperationException("boom"),
            TestContext.Current.CancellationToken);
        var next = Upload("next");

        _queue.RunFrame();

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        Assert.Equal("next", await next);
    }

    [Fact]
    public void Dispose_cancels_what_is_still_queued()
    {
        var pending = Upload("a");

        _queue.Dispose();

        Assert.True(pending.IsCanceled);
        // Upload throws before it returns a task, so this is a synchronous throw.
        Assert.IsType<ObjectDisposedException>(Record.Exception(() => { _ = Upload("late"); }));
    }
}
