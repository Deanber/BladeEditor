using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{

    private void TrackEditorCursor(EditorWindow.Input input)
    {
        var previous = _cursorPoint;
        if (input.Kind is EditorWindow.InputKind.PointerLeave or EditorWindow.InputKind.FocusLost)
            _cursorPoint = null;
        else if (_bounds.Scale > 0 && input.Kind is EditorWindow.InputKind.PointerMove or
            EditorWindow.InputKind.PointerDown or EditorWindow.InputKind.PointerUp)
            _cursorPoint = (input.X / _bounds.Scale, input.Y / _bounds.Scale);
        else return;
        if (ProjectAssetUnderPointer(previous) != ProjectAssetUnderPointer(_cursorPoint)) _dirty = true;
        if ((previous is { } before && _scenePalette.Contains(before.X, before.Y)) ||
            (_cursorPoint is { } after && _scenePalette.Contains(after.X, after.Y))) _dirty = true;
        RefreshEditorCursor();
    }

    private void RefreshEditorCursor()
    {
        CursorStyle style = _cursorPoint is { } point ? ResolveEditorCursor(point.X, point.Y) : default;
        if (style.Image is { IsClosed: true } or { IsInvalid: true }) style = CursorShape.Default;
        if (style == _appliedCursor) return;
        MouseCursor.Set(_window.Handle, style);
        _appliedCursor = style;
    }

    private CursorStyle ResolveEditorCursor(float x, float y)
    {
        if (_edit != null) return _editCursorBounds.Contains(x, y) ? CursorShape.IBeam : CursorShape.Default;
        if (_dockDrag is { Started: true } dockDrag && dockDrag.Source == _surface) return CursorShape.Move;
        if (MenuOpen || y < _menuBarHeight)
            return _menuHits.FindLast(item => item.Bounds.Contains(x, y)).Activate != null ? CursorShape.Hand : CursorShape.Default;
        if (_consoleSettings?.Surface != _surface && _surface.Console is { } console)
        {
            if (_surface.ConsoleDragMode == ConsoleDrag.Splitter || console.Splitter.Contains(x, y)) return CursorShape.ResizeVertical;
            if (console.Search.Contains(x, y) || console.Detail.Contains(x, y)) return CursorShape.IBeam;
        }
        if (_projectDropActive) return CanDropProjectDrag(x, y) ? CursorShape.Move : CursorShape.Forbidden;
        if (ScenePaletteCursor((x, y)) is { } paletteCursor) return paletteCursor;
        if (_projectSplitGrab != null) return CursorShape.ResizeHorizontal;
        if (_dragSplitter is { } drag)
            return drag.Split.Direction == SplitDirection.Horizontal ? CursorShape.ResizeHorizontal : CursorShape.ResizeVertical;
        if (IsProjectSplitterAt(x, y)) return CursorShape.ResizeHorizontal;
        foreach (var split in _splitters)
            if (IsDockSplitterAt(split.Split, split.Grip, x, y))
                return split.Split.Direction == SplitDirection.Horizontal ? CursorShape.ResizeHorizontal : CursorShape.ResizeVertical;
        if (_dockTabs.Any(tab => tab.Bounds.Contains(x, y) && !tab.Area.Group.IsLocked(tab.Id))) return CursorShape.Hand;
        var control = EditorControlAt(x, y);
        if (control.Element != null) return control.Cursor;
        if (IsProjectPanelAt(x, y) && _projectHits.Any(item => item.Bounds.Contains(x, y))) return CursorShape.Hand;
        return _buttonCursorBounds.Any(bounds => bounds.Contains(x, y)) ? CursorShape.Hand : CursorShape.Default;
    }
}
