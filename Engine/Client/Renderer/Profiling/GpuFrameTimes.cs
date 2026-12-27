namespace Engine.Client.Renderer.Profiling;

/// <summary>Where the GPU time of one frame went, in milliseconds.</summary>
/// <param name="Passes">Time inside the passes of each label, in the order the labels first ran.</param>
/// <param name="InPasses">Time in which at least one pass ran; compare techniques by this.</param>
/// <param name="Frame">From the start of the first pass to the end of the last, so waiting before the first pass is not
/// in it.</param>
public sealed record GpuFrameTimes(IReadOnlyList<(string Label, double Milliseconds)> Passes, double InPasses,
    double Frame)
{
    /// <summary>
    /// Time inside the frame but in no pass: copies, barriers, and above all the GPU waiting for the CPU's next
    /// submission.
    /// </summary>
    public double BetweenPasses => Frame - InPasses;

    /// <param name="labels">One label per pass, in submission order; passes sharing a label are summed.</param>
    /// <param name="ticks">Each pass's begin and end timestamp in turn, in nanoseconds.</param>
    internal static GpuFrameTimes From(ReadOnlySpan<string> labels, ReadOnlySpan<u64> ticks)
    {
        if (labels.IsEmpty) return new GpuFrameTimes([], 0, 0);

        var passes = new List<(string Label, double Milliseconds)>();
        var coveredUntil = ticks[0];
        var covered = 0ul;
        for (var i = 0; i < labels.Length; i++)
        {
            var begin = ticks[2 * i];
            // Rounded timestamps can put the end of a tiny pass before its begin.
            var end = Math.Max(begin, ticks[2 * i + 1]);

            var label = labels[i];
            var milliseconds = Milliseconds(end - begin);
            var known = passes.FindIndex(pass => pass.Label == label);
            if (known < 0) passes.Add((label, milliseconds));
            else passes[known] = (label, passes[known].Milliseconds + milliseconds);

            // The GPU may overlap neighbouring passes; time both of them cover counts once here.
            if (end <= coveredUntil) continue;
            covered += end - Math.Max(begin, coveredUntil);
            coveredUntil = end;
        }

        return new GpuFrameTimes(passes, Milliseconds(covered), Milliseconds(coveredUntil - ticks[0]));

        static double Milliseconds(u64 nanoseconds) => nanoseconds / 1e6;
    }
}
