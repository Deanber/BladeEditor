using BladeEditor.Diagnostics;
using BladeEditor.EditorUI;
using BladeEditor.Panels;

namespace BladeEditor;

internal sealed partial class Program
{
    private sealed class ConsoleSettingsView(DockSurface surface, ConsolePreferences draft)
    {
        internal DockSurface Surface { get; } = surface;
        internal ConsolePreferences Draft = draft;
        internal int Scroll;
        internal int MaxScroll;
    }

    private ConsoleSettingsView? _consoleSettings;

    private void OpenConsoleSettings()
    {
        var draft = _console.Preferences.Copy();
        draft.CaptureStackTraces();
        _consoleSettings = new(_surface, draft);
        SetConsoleFocus(ConsoleFocus.None);
        _dirty = true;
    }

    private void CloseConsoleSettings()
    {
        _consoleSettings = null;
        _surface.InspectorSliderDrag = null;
        _dirty = true;
    }

    private void DrawConsoleSettings(float width, float height)
    {
        if (_consoleSettings is not { } settings || settings.Surface != _surface) return;
        _window.BeginOverlay();
        Fill(0, 0, width, height, 0x8c101215);
        _hit.Clear();
        _buttonCursorBounds.Clear();
        _surface.InspectorSliders.Clear();
        _surface.InspectorContextHits.Clear();
        float left = Math.Max(6, (width - 472) / 2);
        float top = Math.Max(8, (height - 536) / 2);
        var dialog = new DockRect(left, top, Math.Max(0, width - 2 * left), Math.Max(0, height - 2 * top));
        if (dialog.H < 100 || dialog.W < 150)
        {
            Text(8, 12, width - 16, 26, "Enlarge the window to edit Console settings.", Ink, Theme.Font);
            return;
        }
        DrawBox(dialog, ConsoleSurfaceColor, ConsoleDivider);
        Text(left + 14, top + 5, dialog.W - 28, 29, "Console Settings", Ink, 12.0f);
        Text(left + 14, top + 32, dialog.W - 28, 21, "Colors and stack collection", Secondary, Theme.Font);

        var body = new DockRect(left + 14, top + 58, dialog.W - 28, dialog.H - 100);
        var draft = settings.Draft;
        var fields = new InspectorFields(this);
        var modes = Enum.GetValues<EditorStackTraceMode>();
        foreach (var level in ConsolePreferences.Levels)
        {
            int index = (int)level;
            fields.Header(level.ToString());
            fields.Text("Color", () => ConsolePreferences.Hex(draft.Colors[index]), hex =>
            {
                if (!ConsolePreferences.TryColor(hex, out uint color)) return false;
                draft.Colors[index] = color;
                return true;
            }, "Enter a color as #RRGGBB.");
            fields.Choice("Stack trace", modes, () => draft.StackTraces[index], mode => draft.StackTraces[index] = mode);
            for (int channel = 0; channel < 3; channel++)
            {
                int shift = (2 - channel) * 8;
                uint mask = 255u << shift;
                fields.Slider("RGB"[channel].ToString(), 0, 255, () => (draft.Colors[index] & mask) >> shift,
                    value => draft.Colors[index] = (draft.Colors[index] & ~mask) | ((uint)value << shift), wholeNumbers: true);
            }
        }
        fields.Message("Full captures managed caller stacks. Exception stacks are retained in either mode.");

        float remaining = body.H;
        var rows = fields.Visible().ToArray();
        int lastPage = rows.Length;
        while (lastPage > 0)
        {
            float rowHeight = rows[lastPage - 1].Row.Kind == InspectorKind.Header ? 30 : 24;
            if (remaining < rowHeight) break;
            remaining -= rowHeight;
            lastPage--;
        }
        settings.MaxScroll = Math.Clamp(lastPage, 0, Math.Max(0, rows.Length - 1));
        settings.Scroll = Math.Clamp(settings.Scroll, 0, settings.MaxScroll);
        var rail = new DockRect(body.Right - ConsoleScrollSize, body.Y, ConsoleScrollSize, body.H);
        var previous = _panelClip;
        _panelClip = body;
        try
        {
            DrawFieldRows(fields, body.X, body.Y, body.W - (settings.MaxScroll > 0 ? ConsoleScrollSize + 3 : 0), settings.Scroll);
            if (settings.MaxScroll > 0)
                DrawConsoleScrollBar(rail, settings.MaxScroll, settings.Scroll, rows.Length - settings.MaxScroll);
            float rowY = body.Y;
            foreach (var item in rows.Skip(settings.Scroll))
            {
                float rowHeight = item.Row.Kind == InspectorKind.Header ? 30 : 24;
                if (rowY + rowHeight > body.Bottom) break;
                if (item.Row.Kind == InspectorKind.Header && Enum.TryParse<EditorLogLevel>(item.Row.Title, out var level))
                {
                    float swatch = body.Right - (settings.MaxScroll > 0 ? 43 : 31);
                    DrawBox(new(swatch, rowY + 4, 25, 17), draft.Colors[(int)level], ConsoleDivider);
                }
                rowY += rowHeight;
            }
        }
        finally { _panelClip = previous; }

        float y = dialog.Bottom - 34, button = Math.Min(86, (dialog.W - 42) / 3);
        Button(left + 14, y, button, "Defaults", () => settings.Draft = new ConsolePreferences());
        Button(dialog.Right - 2 * button - 20, y, button, "Cancel", CloseConsoleSettings);
        Button(dialog.Right - button - 14, y, button, "Save", () =>
        {
            _console.Preferences = settings.Draft;
            _console.Preferences.ApplyStackTraces();
            _console.Preferences.Save(_console.SettingsPath);
            CloseConsoleSettings();
        }, selected: true);
    }

    private bool HandleConsoleSettingsInput(EditorWindow.Input input)
    {
        if (_consoleSettings is not { } settings || settings.Surface != _surface) return false;
        if (MenuOpen)
        {
            if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape) CloseMenus();
            else HandleMenuInput(input);
            return true;
        }
        if (HandleInspectorInput(input)) return true;
        if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape) CloseConsoleSettings();
        else if (input.Kind == EditorWindow.InputKind.Wheel)
        {
            settings.Scroll = Math.Clamp(settings.Scroll - Math.Sign(input.Wheel) * 3, 0, settings.MaxScroll);
            _dirty = true;
        }
        else ActivateEditorHit(input);
        return true;
    }
}
