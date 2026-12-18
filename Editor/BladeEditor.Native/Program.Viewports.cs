using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BladeEditor.EditorUI;

namespace BladeEditor;

internal sealed partial class Program
{
    private readonly GameViewState _gameView = new();
    private static readonly double[] GameScales = [0, .25, .5, .75, 1, 1.5, 2, 3, 4];
    private static readonly (string Label, GameViewSizeMode Mode, int Width, int Height)[] GameSizes =
    [
        ("Free Aspect", GameViewSizeMode.FreeAspect, 1920, 1080),
        ("16:9", GameViewSizeMode.AspectRatio, 16, 9), ("16:10", GameViewSizeMode.AspectRatio, 16, 10),
        ("4:3", GameViewSizeMode.AspectRatio, 4, 3), ("1:1", GameViewSizeMode.AspectRatio, 1, 1),
        ("9:16", GameViewSizeMode.AspectRatio, 9, 16),
        ("1920 × 1080", GameViewSizeMode.FixedResolution, 1920, 1080),
        ("1280 × 720", GameViewSizeMode.FixedResolution, 1280, 720),
        ("2560 × 1440", GameViewSizeMode.FixedResolution, 2560, 1440),
        ("3840 × 2160", GameViewSizeMode.FixedResolution, 3840, 2160),
        ("1080 × 1920", GameViewSizeMode.FixedResolution, 1080, 1920)
    ];
    private string? _gameViewPreference, _sceneCameraPreference;
    private bool _editGameView, _sceneUiPreview;
    private bool _gameCameraAvailable;
    private int _lastGameWidth = 1920, _lastGameHeight = 1080;
    private float _lastGameDpi = 96;
    private SceneViewDirection _sceneDirection;
    private const string ViewportMenuPath = "ViewportControls";
    private const string SceneViewFile = "SceneView.json";
    private sealed record SceneHome(int Version, double[] Pivot, double Distance, double YawDegrees,
        double PitchDegrees, bool Orthographic, float FieldOfViewDegrees, float IconDistance = 0);
    private SceneHome? _projectHome;
    private static readonly JsonSerializerOptions SceneHomeOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private void LoadSceneHome(string directory)
    {
        _projectHome = null;
        var camera = _document.Editor.SceneCameraData;
        camera.Reset();
        string file = Path.Combine(directory, "ProjectSettings", SceneViewFile);
        if (!File.Exists(file)) return;
        try
        {
            var home = JsonSerializer.Deserialize<SceneHome>(File.ReadAllBytes(file), SceneHomeOptions);
            if (home is not { Version: 1, Pivot.Length: 3, FieldOfViewDegrees: >= 1 and <= 179, IconDistance: >= 0 } ||
                !ApplySceneHome(camera, home))
                throw new InvalidDataException("Invalid editor camera pose.");
            _projectHome = home;
            camera.TryApplySettings(camera.Settings with { FieldOfViewDegrees = home.FieldOfViewDegrees, IconDistance = home.IconDistance }, out _);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            Log($"Ignoring {SceneViewFile}: {ex.Message}");
        }
    }

    private static bool ApplySceneHome(SceneCameraState camera, SceneHome home) =>
        camera.ApplyNativePose(new(home.Pivot[0], home.Pivot[1], home.Pivot[2]), home.Distance,
            home.YawDegrees * (Math.PI / 180), home.PitchDegrees * (Math.PI / 180), home.Orthographic);

    private void GoToSceneHome()
    {
        var camera = _document.Editor.SceneCameraData;
        if (camera.Is2D) camera.Set2D(false);
        if (_projectHome == null || !ApplySceneHome(camera, _projectHome)) camera.Reset();
    }

    private void SaveSceneHome()
    {
        var camera = _document.Editor.SceneCameraData;
        if (!CanEditProjectSettings || camera.Is2D) return;
        var p = camera.Pivot;
        var home = new SceneHome(1, [p.X, p.Y, p.Z], camera.Distance, camera.Yaw * (180 / Math.PI),
            camera.Pitch * (180 / Math.PI), camera.IsOrthographic, camera.Settings.FieldOfViewDegrees, camera.Settings.IconDistance);
        string file = ProjectSettingsPath(SceneViewFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string staged = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(staged, JsonSerializer.SerializeToUtf8Bytes(home, SceneHomeOptions));
            File.Move(staged, file, true);
        }
        finally { File.Delete(staged); }
        _projectHome = home;
        _status = "Saved the project Scene view.";
        _dirty = true;
    }

