using BladeEditor.Diagnostics;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private bool HandleConsoleInput(EditorWindow.Input input)
    {
        if (input.Kind is EditorWindow.InputKind.PointerCancel or EditorWindow.InputKind.FocusLost)
        {
            _surface.ConsoleDragMode = ConsoleDrag.None;
            if (input.Kind == EditorWindow.InputKind.FocusLost) SetConsoleFocus(ConsoleFocus.None);
            return false;
        }
        if (_surface.Console is not { } view || _bounds.Scale <= 0 || MenuOpen || _edit != null) return false;
        var focus = _surface.ConsoleFocusMode;
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        if (input.Kind == EditorWindow.InputKind.Text)
        {
            if (focus == ConsoleFocus.Search) return EditConsoleSearch(input.Character);
            if (focus == ConsoleFocus.Details && input.Character == 1 && _console.DetailLines.Length != 0)
            {
                int last = _console.DetailLines.Length - 1;
                _console.Selection = (new(0, 0), new(last, _console.DetailLines[last].Length));
                _dirty = true;
                return true;
            }
            if (focus is ConsoleFocus.Entries or ConsoleFocus.Details && input.Character == 3)
            {
                CopyConsoleSelection(focus == ConsoleFocus.Details);
                return true;
            }
        }
        if (input.Kind == EditorWindow.InputKind.KeyDown && focus != ConsoleFocus.None)
        {
            if (input.Key == EditorWindow.Key.Escape)
            {
                _surface.ConsoleDragMode = ConsoleDrag.None;
                SetConsoleFocus(ConsoleFocus.None);
                return true;
            }
            if (focus == ConsoleFocus.Search) return MoveConsoleSearchCaret(input.Key);
            if (focus == ConsoleFocus.Entries && input.Key is EditorWindow.Key.Up or EditorWindow.Key.Down
                or EditorWindow.Key.Home or EditorWindow.Key.End)
            {
                MoveConsoleSelection(view, input.Key);
                return true;
            }
            if (focus == ConsoleFocus.Details && input.Key is EditorWindow.Key.Up or EditorWindow.Key.Down
                or EditorWindow.Key.Left or EditorWindow.Key.Right or EditorWindow.Key.Home or EditorWindow.Key.End)
            {
                ScrollConsoleDetails(view, input.Key);
                return true;
            }
        }

        if (_surface.ConsoleDragMode is { } drag && drag != ConsoleDrag.None)
        {
            if (input.Kind == EditorWindow.InputKind.PointerMove)
            {
                UpdateConsoleDrag(view, drag, x, y);
                return true;
            }
            if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 0)
            {
                UpdateConsoleDrag(view, drag, x, y);
                _surface.ConsoleDragMode = ConsoleDrag.None;
                return true;
            }
        }
        if (input.Kind == EditorWindow.InputKind.PointerLeave ||
            input.Kind == EditorWindow.InputKind.PointerMove && (view.Content.Contains(x, y) ||
                _cursorPoint is { } previous && view.Content.Contains(previous.X, previous.Y)))
        {
            _dirty = true;
            return false;
        }
        if (!view.Content.Contains(x, y))
        {
            if (input.Kind == EditorWindow.InputKind.PointerDown) SetConsoleFocus(ConsoleFocus.None);
            return false;
        }

        if (input.Kind == EditorWindow.InputKind.Wheel)
        {
            int step = Math.Sign(input.Wheel) * 3;
            if (view.Detail.Contains(x, y) || view.DetailScroll.Contains(x, y) || view.HorizontalScroll.Contains(x, y))
            {
                if (WindowsUi.ShiftDown || view.HorizontalScroll.Contains(x, y)) _console.DetailColumn -= step;
                else _console.DetailOffset -= step;
            }
            else if (view.List.Contains(x, y) || view.ListScroll.Contains(x, y))
                _console.ListOffset -= step;
            _dirty = true;
            return true;
        }

        if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 1 &&
            (view.List.Contains(x, y) || view.Detail.Contains(x, y)))
        {
            bool detail = view.Detail.Contains(x, y);
            if (!detail && ConsoleEntryAt(view, y) is { } entry) _console.Select(entry);
            if (_console.Selected != null)
            {
                SetConsoleFocus(detail ? ConsoleFocus.Details : ConsoleFocus.Entries);
                const string path = "ConsoleEntry";
                var menu = new EditorMenuRegistry();
                menu.Register(path + "/Copy", () => CopyConsoleSelection(detail));
                OpenContextMenu(path, new(x, y, 0, 0), menu);
            }
            return true;
        }
        if (input.Kind != EditorWindow.InputKind.PointerDown || input.Button != 0) return false;
        if (view.Search.Contains(x, y))
        {
            SetConsoleFocus(ConsoleFocus.Search);
            _console.SearchCaret = _console.Search.Length;
            _console.SearchSelectAll = false;
            return true;
        }
        if (view.List.Contains(x, y))
        {
            SetConsoleFocus(ConsoleFocus.Entries);
            _console.Select(ConsoleEntryAt(view, y));
            _dirty = true;
            return true;
        }
        if (view.Detail.Contains(x, y))
        {
            SetConsoleFocus(ConsoleFocus.Details);
            if (_console.DetailLines.Length != 0)
            {
                var point = ConsoleDetailPoint(view, x, y);
                _console.Selection = (point, point);
                _surface.ConsoleDragMode = ConsoleDrag.DetailSelection;
            }
            _dirty = true;
            return true;
        }
        SetConsoleFocus(ConsoleFocus.None);
        var mode = view.Splitter.Contains(x, y) ? ConsoleDrag.Splitter :
            view.ListScroll.Contains(x, y) ? ConsoleDrag.Entries :
            view.DetailScroll.Contains(x, y) ? ConsoleDrag.DetailVertical :
            view.HorizontalScroll.Contains(x, y) ? ConsoleDrag.DetailHorizontal : ConsoleDrag.None;
        if (mode == ConsoleDrag.None) return false;
        _surface.ConsoleDragMode = mode;
        UpdateConsoleDrag(view, mode, x, y);
        return true;
    }

    private void SetConsoleFocus(ConsoleFocus focus)
    {
        if (_surface.ConsoleFocusMode == focus) return;
        _surface.ConsoleFocusMode = focus;
        _console.SearchSelectAll = false;
        _dirty = true;
    }

    private EditorLogEntry? ConsoleEntryAt(ConsoleLayout view, float y)
    {
        int row = (int)((y - view.List.Y) / ConsoleRowHeight);
        return row >= 0 && row < view.VisibleRows ? _console.Shown.ElementAtOrDefault(_console.ListOffset + row) : null;
    }

    private ConsoleTextPoint ConsoleDetailPoint(ConsoleLayout view, float x, float y)
    {
        int line = Math.Clamp(_console.DetailOffset + (int)MathF.Floor((y - view.Detail.Y - 3) / ConsoleDetailLineHeight),
            0, _console.DetailLines.Length - 1);
        string text = _console.DetailLines[line];
        int column = Math.Clamp(_console.DetailColumn + (int)MathF.Round((x - view.Detail.X - 6) / view.GlyphWidth), 0, text.Length);
        if (column > 0 && column < text.Length && char.IsLowSurrogate(text[column]) && char.IsHighSurrogate(text[column - 1])) column--;
        return new(line, column);
    }

    private void UpdateConsoleDrag(ConsoleLayout view, ConsoleDrag drag, float x, float y)
    {
        switch (drag)
        {
            case ConsoleDrag.Splitter:
                float extent = view.Content.Bottom - 20 - view.List.Y;
                if (extent > 0) _console.ListRatio = Math.Clamp((y - view.List.Y) / extent, .15f, .9f);
                break;
            case ConsoleDrag.Entries when view.ListScroll.H > 0:
                _console.ListOffset = Offset(y, view.ListScroll.Y, view.ListScroll.H, _console.Shown.Length - Math.Max(1, view.VisibleRows));
                break;
            case ConsoleDrag.DetailVertical when view.DetailScroll.H > 0:
                _console.DetailOffset = Offset(y, view.DetailScroll.Y, view.DetailScroll.H, _console.DetailLines.Length - Math.Max(1, view.DetailRows));
                break;
            case ConsoleDrag.DetailHorizontal when view.HorizontalScroll.W > 0:
                _console.DetailColumn = Offset(x, view.HorizontalScroll.X, view.HorizontalScroll.W, _console.DetailLength - view.DetailColumns);
                break;
            case ConsoleDrag.DetailSelection when _console.Selection is { } selection && _console.DetailLines.Length != 0:
                _console.Selection = (selection.Start, ConsoleDetailPoint(view, x, y));
                break;
        }
        _dirty = true;

        static int Offset(float coordinate, float start, float length, int max) =>
            (int)MathF.Round(Math.Clamp((coordinate - start) / length, 0, 1) * Math.Max(0, max));
    }

    private void CopyConsoleSelection(bool detailSelection)
    {
        if (_console.Selected != null) GUIUtility.systemCopyBuffer = _console.CopyDetails(detailSelection);
    }

    private void MoveConsoleSelection(ConsoleLayout view, EditorWindow.Key key)
    {
        if (_console.Shown.Length == 0) return;
        int current = Array.FindIndex(_console.Shown, item => item.Sequence == _console.Selected?.Sequence);
        int next = key switch
        {
            EditorWindow.Key.Home => 0,
            EditorWindow.Key.End => _console.Shown.Length - 1,
            EditorWindow.Key.Up => Math.Max(0, current - 1),
            _ => Math.Min(_console.Shown.Length - 1, current + 1)
        };
        _console.Select(_console.Shown[next]);
        if (next < _console.ListOffset) _console.ListOffset = next;
        else if (next >= _console.ListOffset + view.VisibleRows) _console.ListOffset = next - Math.Max(1, view.VisibleRows) + 1;
        _dirty = true;
    }

    private void ScrollConsoleDetails(ConsoleLayout view, EditorWindow.Key key)
    {
        switch (key)
        {
            case EditorWindow.Key.Up: _console.DetailOffset--; break;
            case EditorWindow.Key.Down: _console.DetailOffset++; break;
            case EditorWindow.Key.Left: _console.DetailColumn--; break;
            case EditorWindow.Key.Right: _console.DetailColumn++; break;
            case EditorWindow.Key.Home: _console.DetailOffset = _console.DetailColumn = 0; break;
            case EditorWindow.Key.End: _console.DetailOffset = Math.Max(0, _console.DetailLines.Length - view.DetailRows); break;
        }
        _dirty = true;
    }

    private bool EditConsoleSearch(uint character)
    {
        if (character == 1)
        {
            _console.SearchSelectAll = true;
            _dirty = true;
            return true;
        }
        if (character == 3)
        {
            if (_console.SearchSelectAll) GUIUtility.systemCopyBuffer = _console.Search;
            return true;
        }
        string text = character == 22 ? GUIUtility.systemCopyBuffer.ReplaceLineEndings(" ") :
            character is >= 32 and <= char.MaxValue ? ((char)character).ToString() : "";
        if (text.Length == 0) return false;
        if (_console.SearchSelectAll) ResetConsoleSearch();
        int length = Math.Min(text.Length, ConsoleSearchLimit - _console.Search.Length);
        _console.Search = _console.Search.Insert(_console.SearchCaret, text[..length]);
        _console.SearchCaret += length;
        InvalidateConsoleFilter();
        return true;
    }

    private bool MoveConsoleSearchCaret(EditorWindow.Key key)
    {
        int cursor = _console.SearchCaret;
        switch (key)
        {
            case EditorWindow.Key.Left: _console.SearchCaret = _console.SearchSelectAll ? 0 : PreviousSearchPosition(cursor); break;
            case EditorWindow.Key.Right: _console.SearchCaret = _console.SearchSelectAll ? _console.Search.Length : NextSearchPosition(cursor); break;
            case EditorWindow.Key.Home: _console.SearchCaret = 0; break;
            case EditorWindow.Key.End: _console.SearchCaret = _console.Search.Length; break;
            case EditorWindow.Key.Backspace:
            case EditorWindow.Key.Delete:
                if (_console.SearchSelectAll) ResetConsoleSearch();
                else
                {
                    int start = key == EditorWindow.Key.Backspace ? PreviousSearchPosition(cursor) : cursor;
                    int end = key == EditorWindow.Key.Delete ? NextSearchPosition(cursor) : cursor;
                    _console.Search = _console.Search.Remove(start, end - start);
                    _console.SearchCaret = start;
                }
                InvalidateConsoleFilter();
                break;
            case EditorWindow.Key.Enter:
                SetConsoleFocus(ConsoleFocus.Entries);
                break;
            default: return false;
        }
        _console.SearchSelectAll = false;
        _dirty = true;
        return true;
    }

    private int PreviousSearchPosition(int position) => position <= 0 ? 0 :
        position - (position >= 2 && char.IsSurrogatePair(_console.Search, position - 2) ? 2 : 1);
    private int NextSearchPosition(int position) => position >= _console.Search.Length ? _console.Search.Length :
        position + (position + 1 < _console.Search.Length && char.IsSurrogatePair(_console.Search, position) ? 2 : 1);

    private void ResetConsoleSearch()
    {
        _console.Search = "";
        _console.SearchCaret = 0;
        _console.SearchSelectAll = false;
    }

    private void InvalidateConsoleFilter()
    {
        _console.ListOffset = 0;
        _console.FilterChanged = true;
        _dirty = true;
    }
}
