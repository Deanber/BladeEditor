using BladeEditor.EditorUI;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private sealed class DockDrag(DockSurface source, DockTab tab, (int X, int Y) origin)
    {
        internal DockSurface Source { get; } = source;
        internal DockTab Tab { get; } = tab;
        internal (int X, int Y) Origin { get; } = origin;
        internal bool Started;
        internal bool CanFloatHere;
        internal DockDrop? Target;
    }

    private sealed record DockDrop(DockSurface Surface, DockGroup? Group, DockPosition Position, int Index,
        DockRect Preview, DockRect GuideBounds = default);

    private DockDrag? _dockDrag;
    private readonly Dictionary<string, (DockGroup Group, int Index)> _dockHome = new(StringComparer.Ordinal);

    private bool HandleActiveDockInput(EditorWindow.Input input)
    {
        if (input.Kind == EditorWindow.InputKind.PointerDown && input.Button == 0)
            _surface.SuppressDockRelease = false;
        if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 0 && _surface.SuppressDockRelease)
        {
            _surface.SuppressDockRelease = false;
            return true;
        }

        bool cancel = input.Kind is EditorWindow.InputKind.PointerCancel or EditorWindow.InputKind.FocusLost;
        bool escape = input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape;
        if (_dockDrag is { } drag && drag.Source == _surface)
        {
            if (cancel || escape)
            {
                CancelDockDrag(suppressRelease: escape || input.Kind == EditorWindow.InputKind.FocusLost);
                return escape;
            }
            if (input.Kind is EditorWindow.InputKind.PointerMove or EditorWindow.InputKind.PointerUp && input.Button == 0)
                return ContinueDockDrag(drag, input);
        }
        if (_dragSplitter is not { } resize) return false;
        if (cancel || escape || input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 0)
        {
            _dragSplitter = null;
            _surface.SuppressDockRelease = escape;
            SaveDockLayout();
            return !cancel;
        }
        if (input.Kind != EditorWindow.InputKind.PointerMove || _bounds.Scale <= 0) return false;

        bool horizontal = resize.Split.Direction == SplitDirection.Horizontal;
        float extent = horizontal ? resize.Bounds.W : resize.Bounds.H;
        float delta = horizontal ? input.X / _bounds.Scale - resize.Bounds.X : input.Y / _bounds.Scale - resize.Bounds.Y;
        resize.Split.Ratio = Math.Clamp((delta - _surface.SplitterGrabOffset) /
            Math.Max(1, extent - DockSplitterWidth), 0.05f, 0.95f);
        _dirty = true;
        return true;
    }

    private bool ContinueDockDrag(DockDrag drag, EditorWindow.Input input)
    {
        bool released = input.Kind == EditorWindow.InputKind.PointerUp;
        var tab = drag.Tab;
        if (!tab.Area.Tree.Contains(tab.Area.Group) || tab.Area.Group.IndexOf(tab.Id) < 0)
        {
            CancelDockDrag();
            return true;
        }

        var screen = _window.ToScreen(input.X, input.Y);
        bool moved = drag.Started || WindowsUi.HasDragMovement(_window.Handle, screen.X - drag.Origin.X, screen.Y - drag.Origin.Y);
        if (!released && moved && !tab.Area.Group.IsLocked(tab.Id))
        {
            var target = FindDockDrop(tab, screen, out bool canFloatHere);
            _dirty |= !drag.Started || target != drag.Target || canFloatHere != drag.CanFloatHere;
            drag.Started = true;
            drag.Target = target;
            drag.CanFloatHere = canFloatHere;
        }
        if (!released) return true;

        CancelDockDrag();
        if (!moved)
        {
            if (_bounds.Scale > 0 && tab.Bounds.Contains(input.X / _bounds.Scale, input.Y / _bounds.Scale))
                SelectDockPanel(tab.Area.Group, tab.Id);
        }
        else if (!tab.Area.Group.IsLocked(tab.Id))
        {
            if (FindDockDrop(tab, screen, out bool canFloatHere) is { } drop)
            {
                MoveDockTab(tab, drop);
                if (drop.Surface != drag.Source) drop.Surface.Window.Activate();
            }
            else if (canFloatHere && _bounds.Scale > 0)
                FloatDockTab(tab, input.X / _bounds.Scale, input.Y / _bounds.Scale);
        }
        return true;
    }

    private void CancelDockDrag(bool suppressRelease = false)
    {
        if (_dockDrag is not { } drag) return;
        drag.Source.SuppressDockRelease = suppressRelease;
        _dockDrag = null;
        if (drag.Started) _dirty = true;
    }

    private DockDrop? FindDockDrop(DockTab tab, (int X, int Y) screen, out bool canFloatHere)
    {
        var surface = DockSurfaceAt(screen);
        canFloatHere = surface == null && CanFloatDockTab(tab);
        if (surface == null || surface.OpenMenuPath != null || surface.Edit != null) return null;
        var client = surface.Window.ToClient(screen.X, screen.Y);
        float x = client.X / surface.Bounds.Scale, y = client.Y / surface.Bounds.Scale;
        var workspace = surface.DockWorkspace;
        if (surface.IsMain && CanFloatDockTab(tab) && DockFloatArea(surface).Contains(x, y))
        {
            canFloatHere = true;
            return null;
        }
        if (!workspace.Contains(x, y)) return null;

        var area = surface.DockAreas.FindLast(item => item.Bounds.Contains(x, y));
        bool topRim = y < workspace.Y + 5 && surface.DockTabs.All(candidate => !candidate.Bounds.Contains(x, y));
        if (!topRim && area != null && y < area.Bounds.Y + DockTabHeight && area.Group.Tabs.Count != 0)
            return TabDrop(surface, area, x);

        DockPosition edge = DockEdgeAt(workspace, x, y, Math.Min(20, workspace.W / 6), Math.Min(20, workspace.H / 6));
        bool sameTree = tab.Area.Tree == (surface.Tree ?? _dockLayout.Main);
        bool onlyTab = sameTree && tab.Area.Tree.Root == tab.Area.Group && tab.Area.Group.Tabs.Count == 1;
        if (edge != DockPosition.Tab && !onlyTab && (surface.Tree ?? _dockLayout.Main).Root is not DockGroup { Tabs.Count: 0 })
            return new(surface, null, edge, 0, SplitPreview(workspace, edge, (float)DockTree.RootPaneRatio));
        if (area == null) return null;
        if (area.Group.Tabs.Count == 0) return new(surface, area.Group, DockPosition.Tab, 0, area.Bounds);

        bool canSplit = area.Group != tab.Area.Group || area.Group.Tabs.Count > 1;
        var guide = DockGuideBounds(area.Bounds);
        DockPosition position = DockPosition.Tab;
        bool onGuide = false;
        if (canSplit && !guide.IsEmpty)
        {
            foreach (var direction in DockDirections)
            {
                if (!GuideButton(guide, direction).Contains(x, y)) continue;
                position = direction;
                onGuide = true;
                break;
            }
        }
        if (canSplit && !onGuide)
        {
            var body = area.Bounds with { Y = area.Bounds.Y + DockTabHeight, H = area.Bounds.H - DockTabHeight };
            position = DockEdgeAt(body, x, y, Math.Min(88, body.W * 0.23f), Math.Min(72, body.H * 0.23f));
        }
        return position == DockPosition.Tab
            ? new(surface, area.Group, position, area.Group.Tabs.Count, area.Bounds, canSplit ? guide : default)
            : new(surface, area.Group, position, 0, SplitPreview(area.Bounds, position, (float)DockTree.AdjacentPaneRatio), guide);
    }

    private DockSurface? DockSurfaceAt((int X, int Y) screen)
    {
        var surfaces = Surfaces().Where(surface => surface.Bounds.Width > 0 && surface.Bounds.Height > 0 &&
            surface.Bounds.Scale > 0).ToArray();
        nint window = WindowsUi.FindDragTargetWindow(surfaces.Select(surface => surface.Window.Handle), new(screen.X, screen.Y));
        return window == 0 ? null : surfaces.FirstOrDefault(surface => surface.Window.Handle == window);
    }

    private static DockDrop TabDrop(DockSurface surface, DockArea area, float x)
    {
        int index = area.Group.Tabs.Count;
        float marker = area.Bounds.X + 3;
        foreach (var tab in surface.DockTabs)
        {
            if (tab.Area != area || tab.Bounds.IsEmpty) continue;
            if (x < tab.Bounds.X + tab.Bounds.W / 2)
            {
                index = area.Group.IndexOf(tab.Id);
                marker = tab.Bounds.X;
                break;
            }
            marker = tab.Bounds.Right;
        }
        return new(surface, area.Group, DockPosition.Tab, index, new(marker - 1, area.Bounds.Y + 2, 3, DockTabHeight - 4));
    }

    private static DockPosition DockEdgeAt(DockRect bounds, float x, float y, float horizontal, float vertical)
    {
        if (!bounds.Contains(x, y) || horizontal <= 0 || vertical <= 0) return DockPosition.Tab;
        float left = (x - bounds.X) / horizontal, right = (bounds.Right - x) / horizontal;
        float top = (y - bounds.Y) / vertical, bottom = (bounds.Bottom - y) / vertical;
        float nearest = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
        if (nearest >= 1) return DockPosition.Tab;
        if (nearest == left) return DockPosition.Left;
        if (nearest == right) return DockPosition.Right;
        return nearest == top ? DockPosition.Top : DockPosition.Bottom;
    }

    private static DockRect SplitPreview(DockRect bounds, DockPosition position, float ratio) => position switch
    {
        DockPosition.Left => bounds with { W = bounds.W * ratio },
        DockPosition.Right => bounds with { X = bounds.Right - bounds.W * ratio, W = bounds.W * ratio },
        DockPosition.Top => bounds with { H = bounds.H * ratio },
        DockPosition.Bottom => bounds with { Y = bounds.Bottom - bounds.H * ratio, H = bounds.H * ratio },
        _ => bounds
    };

    private static readonly DockPosition[] DockDirections =
        [DockPosition.Tab, DockPosition.Left, DockPosition.Right, DockPosition.Top, DockPosition.Bottom];
    private const float DockGuideSize = 28, DockGuideStep = 31;

    private static DockRect DockGuideBounds(DockRect area) =>
        area.W < 104 || area.H < 130 ? default : new(area.X + (area.W - DockGuideSize) / 2,
            area.Y + DockTabHeight + (area.H - DockTabHeight - DockGuideSize) / 2, DockGuideSize, DockGuideSize);

    private static DockRect GuideButton(DockRect center, DockPosition position) => position switch
    {
        DockPosition.Left => center with { X = center.X - DockGuideStep },
        DockPosition.Right => center with { X = center.X + DockGuideStep },
        DockPosition.Top => center with { Y = center.Y - DockGuideStep },
        DockPosition.Bottom => center with { Y = center.Y + DockGuideStep },
        _ => center
    };

    private void DrawDockDrop()
    {
        if (_dockDrag is not { Started: true } drag) return;
        if (drag.Source == _surface)
        {
            var tab = _dockTabs.Find(item => item.Id == drag.Tab.Id);
            if (tab != null)
                Fill(tab.Bounds.X, tab.Bounds.Bottom - 2, tab.Bounds.W, 2, Theme.TabAccent);
        }
        bool overlay = _window.SetOverlay(true);
        try
        {
            if (_surface.IsMain && CanFloatDockTab(drag.Tab))
            {
                var floating = DockFloatArea(_surface);
                DrawBox(floating, drag.CanFloatHere ? Theme.Selected : Theme.Control, Theme.Focus);
                Text(floating.X + 12, floating.Y, floating.W - 16, floating.H, "Drop to float", Ink, Theme.Font);
            }
            if (drag.Target is not { } drop || drop.Surface != _surface) return;
            var rect = drop.Preview;
            if (rect.W <= 3) Fill(rect.X, rect.Y, rect.W, rect.H, Theme.Focus);
            else
            {
                Fill(rect.X, rect.Y, rect.W, rect.H, 0x564683bc);
                Fill(rect.X, rect.Y, rect.W, 1, Theme.Focus);
                Fill(rect.X, rect.Bottom - 1, rect.W, 1, Theme.Focus);
                Fill(rect.X, rect.Y, 1, rect.H, Theme.Focus);
                Fill(rect.Right - 1, rect.Y, 1, rect.H, Theme.Focus);
            }
            if (drop.GuideBounds.IsEmpty) return;
            foreach (var position in DockDirections)
            {
                var button = GuideButton(drop.GuideBounds, position);
                DrawBox(button, position == drop.Position ? Theme.Selected : Theme.Control, Theme.Focus);
                string glyph = position switch
                {
                    DockPosition.Left => "←", DockPosition.Right => "→",
                    DockPosition.Top => "↑", DockPosition.Bottom => "↓", _ => "+"
                };
                Text(button.X + 7, button.Y, button.W - 7, button.H, glyph, Ink, 12.0f);
            }
        }
        finally { _window.SetOverlay(overlay); }
    }

    private static DockRect DockFloatArea(DockSurface surface)
    {
        var workspace = surface.DockWorkspace;
        return workspace.W < 140 ? default : new(workspace.Right - 119, workspace.Bottom + 1, 112, 20);
    }

    private void MoveDockTab(DockTab drag, DockDrop drop)
    {
        var source = drag.Area.Group;
        var target = drop.Group;
        var tree = drop.Surface.Tree ?? _dockLayout.Main;
        if (source.IsLocked(drag.Id) || source.IndexOf(drag.Id) < 0 ||
            !drag.Area.Tree.Contains(source) || target != null && !tree.Contains(target)) return;
        if (source == target && drop.Position != DockPosition.Tab && source.Tabs.Count == 1) return;

        if (source != target || drop.Position != DockPosition.Tab)
        {
            if (drag.Area.Tree == _dockLayout.Main && tree != _dockLayout.Main) RememberDockHome(drag);
            RemoveDockPanel(drag.Area.Tree, source, drag.Id);
        }
        if (target == null) tree.SplitRoot(drag.Id, drop.Position);
        else if (drop.Position == DockPosition.Tab) target.Insert(drop.Index, drag.Id);
        else tree.Split(target, drag.Id, drop.Position);

        drop.Surface.Maximized = null;
        SelectDockPanel(tree.Groups.First(group => group.IndexOf(drag.Id) >= 0), drag.Id);
    }

    private void FloatDockTab(DockTab drag, float x, float y)
    {
        var group = drag.Area.Group;
        if (!CanFloatDockTab(drag) || group.IndexOf(drag.Id) < 0 || !drag.Area.Tree.Contains(group)) return;
        if (drag.Area.Tree == _dockLayout.Main) RememberDockHome(drag);
        RemoveDockPanel(drag.Area.Tree, group, drag.Id);
        bool viewport = drag.Id is "scene" or "game";
        var floating = new DockFloatingLayout(new DockTree(new DockGroup([drag.Id])),
            FloatingBounds(x - 65, y - 14, viewport ? 900 : 420, viewport ? 600 : 380));
        _dockLayout = _dockLayout with { Floating = [.. _dockLayout.Floating, floating] };
        SaveDockLayout();
    }

    private bool CanFloatDockTab(DockTab tab) =>
        !tab.Area.Group.IsLocked(tab.Id) && (tab.Area.Tree == _dockLayout.Main ||
            tab.Area.Tree.Root != tab.Area.Group || tab.Area.Group.Tabs.Count > 1);

    private void RememberDockHome(DockTab tab) => _dockHome[tab.Id] = (tab.Area.Group, tab.Area.Group.IndexOf(tab.Id));

    private void PinDockTab(DockTab tab)
    {
        if (tab.Area.Tree == _dockLayout.Main || tab.Area.Group.IsLocked(tab.Id)) return;
        DockGroup target;
        int index;
        if (_dockHome.TryGetValue(tab.Id, out var home) && _dockLayout.Main.Contains(home.Group))
            (target, index) = home;
        else
        {
            target = _dockLayout.Main.Groups.FirstOrDefault(group => group.IndexOf("scene") >= 0 || group.IndexOf("game") >= 0)
                ?? _dockLayout.Main.Groups.First();
            index = target.Tabs.Count;
        }
        MoveDockTab(tab, new(_mainSurface, target, DockPosition.Tab, index, default));
        _mainSurface.Window.Activate();
    }

    private void ShowDockTabMenu(DockTab tab, float x, float y)
    {
        const string root = "DockTab";
        var menu = new EditorMenuRegistry();
        var group = tab.Area.Group;
        bool locked = group.IsLocked(tab.Id);
        if (_surface.IsMain || tab.Area.Tree.Groups.Sum(node => node.Tabs.Count) > 1)
            menu.Register(root + "/Float", () => FloatDockTab(tab, x + 60, y + 42), canExecute: () => !locked);
        if (!_surface.IsMain)
            menu.Register(root + "/Pin to Main Window", () => PinDockTab(tab), canExecute: () => !locked);
        menu.Register(root + (locked ? "/Unlock Position" : "/Lock Position"), () =>
        {
            group.SetLocked(tab.Id, !locked);
            SaveDockLayout();
        });
        menu.Register(root + "/Close Tab", () =>
        {
            RemoveDockPanel(tab.Area.Tree, group, tab.Id);
            SaveDockLayout();
        });
        OpenContextMenu(root, new(x, y, 0, 0), menu);
    }
}
