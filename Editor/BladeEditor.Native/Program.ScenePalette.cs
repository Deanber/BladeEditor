using System.Globalization;
using BladeEditor.EditorUI;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private readonly record struct ScenePaletteTool(string Icon, DockRect Bounds, Action? Activate, Action? Settings = null);
    private readonly Dictionary<string, (ulong Id, VirtualTextureImageSource Image)> _scenePaletteIcons = [];
    private (float X, float Y) _scenePalettePosition = (10, 10);
    private bool _scenePaletteHorizontal;

    private void DrawScenePalette(DockRect viewport)
    {
        if (viewport.IsEmpty) return;
        const float button = 32, grip = 14, direction = 28, padding = 4;
        var modes = Enum.GetValues<SceneGizmoMode>();
        float length = grip + (modes.Length + 2) * button + direction;
        float w = (_scenePaletteHorizontal ? length : button) + padding * 2;
        float h = (_scenePaletteHorizontal ? button : length) + padding * 2;
        float scale = Math.Min(1, Math.Min(viewport.W / w, viewport.H / h));
        var position = ClampPalettePosition(_scenePalettePosition, viewport, w * scale, h * scale);
        var panel = _scenePalette = new DockRect(viewport.X + position.X, viewport.Y + position.Y, w * scale, h * scale);
        float offset = padding;
        var selection = _document.Selection;
        bool overlay = _window.SetOverlay(true);
        try
        {
            DrawBox(panel, 0xf5232931, 0xff4a5460);
            _scenePaletteGrip = Slot(grip);
            DrawIcon("Grip", _scenePaletteGrip, 13);
            foreach (var mode in modes)
                Add(mode.ToString(), button, () => SelectSceneTool(mode), _activeSculptTool == null && _gizmoMode == mode);
            Sculpt("Terrain", _terrain);
            Sculpt("Mesh", _meshSculpt);
            Add(_scenePaletteHorizontal ? "Vertical" : "Horizontal", direction,
                () => _scenePaletteHorizontal = !_scenePaletteHorizontal);
        }
        finally { _window.SetOverlay(overlay); }

        void Sculpt(string icon, ISceneSculptTool tool)
        {
            bool enabled = !_document.Workspace.IsPlaying && selection != null && tool.CanUse(selection) &&
                _editorLayers.IsVisible(EditorLayers.Handles);
            Add(icon, button, enabled ? () => ChangeSculptTool(_activeSculptTool == tool ? null : tool) : null,
                _activeSculptTool == tool, enabled ? bounds => ShowSculptBrushMenu(tool, bounds) : null);
        }

        DockRect Slot(float size)
        {
            var bounds = _scenePaletteHorizontal
                ? new DockRect(panel.X + offset * scale, panel.Y + padding * scale, size * scale, button * scale)
                : new DockRect(panel.X + padding * scale, panel.Y + offset * scale, button * scale, size * scale);
            offset += size;
            return bounds;
        }

        void Add(string icon, float size, Action? action, bool active = false, Action<DockRect>? settings = null)
        {
            var bounds = Slot(size);
            bool hover = !MenuOpen && _edit == null && _cursorPoint is { } point && bounds.Contains(point.X, point.Y);
            if (active || hover && action != null)
                DrawBox(bounds, active ? Theme.Selected : Theme.Hover, Theme.Divider);
            DrawIcon(icon, bounds, 20);
            if (action == null) Fill(bounds.X, bounds.Y, bounds.W, bounds.H, 0x80232931);
            _scenePaletteTools.Add(new(icon, bounds, action, settings == null ? null : () => settings(bounds)));
        }

        void DrawIcon(string name, DockRect bounds, float size)
        {
            if (!_scenePaletteIcons.TryGetValue(name, out var entry))
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Resources", "SceneTools", name + ".png");
                entry = (++_thumbnailId, AssetImages.Decode(path, 96, 96 * 96 * 4, still: true));
                _scenePaletteIcons.Add(name, entry);
            }
            float side = size * scale;
            _window.PaintImage(entry.Id, bounds.X + (bounds.W - side) / 2, bounds.Y + (bounds.H - side) / 2,
                side, side, entry.Image);
        }
    }

    private void ShowSculptBrushMenu(ISceneSculptTool tool, DockRect anchor)
    {
        ChangeSculptTool(tool);
        OpenViewportMenu(anchor, menu =>
        {
            foreach (var mode in tool.Modes)
                menu.Register(ViewportMenuPath + "/" + mode, () => Apply(tool.Brush with { Mode = mode }),
                    isChecked: () => tool.Brush.Mode == mode);
            Number("Radius", tool.Brush.Radius, 0.001, 1000000, value => tool.Brush with { Radius = value });
            Number("Strength", tool.Brush.Strength, 0, 1000000, value => tool.Brush with { Strength = value });
            Number("Falloff", tool.Brush.Falloff, 0, 1, value => tool.Brush with { Falloff = value });
            if (tool is TerrainSceneSculptTool terrain)
                menu.Register(ViewportMenuPath + "/" + $"Last dab  {terrain.LastDabMilliseconds:F2} ms · {terrain.LastDirtyTileCount} dirty tiles",
                    () => { }, canExecute: () => false);

            void Number(string label, double value, double minimum, double maximum, Func<double, SceneSculptBrush> update) =>
                menu.Register(ViewportMenuPath + "/" + $"{label}  {value:G}…", () =>
                    EditText(label, value.ToString("G", CultureInfo.CurrentCulture), input =>
                    {
                        if (!double.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out double candidate) ||
                            !double.IsFinite(candidate) || candidate < minimum || candidate > maximum)
                            throw new ArgumentException($"Enter a value from {minimum:G} to {maximum:G}.");
                        Apply(update(candidate));
                    }, selectAll: true));
        });

        void Apply(SceneSculptBrush brush)
        {
            tool.Brush = brush;
            _gizmoDirty = _publish = true;
        }
    }

    private static (float X, float Y) ClampPalettePosition((float X, float Y) position, DockRect viewport, float width, float height) =>
        (Math.Clamp(position.X, 0, Math.Max(0, viewport.W - width)), Math.Clamp(position.Y, 0, Math.Max(0, viewport.H - height)));

    private bool HandleScenePaletteInput(EditorWindow.Input input)
    {
        if (input.Kind is EditorWindow.InputKind.FocusLost or EditorWindow.InputKind.PointerCancel)
        {
            _scenePaletteDrag = null;
            _scenePalettePress = null;
        }
        if (_bounds.Scale <= 0 || _game || _sceneFlyAnchor != null || _edit != null || MenuOpen) return false;
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        if (_scenePaletteDrag is { } offset && input.Kind == EditorWindow.InputKind.PointerMove)
        {
            _scenePalettePosition = ClampPalettePosition((x - offset.X, y - offset.Y), _dockViewport, _scenePalette.W, _scenePalette.H);
            _dirty = true;
            return true;
        }
        bool inside = _scenePalette.Contains(x, y) && IsPanelAt("scene", x, y);
        var target = _scenePaletteTools.Find(tool => tool.Bounds.Contains(x, y));
        if (input.Kind == EditorWindow.InputKind.PointerDown && input.Button <= 1 && inside)
        {
            CancelObjectGesture();
            CancelSculptStroke();
            _scenePalettePress = (target.Icon, input.Button);
            if (input.Button == 0 && _scenePaletteGrip.Contains(x, y))
                _scenePaletteDrag = (x - _scenePalette.X + _dockViewport.X, y - _scenePalette.Y + _dockViewport.Y);
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.PointerUp && _scenePalettePress is { } press && press.Button == input.Button)
        {
            bool dragging = _scenePaletteDrag != null;
            _scenePalettePress = null;
            _scenePaletteDrag = null;
            if (!dragging && inside && press.Icon == target.Icon)
                (input.Button == 0 ? target.Activate : target.Settings)?.Invoke();
            _dirty = true;
            return true;
        }
        return false;
    }

    private CursorShape? ScenePaletteCursor((float X, float Y)? point)
    {
        if (_scenePaletteDrag != null) return CursorShape.Move;
        if (point is not { } position || !IsPanelAt("scene", position.X, position.Y)) return null;
        if (_scenePaletteGrip.Contains(position.X, position.Y)) return CursorShape.Move;
        if (_scenePaletteTools.Any(tool => tool.Activate != null && tool.Bounds.Contains(position.X, position.Y))) return CursorShape.Hand;
        return null;
    }
}
