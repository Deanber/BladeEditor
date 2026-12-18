using System.Diagnostics;
using System.Globalization;
using BladeEditor.EditorUI;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private enum StatsGeometryScope { All, Scene, Game }
    private StatsGeometryScope _statsScope;
    private readonly RenderingStatsHistory _statsHistory = new();
    private RenderFrameTiming? _statsTiming;
    private RenderingGpuSample? _statsGpu, _statsSceneGpu, _statsGameGpu;
    private long _statsReceivedAt, _statsRefresh, _lastEditorRender;
    private ulong _statsBinding;

    private static string StatsScopeLabel(StatsGeometryScope scope) => scope == StatsGeometryScope.All ? "All visible viewports" : scope.ToString();

    private void ResetRenderingStats()
    {
        _statsHistory.Clear();
        _statsTiming = null;
        _statsGpu = _statsSceneGpu = _statsGameGpu = null;
        _statsReceivedAt = _statsRefresh = 0;
        _dirty = true;
    }

    private void AddRenderingSample(RenderFrameTiming timing)
    {
        if (_statsTiming is { } previous && previous.FrameSequence == timing.FrameSequence) return;
        if (_statsTiming == null) _statsHistory.Clear();
        _statsTiming = timing;
        _statsReceivedAt = Stopwatch.GetTimestamp();
        _statsHistory.Add(timing.FrameIntervalMs, timing.DrawCallCount);
        if (timing.GpuSampleCount != 0) _statsGpu = new(timing.GpuMs, _statsReceivedAt);
        if (timing.SceneGpuSampleCount != 0) _statsSceneGpu = new(timing.SceneGpuMs, _statsReceivedAt);
        if (timing.GameGpuSampleCount != 0) _statsGameGpu = new(timing.GameGpuMs, _statsReceivedAt);
    }

    private void ObserveStatsWindow(ulong binding, RenderFrameTiming timing)
    {
        if (_statsBinding != binding)
        {
            ResetRenderingStats();
            _statsBinding = binding;
        }
        AddRenderingSample(timing);
    }

    private void TickRenderingStats()
    {
        if (Stopwatch.GetElapsedTime(_statsRefresh) < TimeSpan.FromMilliseconds(250) ||
            FindDockPanel("stats")?.Group.SelectedTab != "stats") return;
        _statsRefresh = Stopwatch.GetTimestamp();
        _dirty = true;
    }

    private string StatsStatus() => !_renderer.IsConnected ? "Renderer disconnected."
        : _statsReceivedAt == 0 ? "Waiting for frame data…"
        : _play.State == EditorPlayState.Paused ? "Paused · last rendered frames."
        : Stopwatch.GetElapsedTime(_statsReceivedAt).TotalSeconds > 2 ? "No recent frame · showing the last samples."
        : _play.State + (_statsBinding == _mainSurface.Viewport ? " · main window." : " · Game window.");

    private readonly record struct StatsRow(string Label, string? Value = null, bool Scope = false);

    private StatsRow[] RenderingStatsRows()
    {
        var summary = _statsHistory.Summarize();
        var frame = _statsTiming;
        var producer = _renderer.LatestRuntimeFrameMetrics;
        var editor = _renderer.LatestEditorFrameMetrics;
        ulong? draws = _statsScope == StatsGeometryScope.All ? frame?.DrawCallCount ?? summary?.DrawCalls : null;
        ulong? batches = null, vertices = null, triangles = null, instances = null, indices = null, dispatches = null;
        if (frame is { GeometryValid: true } geometry)
        {
            draws = Choose(geometry.DrawCallCount, geometry.SceneDrawCallCount, geometry.GameDrawCallCount);
            if (geometry.InstancedBatchesValid)
                batches = Choose(geometry.BatchCount, geometry.SceneBatchCount, geometry.GameBatchCount);
            vertices = Choose(geometry.VertexCount, geometry.SceneVertexCount, geometry.GameVertexCount);
            triangles = Choose(geometry.TriangleCount, geometry.SceneTriangleCount, geometry.GameTriangleCount);
            if (_statsScope == StatsGeometryScope.All)
                (instances, indices, dispatches) = (geometry.InstanceCount, geometry.IndexCount, geometry.DispatchCount);
        }

        return
        [
            new(StatsStatus()),
            new("Frame cadence · rolling 2 seconds"),
            Metric("Renderer FPS", summary?.Fps.ToString("0.0", CultureInfo.CurrentCulture)),
            Metric("Frame interval · average", Ms(summary?.AverageMs)),
            Metric("Frame interval · p95", Ms(summary?.P95Ms)),
            Metric("Frame interval · maximum", Ms(summary?.MaximumMs)),
            Metric("Frame samples", Count((ulong?)summary?.Count)),
            new("Editor CPU · latest frame"),
            Metric("Editor frame interval", Ms(editor?.FrameIntervalMilliseconds)),
            Metric("Editor pipeline", Ms(editor?.CpuMilliseconds)),
            Metric("Editor dispatcher delay", Ms(editor?.DispatchLatencyMilliseconds)),
            Metric("Editor lifecycle", Ms(editor?.LifecycleMilliseconds)),
            Metric("Scene tools", Ms(editor?.ToolsMilliseconds)),
            Metric("Editor publish", Ms(editor?.PublishMilliseconds)),
            Metric("Allocated per editor frame", Bytes(editor?.AllocatedBytes)),
            new("Game producer · latest frame"),
            Metric("Producer frame interval", Ms(producer?.FrameIntervalMilliseconds)),
            Metric("Game producer CPU", Ms(producer?.CpuMilliseconds)),
            Metric("Render consumer wait", Ms(producer?.ConsumerWaitMilliseconds)),
            Metric("Requested frame rate", producer?.TargetFrameRate is 0 ? "Unlimited" :
                producer?.TargetFrameRate is { } rate ? rate.ToString("N0", CultureInfo.CurrentCulture) + " FPS" : null),
            Metric("Allocated per producer frame", Bytes(producer?.AllocatedBytes)),
            new("Native CPU · latest frame"),
            Metric("Native render total", Ms(frame?.CpuRenderMs)),
            Metric("Command recording", Ms(frame?.CpuRecordMs)),
            Metric("Submission / fence wait", Ms(frame?.CpuSubmitWaitMs)),
            Metric("Present", Ms(frame?.CpuPresentMs)),
            Metric("Resource wait", Ms(frame?.CpuResourceWaitMs)),
            Metric("Scene viewport total", Ms(frame?.SceneCpuMs)),
            Metric("Game viewport total", Ms(frame?.GameCpuMs)),
            new("GPU · completed timestamp samples"),
            Metric("All visible viewports", Gpu(_statsGpu)),
            Metric("Scene viewport", Gpu(_statsSceneGpu)),
            Metric("Game viewport", Gpu(_statsGameGpu)),
            new("Geometry · current submitted frame"),
            new(StatsScopeLabel(_statsScope), Scope: true),
            Metric("Draw Calls", Count(draws)),
            Metric("Instanced Batches", Count(batches)),
            Metric("Vertices", Count(vertices)),
            Metric("Triangles", Count(triangles)),
            Metric("Instances", Count(instances)),
            Metric("Indices", Count(indices)),
            Metric("Compute dispatches", Count(dispatches))
        ];

        ulong Choose(ulong all, ulong scene, ulong game) => _statsScope switch
        {
            StatsGeometryScope.Scene => scene, StatsGeometryScope.Game => game, _ => all
        };
        string? Gpu(RenderingGpuSample? sample) => sample is { } completed
            ? Ms(completed.Milliseconds) + (Stopwatch.GetElapsedTime(completed.ReceivedAt).TotalSeconds > 2
                ? " · last sample" : " · completed") : null;
        static StatsRow Metric(string label, string? value) => new(label, value ?? "Unavailable");
        static string? Count(ulong? value) => value?.ToString("N0", CultureInfo.CurrentCulture);
        static string? Bytes(long? value) => value == null ? null : value.Value.ToString("N0", CultureInfo.CurrentCulture) + " B";
        static string? Ms(double? value) => value is { } number && double.IsFinite(number) && number >= 0
            ? number.ToString("0.00", CultureInfo.CurrentCulture) + " ms" : null;
    }

    private void DrawStats(float x, float y, float width, int offset)
    {
        const float rowHeight = 23;
        var rows = RenderingStatsRows();
        int visible = Math.Max(1, (int)(((_panelClip?.Bottom ?? y) - y) / rowHeight));
        _panelScroll["stats"] = offset = Math.Clamp(offset, 0, Math.Max(0, rows.Length - visible));
        foreach (var row in rows.Skip(offset).Take(visible))
        {
            if (row.Scope)
            {
                var bounds = new DockRect(x + 6, y, Math.Min(width - 12, 190), rowHeight);
                DrawBox(bounds, Theme.Control, Theme.Divider);
                Text(bounds.X + 8, y, bounds.W - 28, rowHeight, row.Label, Ink, Theme.Font);
                DrawDisclosureTriangle(new(bounds.Right - 19, y, 16, rowHeight), down: true, Ink);
                _buttonCursorBounds.Add(bounds);
                _hit.Add((bounds.X, bounds.Y, bounds.W, bounds.H, () => OpenViewportMenu(bounds, menu =>
                {
                    foreach (var scope in Enum.GetValues<StatsGeometryScope>())
                        menu.Register(ViewportMenuPath + "/" + StatsScopeLabel(scope), () => _statsScope = scope,
                            isChecked: () => _statsScope == scope);
                })));
            }
            else if (row.Value is { } value)
            {
                float valueWidth = Math.Clamp(_window.MeasureTextWidth(value, Theme.Font) + 6, 0, width * 0.46f);
                Text(x + 8, y, width - valueWidth - 22, rowHeight, row.Label, Secondary, Theme.Font);
                Text(x + width - valueWidth - 8, y, valueWidth, rowHeight, value, Ink, Theme.Font);
            }
            else
            {
                Fill(x, y + 1, width, rowHeight - 2, Theme.Control);
                Text(x + 6, y, width - 12, rowHeight, row.Label, Ink, Theme.Font);
            }
            y += rowHeight;
        }
    }
}
