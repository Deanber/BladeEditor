namespace BladeEditor;

/// <summary>Place an Editor panel as a tab or beside another panel.</summary>
public enum DockPosition
{
    Tab,
    Left,
    Right,
    Top,
    Bottom
}

internal enum SplitDirection
{
    Horizontal,
    Vertical
}

internal abstract class DockNode;

internal sealed class DockGroup : DockNode
{
    private readonly List<string> _tabs;
    private readonly HashSet<string> _lockedTabs = new(StringComparer.Ordinal);

    public DockGroup(IEnumerable<string>? tabs = null, string? selectedTab = null, IEnumerable<string>? lockedTabs = null)
    {
        _tabs = tabs?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList() ?? [];
        Tabs = _tabs.AsReadOnly();
        SelectedTab = selectedTab != null && IndexOf(selectedTab) >= 0 ? selectedTab : _tabs.FirstOrDefault();
        if (lockedTabs != null) _lockedTabs.UnionWith(lockedTabs.Where(_tabs.Contains));
    }

    public IReadOnlyList<string> Tabs { get; }
    public string? SelectedTab { get; private set; }

    public int IndexOf(string id) => _tabs.IndexOf(id);
    public bool IsLocked(string id) => _lockedTabs.Contains(id);

    public void SetLocked(string id, bool locked)
    {
        if (!locked) _lockedTabs.Remove(id);
        else if (IndexOf(id) >= 0) _lockedTabs.Add(id);
    }

    public void Select(string id)
    {
        if (IndexOf(id) >= 0)
            SelectedTab = id;
    }

    // The insertion slot refers to the tab strip before the tab is removed.
    public void Insert(int index, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        index = Math.Clamp(index, 0, _tabs.Count);
        int oldIndex = IndexOf(id);
        if (oldIndex >= 0)
        {
            _tabs.RemoveAt(oldIndex);
            if (oldIndex < index)
                index--;
        }

        _tabs.Insert(index, id);
        SelectedTab = id;
    }

    public bool Remove(string id)
    {
        int index = IndexOf(id);
        if (index < 0)
            return false;

        _tabs.RemoveAt(index);
        _lockedTabs.Remove(id);
        if (SelectedTab == id)
            SelectedTab = _tabs.Count == 0 ? null : _tabs[Math.Min(index, _tabs.Count - 1)];

        return true;
    }
}

internal sealed class DockSplit : DockNode
{
    private double _ratio;

    public DockSplit(SplitDirection direction, DockNode first, DockNode second, double ratio = 0.5)
    {
        Direction = direction;
        First = first;
        Second = second;
        Ratio = ratio;
    }

    public SplitDirection Direction { get; }
    public DockNode First { get; }
    public DockNode Second { get; }

    public double Ratio
    {
        get => _ratio;
        set => _ratio = double.IsFinite(value) && value > 0 && value < 1 ? value : 0.5;
    }
}

internal sealed class DockTree(DockNode root)
{
    internal const double RootPaneRatio = 0.25;
    internal const double AdjacentPaneRatio = 0.5;

    public DockNode Root { get; private set; } = root;
    public IEnumerable<DockGroup> Groups => EnumerateGroups(Root);

    public bool Contains(DockGroup group) => Groups.Any(candidate => ReferenceEquals(candidate, group));

    public void Remove(DockGroup group, string id)
    {
        if (Contains(group) && group.Remove(id) && group.Tabs.Count == 0)
            Root = ReplaceGroup(Root, group, null) ?? group;
    }

    public void Split(DockGroup target, string id, DockPosition position)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!Contains(target) || Groups.Any(group => group.IndexOf(id) >= 0))
            return;

        if (position == DockPosition.Tab || target.Tabs.Count == 0)
        {
            target.Insert(target.Tabs.Count, id);
            return;
        }

        DockAlongside(target, new DockGroup([id]), position);
    }

    public void SplitRoot(string id, DockPosition position)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (Groups.Any(group => group.IndexOf(id) >= 0))
            return;

        if (Root is DockGroup { Tabs.Count: 0 } emptyGroup)
            emptyGroup.Insert(0, id);
        else
            DockAtRoot(new DockGroup([id]), position);
    }

    public void DockAtRoot(DockNode node, DockPosition position) =>
        Root = Root is DockGroup { Tabs.Count: 0 } ? node : CreateSplit(Root, node, position, RootPaneRatio);

    public void DockAlongside(DockGroup target, DockNode node, DockPosition position)
    {
        Root = ReplaceGroup(Root, target, CreateSplit(target, node, position, AdjacentPaneRatio))!;
    }

    public DockTree Copy() => new(CopyNode(Root));

    // Tab selection and splitter ratios may change without moving a panel.
    public bool HasSameArrangement(DockTree other) => Same(Root, other.Root);

    private static bool Same(DockNode first, DockNode second) => (first, second) switch
    {
        (DockGroup a, DockGroup b) => a.Tabs.SequenceEqual(b.Tabs, StringComparer.Ordinal),
        (DockSplit a, DockSplit b) => a.Direction == b.Direction && Same(a.First, b.First) && Same(a.Second, b.Second),
        _ => false
    };

    private static DockSplit CreateSplit(DockNode target, DockNode inserted, DockPosition position, double newPaneRatio)
    {
        var direction = position switch
        {
            DockPosition.Left or DockPosition.Right => SplitDirection.Horizontal,
            DockPosition.Top or DockPosition.Bottom => SplitDirection.Vertical,
            _ => throw new ArgumentOutOfRangeException(nameof(position))
        };
        return position is DockPosition.Left or DockPosition.Top
            ? new DockSplit(direction, inserted, target, newPaneRatio)
            : new DockSplit(direction, target, inserted, 1 - newPaneRatio);
    }

    private static DockNode CopyNode(DockNode node) => node switch
    {
        DockGroup group => new DockGroup(group.Tabs, group.SelectedTab, group.Tabs.Where(group.IsLocked)),
        DockSplit split => new DockSplit(split.Direction, CopyNode(split.First), CopyNode(split.Second), split.Ratio),
        _ => throw new InvalidOperationException("Unknown dock layout node.")
    };

    private static IEnumerable<DockGroup> EnumerateGroups(DockNode node)
    {
        if (node is DockGroup group)
        {
            yield return group;
            yield break;
        }

        var split = (DockSplit)node;
        foreach (var first in EnumerateGroups(split.First))
            yield return first;
        foreach (var second in EnumerateGroups(split.Second))
            yield return second;
    }

    private static DockNode? ReplaceGroup(DockNode node, DockGroup target, DockNode? replacement)
    {
        if (ReferenceEquals(node, target))
            return replacement;
        if (node is not DockSplit split)
            return node;

        var first = ReplaceGroup(split.First, target, replacement);
        var second = ReplaceGroup(split.Second, target, replacement);
        if (first == null || second == null)
            return first ?? second;
        if (ReferenceEquals(first, split.First) && ReferenceEquals(second, split.Second))
            return split;

        return new DockSplit(split.Direction, first, second, split.Ratio);
    }
}
