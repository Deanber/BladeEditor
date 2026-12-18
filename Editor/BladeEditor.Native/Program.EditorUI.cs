using BladeEditor.EditorUI;
using BladeEditor.Extensibility;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private readonly record struct ControlHit(string Panel, Element Element, DockRect Bounds, Action? Activate, CursorStyle Cursor);
    private readonly Dictionary<string, float> _controlScroll = new(StringComparer.Ordinal);

    private void DrawEditorUI(string id, Element root, DockRect content, IEditorHost? host = null)
    {
        if (content.IsEmpty) return;
        Fill(content.X, content.Y, content.W, content.H, Theme.Surface);
        const float scrollbar = 8;
        var layout = new List<(Element Element, DockRect Bounds, bool Enabled)>();
        float total = Arrange(root, content.X, 0, Math.Max(0, content.W - scrollbar), true);
        float limit = _controlScrollLimits[id] = Math.Max(0, total - content.H);
        float scroll = _controlScroll[id] = Math.Clamp(_controlScroll.GetValueOrDefault(id), 0, limit);
        foreach (var item in layout)
        {
            var row = item.Bounds with { Y = content.Y + item.Bounds.Y - scroll };
            if (item.Element is Stack { Background: { } background })
            {
                float top = Math.Max(content.Y, row.Y);
                Fill(row.X, top, row.W, Math.Min(content.Bottom, row.Bottom) - top, background);
            }
            if (row.IsEmpty || row.Y < content.Y || row.Bottom > content.Bottom) continue;
            DrawEditorControl(id, item.Element, row, item.Enabled, host);
        }
        if (limit > 0)
        {
            float height = Math.Min(content.H, Math.Max(16, content.H * content.H / total));
            float top = content.Y + scroll / limit * (content.H - height);
            Fill(content.Right - 6, content.Y, 4, content.H, Theme.Input);
            Fill(content.Right - 6, top, 4, height, Theme.Divider);
        }

        float Arrange(Element element, float x, float y, float width, bool enabled)
        {
            if (!element.Visible) return 0;
            if (element.Width is { } fixedWidth) width = Math.Min(width, Size(fixedWidth));
            enabled &= element.Enabled;
            if (element is not Stack stack)
            {
                float height = element.Height is { } fixedHeight ? Size(fixedHeight) :
                    element is Divider ? 1 : Theme.ControlHeight;
                layout.Add((element, new(x, y, width, height), enabled));
                return height;
            }

            int index = layout.Count;
            layout.Add(default);
            var children = stack.Children.Where(child => child.Visible).ToArray();
            float padding = Math.Min(width / 2, Size(stack.Padding));
            float gap = Size(stack.Gap);
            float inner = width - padding * 2;
            float extent = 0;
            if (stack.Direction == Direction.Horizontal)
            {
                float available = Math.Max(0, inner - gap * Math.Max(0, children.Length - 1));
                float fixedTotal = children.Sum(child => Size(child.Width ?? 0));
                int flexible = children.Count(child => child.Width == null);
                float left = x + padding;
                float right = left + inner;
                foreach (var child in children)
                {
                    float allocation = child.Width is { } childWidth
                        ? Size(childWidth) * (fixedTotal > available ? available / fixedTotal : 1)
                        : Math.Max(0, available - fixedTotal) / flexible;
                    float childExtent = Arrange(child, left, y + padding, Math.Min(allocation, Math.Max(0, right - left)), enabled);
                    extent = Math.Max(extent, childExtent);
                    left = Math.Min(right, left + allocation + gap);
                }
            }
            else
            {
                foreach (var child in children)
                {
                    extent += Arrange(child, x + padding, y + padding + extent, inner, enabled) + gap;
                }
                if (children.Length != 0) extent -= gap;
            }
            float stackHeight = Math.Max(extent + padding * 2, Size(stack.Height ?? 0));
            layout[index] = (stack, new(x, y, width, stackHeight), enabled);
            return stackHeight;
        }

        static float Size(float value) => float.IsFinite(value) ? Math.Max(0, value) : 0;
    }

    private void DrawEditorControl(string id, Element element, DockRect row, bool enabled, IEditorHost? host)
    {
        var target = (id, element);
        bool hovered = _controlPointer is { } point && row.Contains(point.X, point.Y) &&
            EditorPanelAt(point.X, point.Y) == id &&
            !MenuOpen && _edit == null;
        uint foreground = enabled ? Theme.Ink : Theme.Disabled;
        uint background = _controlPressed == target && hovered ? Theme.Pressed : hovered ? Theme.Hover : Theme.Control;
        uint border = _controlFocus == target && enabled ? Theme.Focus : Theme.Divider;
        Action? action = null;
        switch (element)
        {
            case Divider:
                Fill(row.X, row.Y, row.W, row.H, Theme.Divider);
                break;
            case Label label:
                uint color = label.Style switch
                {
                    LabelStyle.Secondary => Theme.Secondary,
                    LabelStyle.Error => Theme.Error,
                    _ => foreground
                };
                Text(row.X, row.Y, row.W, row.H, label.Text, color, label.Style == LabelStyle.Heading ? Theme.Heading : Theme.Font);
                break;
            case Button button:
                DrawBox(row, enabled ? background : Theme.Input, border);
                if (button.Icon != ButtonIcon.None) DrawEditorIcon(button.Icon, row, foreground);
                else if (button.Disclosure is bool expanded)
                {
                    DrawDisclosureTriangle(new(row.X + 4, row.Y, 16, row.H), expanded, foreground);
                    Text(row.X + 23, row.Y, row.W - 27, row.H, button.Text, foreground, Theme.Font);
                }
                else Text(row.X + 8, row.Y, row.W - 16, row.H, button.Text, foreground, Theme.Font);
                action = button.Clicked;
                break;
            case Toggle toggle:
                if (enabled && hovered) Fill(row.X, row.Y, row.W, row.H, Theme.Hover);
                float side = Math.Min(15, Math.Min(row.W, row.H));
                float top = row.Y + (row.H - side) / 2;
                DrawBox(new(row.X, top, side, side), toggle.Value ? Theme.Selected : Theme.Input, border);
                if (toggle.Value) Text(row.X + 2, top, side - 3, side, "✓", foreground, Theme.Font);
                Text(row.X + 21, row.Y, row.W - 21, row.H, toggle.Text, foreground, Theme.Font);
                action = () =>
                {
                    bool next = !toggle.Value;
                    ChangeValue(() => toggle.Value, value => toggle.Value = value, next, toggle.Changed);
                };
                break;
            case TextField field:
                float labelWidth = field.Text.Length == 0 ? 0 : Math.Min(84, row.W * 0.4f);
                Text(row.X, row.Y, labelWidth - 4, row.H, field.Text, foreground, Theme.Font);
                var box = row with { X = row.X + labelWidth, W = row.W - labelWidth };
                DrawBox(box, enabled && hovered && !field.ReadOnly ? Theme.Hover : Theme.Input, border);
                Text(box.X + 6, box.Y, box.W - 12, box.H, field.Value, foreground, Theme.Font);
                if (!field.ReadOnly) action = () => EditText(field.Text.Length == 0 ? "Edit value" : field.Text, field.Value, value =>
                {
                    if (field.Enabled && !field.ReadOnly)
                        ChangeValue(() => field.Value, next => field.Value = next, value, field.Changed);
                }, preserveWhitespace: true, selectAll: true);
                break;
        }
        if (enabled && action != null && host != null)
        {
            var callback = action;
            action = () => { using var context = EditorContext.Use(host); callback(); };
        }
        CursorStyle? cursor = null;
        for (Element? current = element; current != null && cursor == null; current = current.Parent)
            cursor = current.Cursor;
        if (enabled && (cursor != null || action != null) || element.Tooltip.Length != 0)
        {
            CursorStyle style = enabled
                ? cursor ?? (action == null ? CursorShape.Default : element is TextField ? CursorShape.IBeam : CursorShape.Hand)
                : CursorShape.Default;
            _controlHits.Add(new(id, element, row, enabled ? action : null, style));
        }
    }

    private static void ChangeValue<T>(Func<T> read, Action<T> write, T next, Action<T> changed)
    {
        T previous = read();
        if (EqualityComparer<T>.Default.Equals(previous, next)) return;
        write(next);
        try { changed(next); }
        catch { write(previous); throw; }
    }

    private void DrawEditorIcon(ButtonIcon icon, DockRect bounds, uint color)
    {
        if (bounds.W < 14 || bounds.H < 14) return;
        float scale = _bounds.Scale;
        float Snap(float n) => MathF.Round(n * scale) / scale;
        float x = Snap(bounds.X + (bounds.W - 10) / 2);
        float y = Snap(bounds.Y + (bounds.H - 10) / 2);
        if (icon is ButtonIcon.Play or ButtonIcon.Step)
        {
            DrawArrow(bounds with { X = bounds.X + (icon == ButtonIcon.Step ? -1 : 1) },
                ArrowShape.Play, ArrowDirection.Right, 10, color);
            if (icon == ButtonIcon.Step) Fill(x + Snap(9), y, Snap(2), Snap(10), color);
        }
        else if (icon == ButtonIcon.Pause)
        {
            Fill(x, y, Snap(3), Snap(10), color);
            Fill(x + Snap(7), y, Snap(3), Snap(10), color);
        }
        else if (icon == ButtonIcon.Stop) Fill(x, y, Snap(10), Snap(10), color);
    }

    private void DrawBox(DockRect bounds, uint background, uint border)
    {
        Fill(bounds.X, bounds.Y, bounds.W, bounds.H, border);
        Fill(bounds.X + 1, bounds.Y + 1, bounds.W - 2, bounds.H - 2, background);
    }

    private bool HandleEditorUIInput(EditorWindow.Input input)
    {
        if (_bounds.Scale <= 0 || _edit != null || MenuOpen) return false;
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        var hit = EditorControlAt(x, y);
        var target = hit.Element == null ? ((string, Element)?)null : (hit.Panel, hit.Element);
        switch (input.Kind)
        {
            case EditorWindow.InputKind.PointerMove:
                var previous = _controlPointer;
                _controlPointer = (x, y);
                if (!ReferenceEquals(hit.Element, previous is { } point ? EditorControlAt(point.X, point.Y).Element : null))
                    _dirty = true;
                break;
            case EditorWindow.InputKind.PointerCancel:
            case EditorWindow.InputKind.FocusLost:
            case EditorWindow.InputKind.PointerLeave:
                _controlPointer = null;
                _controlPressed = null;
                if (input.Kind == EditorWindow.InputKind.FocusLost) _controlFocus = null;
                _dirty = true;
                break;
            case EditorWindow.InputKind.PointerDown when input.Button == 0:
                _controlPointer = (x, y);
                var newFocus = hit.Activate == null ? null : target;
                if (_controlFocus != newFocus || _controlPressed != newFocus) _dirty = true;
                _controlFocus = _controlPressed = newFocus;
                return _controlPressed != null;
            case EditorWindow.InputKind.PointerUp when input.Button == 0 && _controlPressed != null:
                var pressed = _controlPressed;
                _controlPressed = null;
                _dirty = true;
                if (target == pressed) InvokeControl(hit);
                return true;
            case EditorWindow.InputKind.KeyDown when _controlFocus is { } focused:
                var controls = _controlHits.Where(item => item.Panel == focused.Panel && item.Activate != null).ToList();
                int index = controls.FindIndex(item => ReferenceEquals(item.Element, focused.Element));
                if (index < 0) { _controlFocus = null; break; }
                if (input.Key is EditorWindow.Key.Enter or EditorWindow.Key.Space) InvokeControl(controls[index]);
                else if (input.Key == EditorWindow.Key.Tab)
                    _controlFocus = (focused.Panel, controls[(index + 1) % controls.Count].Element);
                else break;
                _dirty = true;
                return true;
        }
        return false;
    }

    private void InvokeControl(ControlHit hit)
    {
        for (Element? node = hit.Element; node != null; node = node.Parent)
            if (!node.Visible || !node.Enabled) return;
        try { using var scope = _document.EnterScope(); hit.Activate?.Invoke(); }
        catch (Exception error) { Log(error.Message); }
    }

    private string? EditorPanelAt(float x, float y) => _playToolbarBounds.Contains(x, y) ? "play-toolbar" :
        _dockAreas.FindLast(area => area.Bounds.Contains(x, y))?.Group.SelectedTab;

    private ControlHit EditorControlAt(float x, float y)
    {
        string? id = EditorPanelAt(x, y);
        return _controlHits.FindLast(item => item.Panel == id && item.Bounds.Contains(x, y));
    }

    private string? EditorUITooltip()
    {
        if (_controlPointer is not { } point || MenuOpen || _edit != null) return null;
        return EditorControlAt(point.X, point.Y).Element?.Tooltip;
    }
}
