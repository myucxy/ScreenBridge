using System.Diagnostics;

namespace ScreenBridge;

// The prototype and the existing WinForms editor use the same input sequence and counters.
internal sealed class SplitUiMeasurements(long processEntry)
{
    internal const int Samples = 240;
    readonly List<double> updates = new(Samples);
    readonly List<double> frameIntervals = new(Samples);
    long firstFrame, previousFrame;
    double? idleWorkingSetMiB;

    internal static int[] SampleRatio(int index)
    {
        var phase = index % 96;
        var left = 640 + 12 * Math.Min(phase, 96 - phase);
        return SplitLayoutPresets.Normalize([left, 1920 - left]);
    }

    internal void Drawn()
    {
        var now = Stopwatch.GetTimestamp();
        if (firstFrame == 0) firstFrame = now;
        if (updates.Count == 0) return;
        if (previousFrame != 0) frameIntervals.Add(Stopwatch.GetElapsedTime(previousFrame, now).TotalMilliseconds);
        previousFrame = now;
    }

    internal void MeasureUpdate(Action update)
    {
        var start = Stopwatch.GetTimestamp();
        update();
        updates.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    internal void CaptureIdle()
    {
        using var process = Process.GetCurrentProcess();
        idleWorkingSetMiB = process.WorkingSet64 / 1048576d;
    }

    internal string Report(string renderer)
    {
        using var process = Process.GetCurrentProcess();
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            renderer,
            samples = updates.Count,
            observedRenderIntervals = frameIntervals.Count,
            firstFrameMs = firstFrame == 0 ? (double?)null : Stopwatch.GetElapsedTime(processEntry, firstFrame).TotalMilliseconds,
            updateP95Ms = Percentile(updates, .95),
            renderIntervalP95Ms = Percentile(frameIntervals, .95),
            idleWorkingSetMiB,
            workingSetAfterDragMiB = process.WorkingSet64 / 1048576d
        });
    }

    static double? Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return null;
        var ordered = values.Order().ToArray();
        return ordered[(int)Math.Ceiling(ordered.Length * percentile) - 1];
    }
}
