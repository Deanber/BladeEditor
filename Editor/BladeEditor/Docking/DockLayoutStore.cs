using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BladeEditor;

internal sealed record DockWindowBounds(double Left, double Top, double Width, double Height, bool ScreenPixels = false);

internal sealed record DockFloatingLayout(DockTree Tree, DockWindowBounds Bounds);

internal sealed record DockLayout(DockTree Main, IReadOnlyList<DockFloatingLayout> Floating)
{
    public DockLayout Copy() => new(
        Main.Copy(),
        Floating.Select(window => new DockFloatingLayout(window.Tree.Copy(), window.Bounds)).ToArray());
}

internal sealed class DockLayoutState
{
    internal static IReadOnlyList<int> ScalePresets { get; } = Array.AsReadOnly(new[] { 80, 90, 100, 110, 125, 150 });

    public int UiScalePercent { get; set; } = 100;
    public bool AdaptiveDefault { get; set; }
    public DockLayout? Current { get; set; }
    public Dictionary<string, DockLayout> Named { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class DockLayoutStore
{
    private const int Version = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly string _path;

    public DockLayoutStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BladeEngine", "Editor", "dock-layouts.json"));
    }

    public DockLayoutState Load(IEnumerable<string> knownPanelIds)
    {
        var state = new DockLayoutState();
        if (!File.Exists(_path))
            return state;

        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var file = JsonSerializer.Deserialize<LayoutFile>(stream, JsonOptions);
            if (file?.Version != Version)
                return state;

            var knownIds = new HashSet<string>(knownPanelIds, StringComparer.Ordinal);
            if (DockLayoutState.ScalePresets.Contains(file.UiScalePercent))
                state.UiScalePercent = file.UiScalePercent;
            state.Current = RestoreLayout(file.Current, knownIds);
            state.AdaptiveDefault = file.AdaptiveDefault && state.Current is { Floating.Count: 0 };
            if (file.Named != null)
            {
                foreach (var (name, data) in file.Named)
                {
                    if (!string.IsNullOrWhiteSpace(name) && RestoreLayout(data, knownIds) is { } layout)
                        state.Named.TryAdd(name.Trim(), layout);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"[DockLayoutStore] Could not load the dock layout: {exception.Message}");
        }

        return state;
    }

    public bool TrySave(DockLayoutState state)
    {
        string temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var file = new LayoutFile
            {
                Version = Version,
                UiScalePercent = state.UiScalePercent,
                AdaptiveDefault = state.AdaptiveDefault,
                Current = state.Current == null ? null : CaptureLayout(state.Current),
                Named = state.Named.ToDictionary(pair => pair.Key, pair => (LayoutData?)CaptureLayout(pair.Value))
            };
            using (var stream = File.Create(temporaryPath))
                JsonSerializer.Serialize(stream, file, JsonOptions);

            File.Move(temporaryPath, _path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"[DockLayoutStore] Could not save the dock layout: {exception.Message}");
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"[DockLayoutStore] Could not remove the temporary layout: {cleanupError.Message}");
            }
            return false;
        }
    }

    private static DockLayout? RestoreLayout(LayoutData? data, HashSet<string> knownIds)
    {
        if (data?.Main == null)
            return null;

        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var main = RestoreNode(data.Main, knownIds, usedIds) ?? new DockGroup();
        var floating = new List<DockFloatingLayout>();
        foreach (var window in data.Floating ?? [])
        {
            if (RestoreNode(window?.Root, knownIds, usedIds) is { } root)
                floating.Add(new DockFloatingLayout(new DockTree(root), NormalizeBounds(window?.Bounds)));
        }
        return new DockLayout(new DockTree(main), floating);
    }

    private static DockNode? RestoreNode(NodeData? data, HashSet<string> knownIds, HashSet<string> usedIds)
    {
        if (data?.Tabs is { } panelIds)
        {
            var tabs = panelIds.OfType<string>()
                .Where(id => !string.IsNullOrWhiteSpace(id) && knownIds.Contains(id) && usedIds.Add(id))
                .ToArray();
            return tabs.Length == 0 ? null : new DockGroup(tabs, data.SelectedTab, data.LockedTabs?.OfType<string>());
        }

        SplitDirection? direction = data?.Direction switch
        {
            "horizontal" => SplitDirection.Horizontal,
            "vertical" => SplitDirection.Vertical,
            _ => null
        };
        if (data == null || direction == null)
            return null;

        var first = RestoreNode(data.First, knownIds, usedIds);
        var second = RestoreNode(data.Second, knownIds, usedIds);
        return first == null || second == null
            ? first ?? second
            : new DockSplit(direction.Value, first, second, data.Ratio ?? 0.5);
    }

    private static LayoutData CaptureLayout(DockLayout layout) => new()
    {
        Main = CaptureNode(layout.Main.Root),
        Floating = layout.Floating.Select(window => new FloatingData
        {
            Root = CaptureNode(window.Tree.Root),
            Bounds = NormalizeBounds(window.Bounds)
        }).ToArray()
    };

    private static NodeData CaptureNode(DockNode node) => node switch
    {
        DockGroup group => CaptureGroup(group),
        DockSplit split => new NodeData
        {
            Direction = split.Direction == SplitDirection.Horizontal ? "horizontal" : "vertical",
            Ratio = split.Ratio,
            First = CaptureNode(split.First),
            Second = CaptureNode(split.Second)
        },
        _ => throw new InvalidOperationException("Unknown dock layout node.")
    };

    private static NodeData CaptureGroup(DockGroup group)
    {
        var locked = group.Tabs.Where(group.IsLocked).ToArray();
        return new() { Tabs = group.Tabs.ToArray(), SelectedTab = group.SelectedTab, LockedTabs = locked.Length == 0 ? null : locked };
    }

    private static DockWindowBounds NormalizeBounds(DockWindowBounds? bounds)
    {
        if (bounds != null &&
            bounds.Left >= int.MinValue && bounds.Top >= int.MinValue &&
            bounds.Width is >= 1 and <= int.MaxValue && bounds.Height is >= 1 and <= int.MaxValue &&
            bounds.Left + bounds.Width <= int.MaxValue && bounds.Top + bounds.Height <= int.MaxValue)
            return bounds;

        return new DockWindowBounds(0, 0, 480, 360);
    }

    private sealed class LayoutFile
    {
        public int Version { get; set; }
        public int UiScalePercent { get; set; }
        public bool AdaptiveDefault { get; set; }
        public LayoutData? Current { get; set; }
        public Dictionary<string, LayoutData?>? Named { get; set; }
    }

    private sealed class LayoutData
    {
        public NodeData? Main { get; set; }
        public FloatingData?[]? Floating { get; set; }
    }

    private sealed class FloatingData
    {
        public NodeData? Root { get; set; }
        public DockWindowBounds? Bounds { get; set; }
    }

    private sealed class NodeData
    {
        public string?[]? Tabs { get; set; }
        public string? SelectedTab { get; set; }
        public string?[]? LockedTabs { get; set; }
        public string? Direction { get; set; }
        public double? Ratio { get; set; }
        public NodeData? First { get; set; }
        public NodeData? Second { get; set; }
    }
}
