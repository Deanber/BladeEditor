using System.Diagnostics;
using System.Globalization;
using BladeEditor.Diagnostics;
using BladeEditor.EditorUI;
using BladeEditor.Panels;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private const uint ConsoleCanvas = 0xff1e1e1e, ConsoleSurfaceColor = 0xff252526, ConsoleDivider = 0xff3f3f46,
        ConsoleHover = 0xff2b2e32, ConsoleSelected = 0xff2f4354;
    private const float ConsoleRowHeight = 22, ConsoleScrollSize = 9;
    private float ConsoleDetailLineHeight => Math.Max(17, MathF.Ceiling(_window.FontPoints * 1.65f));
    private const int ConsoleSearchLimit = 512;
    private enum ConsoleFocus { None, Search, Entries, Details }
    private enum ConsoleDrag { None, Splitter, Entries, DetailVertical, DetailHorizontal, DetailSelection }
    private readonly record struct ConsoleTextPoint(int Line, int Column) : IComparable<ConsoleTextPoint>
    {
        public int CompareTo(ConsoleTextPoint other) => Line == other.Line ? Column.CompareTo(other.Column) : Line.CompareTo(other.Line);
    }
    private sealed record ConsoleLayout(DockRect Content, DockRect Search, DockRect List, DockRect Detail, DockRect Splitter,
        DockRect ListScroll, DockRect DetailScroll, DockRect HorizontalScroll, int VisibleRows, int DetailRows,
        int DetailColumns, float GlyphWidth);

    private sealed class ConsoleState
    {
        internal string? SettingsPath;
        internal ConsolePreferences Preferences = new();
        internal long Version = -1;
        internal EditorLogEntry[] Entries = [], Shown = [];
        internal readonly bool[] VisibleLevels = [true, true, true];
        internal readonly int[] Counts = new int[3];
        internal string Search = "";
        internal int SearchCaret;
        internal bool SearchSelectAll, FilterChanged = true, AutoScroll = true, FollowTail = true;
        internal int ListOffset, DetailOffset, DetailColumn;
        internal float ListRatio = .75f;
        internal EditorLogEntry? Selected;
        internal string DetailText = "";
        internal string[] DetailLines = [];
        internal int DetailLength;
        internal (ConsoleTextPoint Start, ConsoleTextPoint End)? Selection;

        internal bool Refresh()
        {
            long version = EditorDebug.Version;
            if (Version == version && !FilterChanged) return false;
            long newest = Entries.LastOrDefault()?.Sequence ?? 0;
            long? first = Shown.ElementAtOrDefault(ListOffset)?.Sequence;
            if (Version != version)
            {
                Entries = EditorDebug.GetSnapshot();
                Array.Clear(Counts);
                foreach (var entry in Entries) Counts[(int)entry.Level]++;
                Version = version;
            }
            string query = Search.Trim();
            Shown = Entries.Where(entry => VisibleLevels[(int)entry.Level] && (query.Length == 0 ||
                entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.StackTrace.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (Selected is { } selected && !Shown.Any(entry => entry.Sequence == selected.Sequence)) Select(null);
            if (AutoScroll && Shown.LastOrDefault()?.Sequence > newest) FollowTail = true;
            else if (first.HasValue)
            {
                int index = Array.FindIndex(Shown, entry => entry.Sequence >= first.Value);
                ListOffset = index < 0 ? Math.Max(0, Shown.Length - 1) : index;
            }
            FilterChanged = false;
            return true;
        }

        internal void Select(EditorLogEntry? entry)
        {
            if (Selected?.Sequence == entry?.Sequence) return;
            Selected = entry;
            DetailText = entry == null ? "" :
                $"[{entry.Timestamp.LocalDateTime:yyyy-MM-dd HH:mm:ss.fff}] {entry.Level} · Thread {entry.ThreadId}" + Environment.NewLine +
                entry.Message + (entry.StackTrace.Length == 0 ? "" : Environment.NewLine + Environment.NewLine +
                    "--- Stack Trace ---" + Environment.NewLine + entry.StackTrace);
            DetailLines = entry == null ? [] : DetailText.ReplaceLineEndings("\n").Replace("\t", "    ").Split('\n');
            DetailLength = DetailLines.Length == 0 ? 0 : DetailLines.Max(line => line.Length);
            DetailOffset = DetailColumn = 0;
            Selection = null;
        }

        internal (ConsoleTextPoint Begin, ConsoleTextPoint End)? SelectedRange()
        {
            if (Selection is not { } range || range.Start == range.End) return null;
            return range.Start.CompareTo(range.End) < 0 ? (range.Start, range.End) : (range.End, range.Start);
        }

        internal string CopyDetails(bool selectionOnly)
        {
            if (!selectionOnly || SelectedRange() is not { } range) return DetailText;
            var (begin, end) = range;
            if (begin.Line == end.Line) return DetailLines[begin.Line][begin.Column..end.Column];
            return string.Join(Environment.NewLine, new[] { DetailLines[begin.Line][begin.Column..] }
                .Concat(DetailLines.Skip(begin.Line + 1).Take(end.Line - begin.Line - 1))
                .Append(DetailLines[end.Line][..end.Column]));
        }
    }

    private readonly ConsoleState _console = new();
    private long _consolePoll;

    private void LoadConsolePreferences(string projectDirectory)
    {
        _consoleSettings = null;
        _console.SettingsPath = ConsolePreferences.ProjectPath(projectDirectory);
        _console.Preferences = ConsolePreferences.Load(_console.SettingsPath);
        _console.Preferences.ApplyStackTraces();
        _console.Select(null);
        _dirty = true;
    }

    private void PollConsole()
    {
        if (!Surfaces().Any(surface => surface.Console != null)) return;
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_consolePoll, now).TotalMilliseconds < 100) return;
        _consolePoll = now;
        _dirty |= _console.Refresh();
    }

    private void DrawConsole(DockRect content)
    {
        if (content.IsEmpty) return;
        _console.Refresh();
        Fill(content.X, content.Y, content.W, content.H, ConsoleCanvas);
        var (toolbarBottom, search) = DrawConsoleToolbar(content);
        float footer = Math.Max(toolbarBottom, content.Bottom - 20);
        float available = Math.Max(0, footer - toolbarBottom);
        float headerHeight = available >= 24 ? 24 : 0;
        float workspaceHeight = Math.Max(0, available - headerHeight);
        float splitHeight = workspaceHeight >= 26 ? 5 : 0;
        float minimum = Math.Min(36, Math.Max(0, workspaceHeight - splitHeight) / 2);
        float listHeight = Math.Clamp(workspaceHeight * _console.ListRatio, minimum,
            Math.Max(minimum, workspaceHeight - splitHeight - minimum));
        var header = new DockRect(content.X, toolbarBottom, content.W, headerHeight);
        var splitter = new DockRect(content.X, header.Bottom + listHeight, content.W, splitHeight);
        var list = new DockRect(content.X, header.Bottom, content.W, listHeight);
        var detail = new DockRect(content.X, splitter.Bottom, content.W, Math.Max(0, footer - splitter.Bottom));
        int visibleRows = (int)(list.H / ConsoleRowHeight);
        int listMax = Math.Max(0, _console.Shown.Length - Math.Max(1, visibleRows));
        var listScroll = listMax > 0 && list.H >= ConsoleScrollSize * 2
            ? new DockRect(list.Right - ConsoleScrollSize, list.Y, ConsoleScrollSize, list.H) : default;
        if (!listScroll.IsEmpty) list = list with { W = list.W - ConsoleScrollSize };
        _console.ListOffset = _console.FollowTail ? listMax : Math.Clamp(_console.ListOffset, 0, listMax);
        if (visibleRows > 0) _console.FollowTail = false;

        float glyphWidth = Math.Max(1, _window.MeasureTextWidth("M", Theme.Font, monospace: true));
        int detailRows = Math.Max(0, (int)((detail.H - 6) / ConsoleDetailLineHeight));
        int detailColumns = Math.Max(1, (int)((detail.W - 12) / glyphWidth));
        bool vertical = detail.H > 24 && _console.DetailLines.Length > detailRows;
        if (vertical) detailColumns = Math.Max(1, (int)((detail.W - 12 - ConsoleScrollSize) / glyphWidth));
        bool horizontal = detail.H > 24 && _console.DetailLength > detailColumns;
        if (horizontal)
        {
            detailRows = Math.Max(0, (int)((detail.H - 6 - ConsoleScrollSize) / ConsoleDetailLineHeight));
            if (!vertical && _console.DetailLines.Length > detailRows)
            {
                vertical = true;
                detailColumns = Math.Max(1, (int)((detail.W - 12 - ConsoleScrollSize) / glyphWidth));
            }
        }
        var detailScroll = vertical ? new DockRect(detail.Right - ConsoleScrollSize, detail.Y,
            ConsoleScrollSize, detail.H - (horizontal ? ConsoleScrollSize : 0)) : default;
        var hScroll = horizontal ? new DockRect(detail.X, detail.Bottom - ConsoleScrollSize,
            detail.W - (vertical ? ConsoleScrollSize : 0), ConsoleScrollSize) : default;
        detail = detail with { W = detail.W - (vertical ? ConsoleScrollSize : 0), H = detail.H - (horizontal ? ConsoleScrollSize : 0) };
        int detailMax = Math.Max(0, _console.DetailLines.Length - Math.Max(1, detailRows));
        int columnMax = Math.Max(0, _console.DetailLength - detailColumns);
        _console.DetailOffset = Math.Clamp(_console.DetailOffset, 0, detailMax);
        _console.DetailColumn = Math.Clamp(_console.DetailColumn, 0, columnMax);
        _surface.Console = new(content, search, list, detail, splitter, listScroll, detailScroll, hScroll,
            visibleRows, detailRows, detailColumns, glyphWidth);

        DrawConsoleEntries(header, list, visibleRows);
        Fill(splitter.X, splitter.Y, splitter.W, splitter.H, _surface.ConsoleDragMode == ConsoleDrag.Splitter ? Theme.Focus : ConsoleDivider);
        DrawConsoleDetails(detail, detailRows, detailColumns, glyphWidth);
        DrawConsoleScrollBar(listScroll, listMax, _console.ListOffset, visibleRows);
        DrawConsoleScrollBar(detailScroll, detailMax, _console.DetailOffset, detailRows);
        DrawConsoleScrollBar(hScroll, columnMax, _console.DetailColumn, detailColumns, horizontal: true);
        if (footer + 20 <= content.Bottom)
        {
            Fill(content.X, footer, content.W, 1, ConsoleDivider);
            Text(content.X + 6, footer + 1, content.W - 12, 19,
                $"{_console.Shown.Length} shown · {_console.Entries.Length}/{EditorDebug.Capacity} retained", Secondary, Theme.Font);
        }
    }

    private (float Bottom, DockRect Search) DrawConsoleToolbar(DockRect content)
    {
        const float gap = 4, height = 24, rowHeight = 29;
        float x = content.X + gap, y = content.Y + gap, right = content.Right - gap;
        float left = x;
        DockRect Search = default;
        ToolbarButton("Clear", ClearConsole);
        foreach (var level in ConsolePreferences.Levels)
        {
            int index = (int)level;
            string caption = level switch { EditorLogLevel.Log => "Logs", EditorLogLevel.Warning => "Warnings", _ => "Errors" };
            ToolbarButton($"{caption} ({_console.Counts[index]})", () =>
            {
                _console.VisibleLevels[index] = !_console.VisibleLevels[index];
                _console.FilterChanged = true;
            }, _console.VisibleLevels[index], _console.Preferences.Colors[index]);
        }
        Search = Place(168);
        bool focused = _surface.ConsoleFocusMode == ConsoleFocus.Search;
        if (!Search.IsEmpty)
        {
            DrawBox(Search, focused && _console.SearchSelectAll ? ConsoleSelected : ConsoleCanvas, focused ? Theme.Focus : ConsoleDivider);
            string before = _console.Search[.._console.SearchCaret];
            string after = _console.Search[_console.SearchCaret..];
            string text = focused && !_console.SearchSelectAll ? before + "│" + after : _console.Search;
            Text(Search.X + 7, Search.Y, Search.W - 14, Search.H,
                text.Length == 0 ? "Search" : text, text.Length == 0 ? Secondary : Ink, Theme.Font);
        }
        ToolbarButton("Auto scroll", () =>
        {
            _console.AutoScroll = !_console.AutoScroll;
            _console.FollowTail = _console.AutoScroll;
        }, _console.AutoScroll);
        ToolbarButton("Settings", OpenConsoleSettings);
        float bottom = Math.Min(content.Bottom, y + rowHeight);
        Fill(content.X, bottom - 1, content.W, 1, ConsoleDivider);
        return (bottom, Search);

        DockRect Place(float width)
        {
            width = Math.Min(width, Math.Max(0, right - left));
            if (x > left && x + width > right)
            {
                x = left;
                y += rowHeight;
            }
            if (x == left) Fill(content.X, y - gap, content.W, Math.Min(rowHeight, content.Bottom - y + gap), ConsoleSurfaceColor);
            var bounds = new DockRect(x, y, width, height);
            x += width + gap;
            return bounds.Bottom <= content.Bottom ? bounds : default;
        }

        void ToolbarButton(string label, Action action, bool? selected = null, uint color = Ink)
        {
            float width = _window.MeasureTextWidth(label, Theme.Font) + (selected == null ? 17 : 28);
            var box = Place(width);
            if (box.IsEmpty) return;
            bool hover = _cursorPoint is { } pointer && box.Contains(pointer.X, pointer.Y);
            DrawBox(box, selected == true ? ConsoleSelected : hover ? ConsoleHover : ConsoleCanvas, ConsoleDivider);
            if (selected != null)
            {
                var tick = new DockRect(box.X + 5, box.Y + 6, 12, 12);
                DrawBox(tick, selected == true ? Theme.Selected : ConsoleCanvas, ConsoleDivider);
                if (selected == true) Text(tick.X + 2, tick.Y, 10, tick.H, "✓", Ink, 7.5f);
            }
            float indent = selected == null ? 8 : 21;
            Text(box.X + indent, box.Y, box.W - indent - 4, box.H, label, color, Theme.Font);
            _hit.Add((box.X, box.Y, box.W, box.H, action));
            _buttonCursorBounds.Add(box);
        }
    }

    private void DrawConsoleEntries(DockRect header, DockRect list, int visible)
    {
        float width = list.W;
        float time = width >= 304 ? 94 : width >= 215 ? 63 : 0;
        float type = width >= 144 ? 69 : width >= 90 ? 49 : 0;
        float thread = width >= 304 ? 57 : 0;
        Fill(header.X, header.Y, header.W, header.H, ConsoleSurfaceColor);
        DrawColumns(header, ["Time", "Type", "Thread", "Message"], Ink);
        Fill(header.X, header.Bottom - 1, header.W, 1, ConsoleDivider);
        for (int i = 0; i < visible && i + _console.ListOffset < _console.Shown.Length; ++i)
        {
            var entry = _console.Shown[i + _console.ListOffset];
            var bounds = new DockRect(list.X, list.Y + i * ConsoleRowHeight, list.W, ConsoleRowHeight);
            bool selected = _console.Selected?.Sequence == entry.Sequence;
            bool hover = _cursorPoint is { } pointer && bounds.Contains(pointer.X, pointer.Y);
            if (selected || hover) Fill(bounds.X, bounds.Y, bounds.W, bounds.H, selected ? ConsoleSelected : ConsoleHover);
            uint color = _console.Preferences.Colors[(int)entry.Level];
            DrawColumns(bounds,
            [
                entry.Timestamp.LocalDateTime.ToString(time == 63 ? "HH:mm:ss" : "HH:mm:ss.fff", CultureInfo.InvariantCulture),
                entry.Level.ToString(),
                entry.ThreadId.ToString(CultureInfo.InvariantCulture),
                entry.Message.ReplaceLineEndings(" ")
            ], color);
        }

        void DrawColumns(DockRect bounds, string[] labels, uint color)
        {
            float x = bounds.X;
            Column(time, labels[0]);
            Column(type, labels[1]);
            Column(thread, labels[2]);
            Text(x + 6, bounds.Y, bounds.Right - x - 10, bounds.H, labels[3], color, Theme.Font);

            void Column(float span, string text)
            {
                if (span <= 0) return;
                Text(x + 6, bounds.Y, span - 9, bounds.H, text, color, Theme.Font);
                if (bounds == header) Fill(x + span - 1, bounds.Y + 4, 1, bounds.H - 8, ConsoleDivider);
                x += span;
            }
        }
    }

    private void DrawConsoleDetails(DockRect bounds, int visible, int columns, float glyphWidth)
    {
        if (bounds.IsEmpty || _console.Selected == null) return;
        var selected = _console.SelectedRange();
        uint color = _console.Preferences.Colors[(int)_console.Selected.Level];
        _window.SetClip(bounds.X, bounds.Y, bounds.W, bounds.H);
        try
        {
            for (int row = 0; row < visible && row + _console.DetailOffset < _console.DetailLines.Length; row++)
            {
                int lineIndex = row + _console.DetailOffset;
                string line = _console.DetailLines[lineIndex];
                int start = Math.Min(_console.DetailColumn, line.Length);
                int count = Math.Min(columns + 1, line.Length - start);
                float left = bounds.X + 6, top = bounds.Y + 3 + row * ConsoleDetailLineHeight;
                if (selected is { } range && lineIndex >= range.Begin.Line && lineIndex <= range.End.Line)
                {
                    int begin = lineIndex == range.Begin.Line ? range.Begin.Column : 0;
                    int end = lineIndex == range.End.Line ? range.End.Column : line.Length + 1;
                    float offset = Math.Max(0, begin - start) * glyphWidth;
                    float selectionWidth = (Math.Min(start + columns + 1, end) - Math.Max(start, begin)) * glyphWidth;
                    Fill(left + offset, top, selectionWidth, ConsoleDetailLineHeight, ConsoleSelected);
                }
                if (count > 0) _window.PaintCode(left, top, bounds.W + glyphWidth, ConsoleDetailLineHeight,
                    color, line.Substring(start, count), Theme.Font);
            }
        }
        finally { _window.ClearClip(); }
    }

    private void DrawConsoleScrollBar(DockRect track, int max, int offset, int visible, bool horizontal = false)
    {
        if (track.IsEmpty || max <= 0) return;
        Fill(track.X, track.Y, track.W, track.H, ConsoleSurfaceColor);
        float length = horizontal ? track.W : track.H;
        float thumb = Math.Min(length, Math.Max(12, length * visible / (max + Math.Max(1, visible))));
        float start = (length - thumb) * offset / max;
        if (horizontal) Fill(track.X + start, track.Y + 2, thumb, track.H - 4, Secondary);
        else Fill(track.X + 2, track.Y + start, track.W - 4, thumb, Secondary);
    }

    private void ClearConsole()
    {
        EditorDebug.Clear();
        _console.Select(null);
        _console.ListOffset = 0;
        _console.FollowTail = _console.AutoScroll;
        _console.Refresh();
        _dirty = true;
    }
}
