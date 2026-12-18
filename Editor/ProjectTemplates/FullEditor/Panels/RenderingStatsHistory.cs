namespace BladeEditor;

internal readonly record struct RenderingStatsSummary(double Fps, double AverageMs, double P95Ms, double MaximumMs, uint DrawCalls, int Count);
internal readonly record struct RenderingGpuSample(double Milliseconds, long ReceivedAt);

internal sealed class RenderingStatsHistory
{
    private readonly Queue<(double IntervalMs, uint DrawCalls)> _samples = [];
    private double _durationMs;
    internal void Clear() { _samples.Clear(); _durationMs = 0; }
    internal void Add(double intervalMs, uint drawCalls)
    {
        if (!double.IsFinite(intervalMs) || intervalMs <= 0) return;
        _samples.Enqueue((intervalMs, drawCalls)); _durationMs += intervalMs;
        while (_samples.Count > 1 && (_durationMs - _samples.Peek().IntervalMs >= 2000 || _samples.Count > 8192))
            _durationMs -= _samples.Dequeue().IntervalMs;
    }
    internal RenderingStatsSummary? Summarize()
    {
        if (_samples.Count == 0) return null;
        var intervals = _samples.Select(sample => sample.IntervalMs).Order().ToArray();
        return new(_samples.Count * 1000 / _durationMs, _durationMs / _samples.Count,
            intervals[(int)Math.Ceiling(intervals.Length * 0.95) - 1], intervals[^1], _samples.Last().DrawCalls, _samples.Count);
    }
}
