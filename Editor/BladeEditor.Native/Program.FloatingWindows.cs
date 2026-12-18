using System.Diagnostics;
using BladeEditor.Host;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private long _floatingPlacementChanged;
    private bool _paintingInteractiveResize;
    private DockTree SurfaceTree => _surface.Tree ?? _dockLayout.Main;

    private IEnumerable<DockSurface> Surfaces() => _floatingSurfaces.Values.Prepend(_mainSurface);

    private DockSurface? SurfaceFor(DockTree tree) => tree == _dockLayout.Main ? _mainSurface :
        _floatingSurfaces.GetValueOrDefault(tree);

    private (DockSurface Surface, float X, float Y)? DockPointerAt(DockSurface source, float x, float y)
    {
        if (_floatingSurfaces.Count == 0) return (source, x, y);
        var screen = source.Window.ToScreen((int)MathF.Round(x * source.Bounds.Scale), (int)MathF.Round(y * source.Bounds.Scale));
        var target = Surfaces().FirstOrDefault(surface => surface.Bounds.Scale > 0 &&
            surface.Window.IsWindowAt(screen.X, screen.Y));
        if (target == null) return null;
        var client = target.Window.ToClient(screen.X, screen.Y);
        return (target, client.X / target.Bounds.Scale, client.Y / target.Bounds.Scale);
    }

    private DockWindowBounds FloatingBounds(float x, float y, double width, double height)
    {
        float scale = _bounds.Scale > 0 ? _bounds.Scale : 1;
        var point = _window.ToScreen((int)Math.Round(x * scale), (int)Math.Round(y * scale));
        return new(point.X, point.Y, Math.Round(width * scale), Math.Round(height * scale), ScreenPixels: true);
    }

    private void ReconcileFloatingWindows()
    {
        var desired = _dockLayout.Floating;
        foreach (var (tree, surface) in _floatingSurfaces.ToArray())
        {
            if (desired.Any(item => item.Tree == tree)) continue;
            _floatingSurfaces.Remove(tree);
            CloseFloatingWindow(surface);
        }
        foreach (var floating in desired)
        {
            if (_floatingSurfaces.ContainsKey(floating.Tree)) continue;
            DockWindowBounds bounds = floating.Bounds;
            if (!bounds.ScreenPixels)
                bounds = FloatingBounds((float)bounds.Left, (float)bounds.Top, bounds.Width, bounds.Height);
            var placement = new EditorWindow.Placement((int)bounds.Left, (int)bounds.Top,
                (int)bounds.Width, (int)bounds.Height);
            DockSurface? surface = null;
            try
            {
                string caption = FloatingCaption(floating.Tree);
                surface = new DockSurface
                {
                    Tree = floating.Tree,
                    Caption = caption,
                    Window = new EditorWindow(_mainSurface.Window, caption, placement),
                    Viewport = ++_nextWindowBinding,
                    MenuBarHeight = 0
                };
                surface.NativeInput = new NativeViewportInput(surface.Window.Handle);
                surface.Input = surface.NativeInput.Handle;
                surface.FileDrop = new WindowsFileDrop(surface.Window.Handle);
                surface.RenderingService = _native.CreateWindow(surface.Viewport, surface.Window.Handle, _nonBlockingWindows);
                surface.Window.UiScale = _mainSurface.Window.UiScale;
                surface.Window.Update(out var initial, out _);
                surface.Bounds = initial with { Scale = initial.Scale * surface.Window.UiScale };
                _floatingSurfaces.Add(floating.Tree, surface);
                surface.Window.SetInteractiveResize(bounds => PaintInteractiveResize(surface, bounds));
                RememberFloatingPlacement(surface);
            }
            catch (Exception error)
            {
                if (surface != null)
                {
                    _floatingSurfaces.Remove(floating.Tree);
                    CloseFloatingWindow(surface);
                }
                // Preserve every panel if the graphics backend or window cannot be created.
                var group = (DockGroup)_dockLayout.Main.Groups.First();
                foreach (string tab in floating.Tree.Groups.SelectMany(node => node.Tabs))
                    group.Insert(group.Tabs.Count, tab);
                RemoveFloatingTree(floating.Tree);
                Log(error.Message);
            }
        }
    }

    private string FloatingCaption(DockTree tree) =>
        string.Join(" · ", tree.Groups.Select(group => group.SelectedTab)
            .OfType<string>().Select(id => _dockPanels.GetValueOrDefault(id, id)));

    private void RemoveFloatingTree(DockTree tree)
    {
        _dockLayout = _dockLayout with { Floating = _dockLayout.Floating.Where(item => item.Tree != tree).ToArray() };
        SaveDockLayout();
    }

    private void CloseFloatingWindow(DockSurface surface)
    {
        if (_consoleSettings?.Surface == surface) _consoleSettings = null;
        if (_dockDrag?.Source == surface || _dockDrag?.Target?.Surface == surface) CancelDockDrag();
        var previous = _surface;
        _surface = surface;
        try
        {
            surface.SceneViewportFocused = false;
            StopSceneFly();
            surface.ContextMenu?.Dispose();
            if (_renderer.GameInputBinding == surface.Viewport)
            {
                _renderer.RemoveGameInputContext(surface.Viewport);
                _renderer.SetComposedInputViewport(0, 0, 0, 0, 0);
            }
            if (surface.RenderingService != 0) _native.CloseWindow(surface.Viewport, surface.RenderingService);
            surface.FileDrop?.Dispose();
            surface.NativeInput?.Dispose();
            surface.Window.Dispose();
        }
        finally { _surface = previous; }
    }

    private void PollFloatingWindows(float uiScale)
    {
        var previous = _surface;
        try
        {
            foreach (var surface in _floatingSurfaces.Values.ToArray())
            {
                _surface = surface;
                surface.Window.UiScale = uiScale;
                if (!surface.Window.Update(out var bounds, out bool expose))
                {
                    RemoveFloatingTree(surface.Tree!);
                    continue;
                }
                UpdateSurfaceBounds(bounds, expose);
                while (surface.Window.Read(out var input)) HandleInput(input);
                while (surface.FileDrop!.TryRead(out var drop)) HandleExternalProjectDrop(drop.Position, drop.Paths);
                TickSceneFly();
                RememberFloatingPlacement(surface);
            }
        }
        finally { _surface = previous; }
        if (_floatingPlacementChanged != 0 && Stopwatch.GetElapsedTime(_floatingPlacementChanged).TotalMilliseconds >= 250)
        {
            _floatingPlacementChanged = 0;
            SaveDockLayout();
        }
    }

    private void UpdateSurfaceBounds(EditorWindow.Bounds bounds, bool expose)
    {
        bounds = bounds with { Scale = bounds.Scale * _window.UiScale };
        _dirty |= expose || bounds != _bounds;
        _bounds = bounds;
    }

    private void PaintInteractiveResize(DockSurface surface, EditorWindow.Bounds bounds)
    {
        if (_paintingInteractiveResize || bounds.Scale <= 0) return;
        bounds = bounds with { Scale = bounds.Scale * surface.Window.UiScale };
        if (surface.Bounds == bounds) return;

        var previous = _surface;
        _paintingInteractiveResize = true;
        try
        {
            _surface = surface;
            _bounds = bounds;
            using var scope = _document.EnterScope();
            Paint();
            if (_openingProject == null) PublishVisibleViews(VisibleSceneWindow());
        }
        finally
        {
            _surface = previous;
            _paintingInteractiveResize = false;
        }
    }

    private void RememberFloatingPlacement(DockSurface surface)
    {
        if (surface.Window.WindowPlacement is not { } placement || placement == surface.SavedPlacement) return;
        surface.SavedPlacement = placement;
        var bounds = new DockWindowBounds(placement.X, placement.Y, placement.Width, placement.Height, ScreenPixels: true);
        _dockLayout = _dockLayout with
        {
            Floating = _dockLayout.Floating.Select(item => item.Tree == surface.Tree ? item with { Bounds = bounds } : item).ToArray()
        };
        _floatingPlacementChanged = Stopwatch.GetTimestamp();
    }
}