    private sealed record ViewportControl(string Label, Action<DockRect>? Activate, bool Active = false, bool Enabled = true);

    private void LoadViewportSettings(string projectDirectory)
    {
        string identity = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory)).ToUpperInvariant();
        string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        _gameViewPreference = "GameView.Settings.v1." + suffix;
        _sceneCameraPreference = "SceneCamera.Settings.v1." + suffix;
        _gameView.TryApplySettings(GameViewSettings.Default, out _);
        var json = EditorPrefs.GetString(_gameViewPreference);
        if (json.Length != 0)
            try { _gameView.TryApplySettings(JsonSerializer.Deserialize<GameViewSettings>(json), out _); }
            catch (JsonException) { }
        _publisher.SetGameDisplay(_gameView.Settings.Display);
        var camera = _document.Editor.SceneCameraData;
        camera.ResetCameraSettings();
        LoadSceneHome(projectDirectory);
        string cameraJson = EditorPrefs.GetString(_sceneCameraPreference);
        if (cameraJson.Length != 0)
            try { camera.TryApplySettings(JsonSerializer.Deserialize<SceneCameraSettings>(cameraJson), out _); }
            catch (JsonException) { }
        _sceneDirection = SceneViewDirection.Front;
        SetSceneUiPreview(EditorPrefs.GetString(_sceneCameraPreference + ".UiPreview") != "0", persist: false);
    }

    private bool SaveGameView(GameViewSettings settings)
    {
        var previous = _gameView.Settings;
        if (!_gameView.TryApplySettings(settings, out string? error)) throw new ArgumentException(error);
        try
        {
            if (_persistDock && _gameViewPreference != null) EditorPrefs.SetString(_gameViewPreference, JsonSerializer.Serialize(settings));
        }
        catch { _gameView.TryApplySettings(previous, out _); throw; }
        _publisher.SetGameDisplay(settings.Display);
        _dirty = _publish = true;
        return true;
    }

    private bool SaveSceneCamera(SceneCameraSettings settings)
    {
        var observer = _document.Editor.SceneCameraData;
        var previous = observer.Settings;
        if (!observer.TryApplySettings(settings, out string? error)) throw new ArgumentException(error);
        try
        {
            if (_persistDock && _sceneCameraPreference != null)
                EditorPrefs.SetString(_sceneCameraPreference, JsonSerializer.Serialize(settings));
        }
        catch { observer.TryApplySettings(previous, out _); throw; }
        return true;
    }

    private void SetSceneUiPreview(bool visible, bool persist = true)
    {
        if (persist && _persistDock && _sceneCameraPreference != null)
            EditorPrefs.SetString(_sceneCameraPreference + ".UiPreview", visible ? "1" : "0");
        CancelObjectGesture();
        _sceneUiPreview = visible;
        _publisher.SetSceneUiPreviewVisible(visible);
        _gizmoDirty = _dirty = _publish = true;
    }

    private void OpenViewportMenu(DockRect anchor, Action<EditorMenuRegistry> configure)
    {
        var menu = new EditorMenuRegistry();
        try { configure(menu); }
        catch { menu.Dispose(); throw; }
        OpenContextMenu(ViewportMenuPath, anchor, menu);
    }

    private static ViewportControl Tool(string label, Action activate, bool active = false, bool enabled = true) =>
        new(label, _ => activate(), active, enabled);

    private float DrawViewportTools(float x, float y, float width, float bottom, ViewportControl[] tools,
        ViewportControl[] rightTools, Func<float, string?>? output = null)
    {
        if (width < 34 || y + 56 > bottom) return y;
        var items = new List<(ViewportControl Tool, DockRect Bounds)>();
        float rightWidth = rightTools.Sum(tool => ToolWidth(tool.Label) + 3);
        float firstRowRight = x + width;
        if (rightWidth <= width - 72)
        {
            firstRowRight -= rightWidth;
            float right = firstRowRight + 3;
            foreach (var tool in rightTools)
            {
                float span = ToolWidth(tool.Label);
                items.Add((tool, new(right, y, span, 26)));
                right += span + 3;
            }
        }
        else tools = [.. tools, .. rightTools];
        float row = y, left = x;
        foreach (var tool in tools)
        {
            float span = Math.Min(width, ToolWidth(tool.Label));
            if (left + span > (row == y ? firstRowRight : x + width))
            {
                if (row + 28 + 53 > bottom) break;
                left = x;
                row += 28;
            }
            if (row + 53 > bottom) break;
            items.Add((tool, new(left, row, span, 26)));
            left += span + 3;
        }
        float next = row + 29;
        if (output?.Invoke(next) is { } metrics)
        {
            float span = Math.Min(width, _window.MeasureTextWidth(metrics, Theme.Font) + 8);
            if (left + span > (row == y ? firstRowRight : x + width) && next + 53 <= bottom)
            {
                left = x;
                row += 28;
                next = row + 29;
            }
            float remaining = (row == y ? firstRowRight : x + width) - left;
            if (span <= remaining)
                items.Add((new(output(next) ?? metrics, null), new(left, row, remaining, 26)));
        }
        Fill(x, y, width, next - y, Theme.Menu);
        foreach (var (tool, bounds) in items)
        {
            var activate = tool.Activate;
            bool dropdown = IsDropdown(tool.Label);
            string caption = dropdown ? tool.Label[..^2] : tool.Label;
            if (activate != null && tool.Enabled)
            {
                if (dropdown)
                {
                    DrawBox(bounds, tool.Active ? Accent : Theme.Control, Theme.Divider);
                    Text(bounds.X + 8, bounds.Y, bounds.W - 29, bounds.H, caption, Ink, Theme.Font);
                    _hit.Add((bounds.X, bounds.Y, bounds.W, bounds.H, () => activate(bounds)));
                    _buttonCursorBounds.Add(bounds);
                }
                else Button(bounds.X, bounds.Y, bounds.W, caption, () => activate(bounds), tool.Active);
                _viewportButtons.Add((tool.Label, bounds));
            }
            else Text(bounds.X + 5, bounds.Y, bounds.W - (dropdown ? 26 : 8), bounds.H, caption,
                tool.Enabled ? Secondary : Theme.Disabled, Theme.Font);
            if (dropdown && bounds.W >= 26)
                DrawDisclosureTriangle(new(bounds.Right - 21, bounds.Y, 18, bounds.H), down: true,
                    tool.Enabled ? Ink : Theme.Disabled);
        }
        return next;

        float ToolWidth(string text)
        {
            bool dropdown = IsDropdown(text);
            string caption = dropdown ? text[..^2] : text;
            return Math.Max(27, MathF.Ceiling(_window.MeasureTextWidth(caption, Theme.Font) + (dropdown ? 32 : 16)));
        }
        static bool IsDropdown(string text) => text.EndsWith(" ▾", StringComparison.Ordinal);
    }

    private float DrawGameTools(float x, float y, float width, float bottom)
    {
        var settings = _gameView.Settings;
        string size = GameSizes.FirstOrDefault(item => item.Mode == settings.Mode &&
            (item.Mode == GameViewSizeMode.FreeAspect || (item.Width, item.Height) == (settings.Width, settings.Height))).Label
            ?? (settings.Mode == GameViewSizeMode.AspectRatio ? $"{settings.Width}:{settings.Height}" : $"{settings.Width} × {settings.Height}");
        return DrawViewportTools(x, y, width, bottom,
        [
            new($"Display {settings.Display + 1} ▾", ShowGameDisplayMenu),
            new(size + " ▾", ShowGameSizeMenu),
            new(ScaleLabel(settings.Scale) + " ▾", ShowGameScaleMenu, Enabled: settings.Mode != GameViewSizeMode.FreeAspect),
            new("Size ▾", ShowCustomGameSizeMenu)
        ],
        [
            new(_play.State.ToString(), null),
            Tool("Stats", ToggleGameStatistics, FindDockPanel("stats") is { } stats && stats.Group.SelectedTab == "stats")
        ], viewportTop =>
        {
            float scale = _bounds.Scale;
            var metrics = _gameView.Resolve((int)(width * scale), (int)((bottom - viewportTop - 6) * scale), scale * 96 / _window.UiScale);
            if (metrics.Width <= 0) return null;
            string dimensions = FormattableString.Invariant($"{metrics.Width} × {metrics.Height}  {metrics.Scale:0.##}×");
            return _viewportRenderingPath is { } path ? dimensions + "   " + path.Text : dimensions;
        });
    }

    private void ShowGameDisplayMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        for (int i = 0; i < 8; ++i)
        {
            int display = i;
            menu.Register($"{ViewportMenuPath}/Display {i + 1}", () => SaveGameView(_gameView.Settings with { Display = display }),
                isChecked: () => _gameView.Settings.Display == display);
        }
    });

    private void ShowGameSizeMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        foreach (var (label, mode, width, height) in GameSizes)
            menu.Register(ViewportMenuPath + "/" + label,
                () => SaveGameView(_gameView.Settings with { Mode = mode, Width = width, Height = height }),
                isChecked: () => _gameView.Settings is var selected && selected.Mode == mode &&
                    (mode == GameViewSizeMode.FreeAspect || (selected.Width, selected.Height) == (width, height)));
    });

    private void ShowGameScaleMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        foreach (double scale in GameScales)
            menu.Register(ViewportMenuPath + "/" + ScaleLabel(scale), () => SaveGameView(_gameView.Settings with { Scale = scale }),
                isChecked: () => _gameView.Settings.Scale == scale);
    });

    private static string ScaleLabel(double value) => value == 0 ? "Fit" : FormattableString.Invariant($"{value:0.##}×");

    private void ShowCustomGameSizeMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        menu.Register(ViewportMenuPath + "/Custom Aspect Ratio…", () => EditGameDimensions(GameViewSizeMode.AspectRatio));
        menu.Register(ViewportMenuPath + "/Custom Resolution…", () => EditGameDimensions(GameViewSizeMode.FixedResolution));
        menu.Register(ViewportMenuPath + "/Reset Game Settings", () => SaveGameView(GameViewSettings.Default));
    });

    private void EditGameDimensions(GameViewSizeMode mode) =>
        EditText(mode == GameViewSizeMode.AspectRatio ? "Aspect Ratio (width height)" : "Resolution (width height)",
            $"{_gameView.Settings.Width} {_gameView.Settings.Height}", value =>
            {
                if (!SaveGameDimensions(mode, value)) throw new ArgumentException("Enter the width and height.");
            }, selectAll: true);

    private bool SaveGameDimensions(GameViewSizeMode mode, string value)
    {
        var parts = value.Split([' ', '×', ':', 'x'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && int.TryParse(parts[0], out int width) && int.TryParse(parts[1], out int height) &&
            SaveGameView(_gameView.Settings with { Mode = mode, Width = width, Height = height });
    }

    private void ToggleGameStatistics()
    {
        if (FindDockPanel("stats") is { } stats)
        {
            if (stats.Group.SelectedTab == "stats")
            {
                RemoveDockPanel(stats.Tree, stats.Group, "stats");
                SaveDockLayout();
                return;
            }
        }
        else
        {
            double width = Math.Min(560, _bounds.Width / _bounds.Scale);
            double height = Math.Clamp(_bounds.Height / _bounds.Scale - _dockViewport.Y - 32, 55, 760);
            var floating = new DockFloatingLayout(new DockTree(new DockGroup(["stats"])),
                FloatingBounds((float)((_bounds.Width / _bounds.Scale - width) / 2), _dockViewport.Y + 8, width, height));
            _dockLayout = _dockLayout with { Floating = [.. _dockLayout.Floating, floating] };
        }
        OpenDockPanel("stats");
    }

    private void DrawGameCameraNotice()
    {
        if (!_game || _gameCameraAvailable || _document.Manifest == null || _dockViewport.IsEmpty) return;
        var bounds = _dockViewport;
        // A floating panel over the Game view must stay in front of the empty-camera notice.
        float y = bounds.Y + (bounds.H - 24) / 2;
        string label = "No active Game camera";
        float width = _window.MeasureTextWidth(label, Theme.Font) + 8;
        float x = bounds.X + (bounds.W - width) / 2;
        if (!IsPanelAt("game", x + width / 2, y + 12)) return;
        _window.BeginOverlay();
        Text(Math.Max(x, bounds.X), y, Math.Min(width, bounds.W), 24, label, Ink, Theme.Font);
    }

    private float DrawSceneTools(float x, float y, float width, float bottom)
    {
        y = DrawPrefabBar(x, y, width);
        var camera = _document.Editor.SceneCameraData;
        return DrawViewportTools(x, y, width, bottom,
        [
            Tool(_localAxes ? "Local" : "World", () =>
            {
                CancelObjectGesture();
                _localAxes = !_localAxes;
                _gizmoDirty = _publish = true;
            }),
            Tool("2D", () => camera.Set2D(!camera.Is2D), camera.Is2D),
            Tool("Frame", FrameSceneSelection, enabled: _document.Selection != null),
            Tool("Reset", camera.Reset),
            Tool(camera.IsOrthographic ? "Orthographic" : "Perspective", () => camera.SetOrthographic(!camera.IsOrthographic)),
            new("Axes ▾", ShowSceneAxesMenu),
            new("?", ShowSceneHelpMenu)
        ],
        [
            Tool("UI", () => SetSceneUiPreview(!_sceneUiPreview), _sceneUiPreview),
            new("Camera ▾", ShowSceneCameraMenu),
            new("Gizmos ▾", ShowSceneGizmosMenu)
        ], _ => _viewportRenderingPath?.Text);
    }

    private void FrameSceneSelection()
    {
        if (_document.Selection == null) return;
        CancelObjectGesture();
        _document.Editor.FrameSceneSelection(_centerWidth / Math.Max(1, _centerHeight));
        _publisher.InvalidateCamera();
        _gizmoDirty = _dirty = _publish = true;
    }

    private void ShowSceneAxesMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        foreach (var direction in Enum.GetValues<SceneViewDirection>())
            menu.Register(ViewportMenuPath + "/" + direction, () => SnapSceneView(direction));
    });

    private void SnapSceneView(SceneViewDirection direction)
    {
        CancelObjectGesture();
        _sceneDirection = direction;
        _document.Editor.SceneCameraData.SnapToView(direction);
    }

    private void ShowSceneCameraMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        var camera = _document.Editor.SceneCameraData;
        AddNumber("Field of View", item => item.FieldOfViewDegrees, (item, value) => item with { FieldOfViewDegrees = value });
        AddNumber("Near Clip", item => item.NearClipDistance, (item, value) => item with { NearClipDistance = value });
        AddNumber("Far Clip", item => item.FarClipDistance, (item, value) => item with { FarClipDistance = value });
        menu.Register(ViewportMenuPath + "/Auto Extend Selected Camera",
            () => SaveSceneCamera(camera.Settings with { AutoExtendSelectedCamera = !camera.Settings.AutoExtendSelectedCamera }),
            isChecked: () => camera.Settings.AutoExtendSelectedCamera);
        AddNumber("Icon Distance (0 = All)", item => item.IconDistance, (item, value) => item with { IconDistance = value });
        AddNumber("Move Speed", item => item.MoveSpeedMultiplier, (item, value) => item with { MoveSpeedMultiplier = value });
        AddNumber("Look Sensitivity", item => item.LookSensitivityMultiplier, (item, value) => item with { LookSensitivityMultiplier = value });
        menu.Register(ViewportMenuPath + "/Go to Scene Home", GoToSceneHome);
        menu.Register(ViewportMenuPath + "/Set Project Scene Home", SaveSceneHome,
            canExecute: () => CanEditProjectSettings && !camera.Is2D);
        menu.Register(ViewportMenuPath + "/Reset Camera Settings", () => SaveSceneCamera(SceneCameraSettings.Default));

        void AddNumber(string label, Func<SceneCameraSettings, float> read, Func<SceneCameraSettings, float, SceneCameraSettings> update) =>
            menu.Register(ViewportMenuPath + "/" + FormattableString.Invariant($"{label}  {read(camera.Settings):G}…"), () =>
                EditText(label, read(camera.Settings).ToString("G", CultureInfo.InvariantCulture), value =>
                {
                    if (!float.TryParse(value, CultureInfo.InvariantCulture, out float number))
                        throw new ArgumentException("Enter a number.");
                    SaveSceneCamera(update(camera.Settings, number));
                }, selectAll: true));
    });

    private void ShowSceneGizmosMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        menu.Register(ViewportMenuPath + "/Show All", () => SetAllGizmos(true));
        menu.Register(ViewportMenuPath + "/Hide All", () => SetAllGizmos(false));
        var used = new HashSet<string>(StringComparer.Ordinal) { "Show All", "Hide All", "Layers…" };
        foreach (var layer in _editorLayers.GetLayers())
        {
            string label = layer.DisplayName.Replace('/', '／').Replace('\\', '＼').Trim();
            if (!used.Add(label)) label += $" ({layer.Id.Replace('/', '／').Replace('\\', '＼')})";
            menu.Register(ViewportMenuPath + "/" + label,
                () => _editorLayers.SetVisible(layer.Id, !_editorLayers.IsVisible(layer.Id)),
                canExecute: () => _editorLayers.Ids.Contains(layer.Id), isChecked: () => _editorLayers.IsVisible(layer.Id));
        }
        menu.Register(ViewportMenuPath + "/Layers…", () => OpenDockPanel("layers"));

        void SetAllGizmos(bool visible)
        {
            foreach (var layer in _editorLayers.GetLayers())
                _editorLayers.SetVisible(layer.Id, visible);
        }
    });

    private void ShowSceneHelpMenu(DockRect anchor) => OpenViewportMenu(anchor, menu =>
    {
        foreach (string shortcut in new[]
        {
            "Q · W · E · R · T · Y   Transform tools", "F   Frame selection", "Home   Reset Scene view",
            "Left mouse   Select or use a handle", "Alt + left   Orbit", "Middle mouse   Pan", "Wheel   Zoom",
            "Hold right mouse   Look and fly with WASD, Q and E", "Shift   Fly faster",
            "Escape   Cancel the current gesture"
        })
            menu.Register(ViewportMenuPath + "/" + shortcut, () => { }, canExecute: () => false);
    });

    private void DrawViewportSettings(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        fields.Toggle("Game Settings", () => _editGameView, value => _editGameView = value);
        if (_editGameView)
        {
            var settings = _gameView.Settings;
            fields.Choice("Size Mode", Enum.GetValues<GameViewSizeMode>(), () => settings.Mode, value => SaveGameView(settings with { Mode = value }));
            fields.Text("Dimensions", () => $"{settings.Width} {settings.Height}", value =>
                SaveGameDimensions(settings.Mode, value), "Game width and height");
            fields.Choice("Scale", GameScales, () => settings.Scale, value => SaveGameView(settings with { Scale = value }));
            fields.Choice("Target Display", Enumerable.Range(1, 8).ToArray(), () => settings.Display + 1,
                value => SaveGameView(settings with { Display = value - 1 }));
            fields.Button("Reset", "Reset Game Settings", () => SaveGameView(GameViewSettings.Default));
        }
        else
        {
            var observer = _document.Editor.SceneCameraData;
            var settings = observer.Settings;
            fields.Toggle("2D", () => observer.Is2D, observer.Set2D);
            fields.Toggle("Orthographic", () => observer.IsOrthographic, observer.SetOrthographic);
            fields.Toggle("Canvas Preview", () => _sceneUiPreview, value => SetSceneUiPreview(value));
            fields.Choice("View", Enum.GetValues<SceneViewDirection>(), () => _sceneDirection, SnapSceneView);
            fields.Number("FOV", () => settings.FieldOfViewDegrees, value => SaveSceneCamera(settings with { FieldOfViewDegrees = (float)value }));
            fields.Number("Near Clip", () => settings.NearClipDistance, value => SaveSceneCamera(settings with { NearClipDistance = (float)value }));
            fields.Number("Far Clip", () => settings.FarClipDistance, value => SaveSceneCamera(settings with { FarClipDistance = (float)value }));
            fields.Toggle("Auto Extend Selected Camera", () => settings.AutoExtendSelectedCamera,
                value => SaveSceneCamera(settings with { AutoExtendSelectedCamera = value }));
            fields.Number("Icon Distance", () => settings.IconDistance, value => SaveSceneCamera(settings with { IconDistance = (float)value }));
            fields.Number("Move Speed", () => settings.MoveSpeedMultiplier, value => SaveSceneCamera(settings with { MoveSpeedMultiplier = (float)value }));
            fields.Number("Look Sensitivity", () => settings.LookSensitivityMultiplier, value => SaveSceneCamera(settings with { LookSensitivityMultiplier = (float)value }));
            fields.Button("Reset", "Reset Scene Camera", () => { SaveSceneCamera(SceneCameraSettings.Default); observer.Reset(); });
        }
        DrawFieldRows(fields, x, y, width, offset);
    }
}
