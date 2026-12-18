using BladeEditor.EditorUI;
using BladeEditor.Extensibility;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private const uint InspectorSection = 0xff22272d, InspectorBorder = 0xff3b454f;
    private const uint InspectorLabel = 0xffbac4ce, InspectorInput = 0xff191d22;
    private sealed record InspectorSliderHit(DockRect Bounds, Action<float> Apply, bool Vertical = false);

    private void DrawInspectorRow(InspectorFields.Row row, DockRect bounds, float labelLimit)
    {
        if (bounds.W < 12) return;
        using var context = row.Host == null ? null : EditorContext.Use(row.Host);
        if (row.Kind == InspectorKind.Toggle && row.Read != null)
        {
            DrawInspectorCheck(new(bounds.X + 3, bounds.Y + 3, 17, 17), row.Selected!());
            Text(bounds.X + 27, bounds.Y, bounds.W - 30, bounds.H, row.Read(), Ink, Theme.Font);
            InspectorHit(bounds, row.Action!);
            return;
        }
        if (row.Kind == InspectorKind.Identity)
        {
            var check = new DockRect(bounds.X + 3, bounds.Y + 4, 17, 17);
            var name = new DockRect(bounds.X + 29, bounds.Y + 1, bounds.W - 31, 22);
            DrawInspectorCheck(check, row.Selected!());
            InspectorHit(check, row.Action!);
            DrawInspectorValue(name, row.Read!());
            InspectorHit(name, () => BeginInspectorEdit(name, row.Title, row.Read!(), row.Write!, false));
            return;
        }
        if (row.Kind == InspectorKind.Preview && row.Preview is { } image)
        {
            float height = bounds.H - 8, width = height * image.Width / image.Height;
            float left = bounds.X + Math.Max(0, (bounds.W - width) / 2);
            DrawBox(new(bounds.X, bounds.Y, bounds.W, bounds.H), InspectorInput, InspectorBorder);
            if (ClipRow(left, bounds.Y + 4, ref width, height))
                _window.PaintImage(row.ImageId, left, bounds.Y + 4, width, height, image);
            return;
        }
        if (row.Kind is InspectorKind.Header or InspectorKind.Note)
        {
            if (row.Kind == InspectorKind.Header)
            {
                Fill(bounds.X, bounds.Bottom - 3, bounds.W, 1, InspectorBorder);
                _window.PaintText(bounds.X + 3, bounds.Y, bounds.W - 6, bounds.H - 2, Ink,
                    row.Title.ReplaceLineEndings(" "), Theme.Body, 600);
            }
            else Text(bounds.X + 3, bounds.Y, bounds.W - 6, bounds.H, row.Title, Secondary, Theme.Font);
            return;
        }
        if (row.Kind is InspectorKind.Group or InspectorKind.Component)
        {
            var header = bounds with { H = bounds.H - 3 };
            var menu = header with { X = header.Right - 26, W = 26 };
            DrawBox(header, InspectorSection, InspectorBorder);
            DrawChevron(new(header.X + 5, header.Y, 16, header.H), row.Selected?.Invoke() == true, InspectorLabel);
            Text(header.X + 25, header.Y, header.W - (row.Menu == null ? 32 : 54), header.H,
                row.Title, Ink, Theme.Font);
            InspectorHit(header with { W = header.W - (row.Menu == null ? 0 : 26) }, row.Action!);
            if (row.Menu is { } open)
            {
                if (header.W >= 50)
                {
                    Text(menu.X + 6, menu.Y, 16, menu.H, "⋯", Ink, Theme.Heading);
                    InspectorHit(menu, () => open(menu));
                }
                _surface.InspectorContextHits.Add((header, () => open(header)));
            }
            return;
        }
        if (row.Kind == InspectorKind.Button)
        {
            string caption = row.Read!();
            float buttonWidth = Math.Min(bounds.W, Math.Max(78, _window.MeasureTextWidth(caption, Theme.Font) + 24));
            var button = new DockRect(bounds.X + (bounds.W - buttonWidth) / 2, bounds.Y + 1, buttonWidth, 21);
            DrawBox(button, Theme.Control, InspectorBorder);
            Text(button.X + 10, button.Y, button.W - 19, button.H, caption, Ink, Theme.Font);
            InspectorHit(button, row.Action!);
            return;
        }

        float labelWidth = Math.Min(labelLimit, bounds.W / 3);
        Text(bounds.X + 3, bounds.Y, labelWidth - 5, bounds.H, row.Title, InspectorLabel, Theme.Font);
        var value = new DockRect(bounds.X + labelWidth, bounds.Y + 1, bounds.W - labelWidth - 2, 21);
        if (row.AssetDrop != null) RegisterInspectorDrop(row, value);
        switch (row.Kind)
        {
            case InspectorKind.Value:
                Text(value.X + 5, value.Y, value.W - 6, value.H, row.Read!(), Ink, Theme.Font);
                break;
            case InspectorKind.Toggle:
                var check = new DockRect(value.X, value.Y + 2, 17, 17);
                DrawInspectorCheck(check, row.Selected!());
                InspectorHit(bounds, row.Action!);
                break;
            case InspectorKind.Choice:
                DrawInspectorValue(value, row.Read!(), dropdown: true);
                InspectorHit(value, () => OpenInspectorOptions(value, row.Options!(), row.Host));
                break;
            case InspectorKind.Input:
                DrawInspectorValue(value, row.Read!());
                InspectorHit(value, () => BeginInspectorEdit(value, row.Hint ?? row.Title, row.Read!(), row.Write!, row.Multiline));
                break;
            case InspectorKind.Color:
            case InspectorKind.Tuple:
                DrawInspectorChannels(row, value);
                break;
            case InspectorKind.Slider:
                DrawInspectorSlider(row, value);
                break;
        }
    }

    private void DrawInspectorCheck(DockRect check, bool on)
    {
        DrawBox(check, on ? Theme.Selected : InspectorInput, on ? Theme.Focus : InspectorBorder);
        if (on) Text(check.X + 3, check.Y, 13, check.H, "✓", Ink, Theme.Font);
    }

    private void DrawInspectorValue(DockRect rect, string text, bool dropdown = false)
    {
        if (rect.IsEmpty) return;
        DrawBox(rect, InspectorInput, InspectorBorder);
        Text(rect.X + 5, rect.Y, rect.W - (dropdown ? 24 : 9), rect.H, text.ReplaceLineEndings(" "), Ink, Theme.Font);
        if (dropdown) DrawChevron(new(rect.Right - 20, rect.Y, 18, rect.H), down: true, InspectorLabel);
    }

    private void DrawInspectorChannels(InspectorFields.Row row, DockRect rect)
    {
        if (row.ReadColor != null && rect.W >= 68)
        {
            var color = row.ReadColor();
            uint Byte(float channel) => (uint)Math.Clamp(MathF.Round(float.IsFinite(channel) ? channel * 255 : 0), 0, 255);
            DrawBox(new(rect.X, rect.Y, 18, rect.H), 0xff000000 | Byte(color.R) << 16 | Byte(color.G) << 8 | Byte(color.B), InspectorBorder);
            rect = rect with { X = rect.X + 22, W = rect.W - 22 };
        }
        var channels = row.Channels!;
        float width = (rect.W - 3 * (channels.Length - 1)) / channels.Length;
        foreach (var channel in channels)
        {
            var field = rect with { W = width };
            if (width >= 22)
            {
                Text(field.X, field.Y, 11, field.H, channel.Name, InspectorLabel, 8.3f);
                field = field with { X = field.X + 11, W = field.W - 11 };
            }
            DrawInspectorValue(field, channel.Read());
            InspectorHit(rect with { W = width }, () => BeginInspectorEdit(field, $"{row.Title} {channel.Name}", channel.Read(), channel.Write, false));
            rect = rect with { X = rect.X + width + 3 };
        }
    }

    private void DrawInspectorSlider(InspectorFields.Row row, DockRect value)
    {
        var range = row.Slider!;
        float current = (float)Math.Clamp((range.Read() - range.Min) / (range.Max - range.Min), 0, 1);
        if (!float.IsFinite(current)) current = 0;
        float readoutWidth = Math.Min(48, value.W * .4f);
        var track = value with { W = value.W - readoutWidth - 4 };
        var readout = value with { X = value.Right - readoutWidth, W = readoutWidth };
        float fraction = _surface.InspectorSliderDrag is { } drag && drag.Hit.Bounds == track ? drag.Fraction : current;
        Fill(track.X, track.Y + 9, track.W, 4, InspectorBorder);
        Fill(track.X, track.Y + 9, track.W * fraction, 4, Theme.Focus);
        Fill(track.X + Math.Max(0, (track.W - 7) * fraction), track.Y + 5, 7, 12, Ink);
        DrawInspectorValue(readout, row.Read!());
        if (track.W > 7 && (_panelClip == null || track.Y >= _panelClip.Value.Y && track.Bottom <= _panelClip.Value.Bottom))
            _surface.InspectorSliders.Add(new(track, value =>
            {
                using var context = row.Host == null ? null : EditorContext.Use(row.Host);
                range.Write(range.Min + (range.Max - range.Min) * value);
            }));
    }

    private bool HandleInspectorInput(EditorWindow.Input input)
    {
        if (input.Kind == EditorWindow.InputKind.PointerDown && input.Button == 0)
            _surface.CancelledInspectorSlider = false;
        if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 0 && _surface.CancelledInspectorSlider)
        {
            _surface.CancelledInspectorSlider = false;
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape &&
            _surface.InspectorSliderDrag != null)
        {
            _surface.InspectorSliderDrag = null;
            _surface.CancelledInspectorSlider = true;
            _dirty = true;
            return true;
        }
        if (input.Kind is EditorWindow.InputKind.PointerCancel or EditorWindow.InputKind.FocusLost)
        {
            if (_surface.InspectorSliderDrag != null) _dirty = true;
            _surface.InspectorSliderDrag = null;
            return false;
        }
        if (_bounds.Scale <= 0 || MenuOpen || _edit != null) return false;
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 1 &&
            _surface.InspectorContextHits.FindLast(hit => hit.Bounds.Contains(x, y)).Open is { } menu)
        {
            menu();
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.PointerDown && input.Button == 0 &&
            _surface.InspectorSliders.FindLast(item => item.Bounds.Contains(x, y)) is { } slider)
        {
            _surface.InspectorSliderDrag = (slider, SliderValue(slider));
            if (slider.Vertical) slider.Apply(SliderValue(slider));
            _dirty = true;
            return true;
        }
        if (_surface.InspectorSliderDrag is not { } drag) return false;
        if (input.Kind == EditorWindow.InputKind.PointerMove)
        {
            _surface.InspectorSliderDrag = (drag.Hit, SliderValue(drag.Hit));
            if (drag.Hit.Vertical) drag.Hit.Apply(SliderValue(drag.Hit));
            _dirty = true;
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 0)
        {
            _surface.InspectorSliderDrag = null;
            try { using var scope = _document.EnterScope(); drag.Hit.Apply(SliderValue(drag.Hit)); }
            catch (Exception error) { Log(error.Message); }
            _dirty = true;
            return true;
        }
        return false;

        float SliderValue(InspectorSliderHit hit) => Math.Clamp(hit.Vertical
            ? (y - hit.Bounds.Y) / hit.Bounds.H : (x - hit.Bounds.X) / hit.Bounds.W, 0, 1);
    }

    private void InspectorHit(DockRect bounds, Action action)
    {
        float width = bounds.W;
        if (!ClipRow(bounds.X, bounds.Y, ref width, bounds.H)) return;
        var host = EditorContext.CurrentHost;
        _hit.Add((bounds.X, bounds.Y, width, bounds.H, host == null ? action : () =>
        {
            using var context = EditorContext.Use(host);
            action();
        }));
        _buttonCursorBounds.Add(bounds with { W = width });
    }

    private void OpenInspectorOptions(DockRect anchor, IReadOnlyList<InspectorFields.Option> options, IEditorHost? host)
    {
        const string root = "InspectorOptions";
        var menu = new EditorMenuRegistry();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            string title = option.Name.Replace('/', '∕').Replace('\\', '∖').Trim();
            if (title.Length == 0) title = "None";
            string label = title;
            for (int suffix = 2; !used.Add(label); suffix++) label = $"{title} ({suffix})";
            menu.Register($"{root}/{label}", () =>
            {
                using var context = host == null ? null : EditorContext.Use(host);
                option.Apply();
            }, isChecked: option.Checked);
        }
        if (options.Count == 0) menu.Register(root + "/No options", () => { }, canExecute: () => false);
        OpenContextMenu(root, anchor, menu);
    }

    private void BeginInspectorEdit(DockRect bounds, string title, string value, Func<string, bool> write, bool multiline)
    {
        EditText(title, value, next =>
        {
            if (!write(next)) throw new ArgumentException(title);
        }, preserveWhitespace: true, selectAll: true);
        _surface.InlineInspectorEdit = multiline ? null : bounds;
        _surface.MultilineEdit = multiline;
    }
}
