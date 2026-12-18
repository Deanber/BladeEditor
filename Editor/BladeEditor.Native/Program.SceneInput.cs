using System.Numerics;
using System.Diagnostics;
using BladeEngine;
using BladeEngine.UI;

namespace BladeEditor;

internal sealed partial class Program
{
    private readonly record struct SceneCameraDrag(uint Button, int X, int Y, bool Orbit, bool CanPick);
    private UiFrame? _sceneUiFrame;
    private (int Width, int Height) _sceneUiFrameSize;

    private bool HandleSceneInput(EditorWindow.Input input)
    {
        if (input.Kind is EditorWindow.InputKind.PointerCancel or EditorWindow.InputKind.FocusLost)
        {
            StopSceneFly();
            _sceneDrag = null;
            CancelObjectGesture();
            CancelSculptStroke();
        }
        if (_game || MenuOpen || _edit != null || _viewportWidth <= 0 || _viewportHeight <= 0)
        {
            StopSceneFly();
            _sceneDrag = null;
            CancelObjectGesture();
            CancelSculptStroke();
            return false;
        }

        int x = input.X - _viewportX, y = input.Y - _viewportY;
        bool inside = x >= 0 && y >= 0 && x < _viewportWidth && y < _viewportHeight &&
            IsPanelAt("scene", input.X / _bounds.Scale, input.Y / _bounds.Scale);
        var scene = _document.Editor;
        if (_sceneFlyAnchor != null)
        {
            if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 1 ||
                input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape)
            {
                StopSceneFly();
                return true;
            }
            if (input.Kind == EditorWindow.InputKind.PointerMove)
            {
                var look = _sceneDrag!.Value;
                if ((input.X, input.Y) != (look.X, look.Y))
                {
                    scene.SceneCameraData.Look(input.X - look.X, input.Y - look.Y);
                    _sceneDrag = look with { X = input.X, Y = input.Y };
                    _sceneFlyMoved = true;
                }
                return true;
            }
            if (input.Kind is EditorWindow.InputKind.KeyDown or EditorWindow.InputKind.Text or
                EditorWindow.InputKind.PointerDown or EditorWindow.InputKind.PointerUp) return true;
        }
        if (inside && input.Kind == EditorWindow.InputKind.PointerDown && input.Button == 1 && !scene.SceneCameraData.Is2D)
        {
            CancelObjectGesture();
            CancelSculptStroke();
            _sceneFlyAnchor = new(input.X, input.Y);
            _sceneDrag = new(input.Button, input.X, input.Y, false, false);
            _sceneFlyTick = Stopwatch.GetTimestamp();
            _restoreSceneCursor = MouseCursor.GetState(_window.Handle).Visible;
            if (_restoreSceneCursor) MouseCursor.SetVisible(_window.Handle, false);
            return true;
        }
        bool orbit = !scene.SceneCameraData.Is2D && WindowsUi.AltDown;
        if (inside && input.Kind == EditorWindow.InputKind.PointerDown && (input.Button == 2 ||
            input.Button == 0 && (orbit || _gizmoMode == SceneGizmoMode.View && _activeSculptTool == null)))
        {
            bool leftOrbit = input.Button == 0 && orbit;
            _sceneDrag = new(input.Button, input.X, input.Y, leftOrbit, input.Button == 0 && !leftOrbit);
            return true;
        }
        if (HandleSculptInput(input, x, y, inside) || HandleGizmoInput(input, x, y, inside)) return true;
        if (input.Kind == EditorWindow.InputKind.KeyDown && _sceneViewportFocused && !_document.Workspace.IsPlaying &&
            !WindowsUi.ControlDown && !WindowsUi.AltDown && HandleSceneShortcut(input.Key)) return true;
        if (input.Kind == EditorWindow.InputKind.PointerMove && _sceneDrag is { } drag)
        {
            int dx = input.X - drag.X, dy = input.Y - drag.Y;
            if (drag.CanPick && Math.Max(Math.Abs(dx), Math.Abs(dy)) < 3 * _bounds.Scale) return true;
            if (drag.Orbit) scene.SceneCameraData.Orbit(dx, dy);
            else scene.SceneCameraData.Pan(dx, dy, _viewportHeight);
            _sceneDrag = drag with { X = input.X, Y = input.Y, CanPick = false };
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.PointerUp && _sceneDrag is { } held && input.Button == held.Button)
        {
            _sceneDrag = null;
            if (held.CanPick && inside) PickSceneObject(x, y);
            return true;
        }
        if (!inside) return false;
        if (input.Kind == EditorWindow.InputKind.Wheel)
        {
            scene.SceneCameraData.Dolly(input.Wheel);
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 0)
        {
            PickSceneObject(x, y);
            return true;
        }
        return false;
    }

    private void TickSceneFly()
    {
        if (_sceneFlyAnchor is not { } anchor) return;
        if (_game || !_sceneViewportFocused || MenuOpen || _edit != null || _webOverlayHasFocus ||
            _bounds.Width == 0 || _bounds.Height == 0 || _document.Editor.SceneCameraData.Is2D)
        {
            StopSceneFly();
            return;
        }
        long now = Stopwatch.GetTimestamp();
        AdvanceSceneFly(WindowsUi.IsKeyHeld, Stopwatch.GetElapsedTime(_sceneFlyTick, now).TotalSeconds);
        _sceneFlyTick = now;
        if (_sceneFlyMoved)
        {
            _sceneFlyMoved = false;
            _sceneDrag = _sceneDrag!.Value with { X = anchor.X, Y = anchor.Y };
            MouseCursor.SetPosition(anchor, _window.Handle);
        }
    }

    private void AdvanceSceneFly(Func<KeyCode, bool> held, double seconds)
    {
        int Axis(KeyCode positive, KeyCode negative) => (held(positive) ? 1 : 0) - (held(negative) ? 1 : 0);
        _document.Editor.SceneCameraData.Fly(new Vector3d(Axis(KeyCode.D, KeyCode.A), Axis(KeyCode.E, KeyCode.Q),
            Axis(KeyCode.W, KeyCode.S)), seconds, held(KeyCode.Shift));
    }

    private void StopSceneFly()
    {
        if (_sceneFlyAnchor is not { } anchor) return;
        _sceneFlyAnchor = null;
        _sceneDrag = null;
        _sceneFlyMoved = false;
        _document.Editor.SceneCameraData.ResetFlyInput();
        try { if (_sceneViewportFocused) MouseCursor.SetPosition(anchor, _window.Handle); }
        finally { if (_restoreSceneCursor) MouseCursor.SetVisible(_window.Handle, true); }
    }

    private void PickSceneObject(int x, int y)
    {
        using var scope = _document.EnterScope();
        var scene = _document.Editor;
        var ui = _sceneUiPreview && _sceneUiFrame is { } frame && ReferenceEquals(frame.Scene, scene.Scene) &&
            _sceneUiFrameSize == (_viewportWidth, _viewportHeight)
            ? frame.Raycast(new Vector2(x + .5f, _viewportHeight - y - .5f))?.Graphic.gameObject : null;
        scene.Select(ui ?? _sceneComponentIcons.Pick(x, y) ??
            ScenePicking.FindObject(scene.Scene, scene.SceneCamera, scene.VisibleLayers, x, y, _viewportWidth, _viewportHeight));
    }

    private bool HandleSceneShortcut(EditorWindow.Key key)
    {
        if (key == EditorWindow.Key.Escape)
        {
            if (_sceneDrag == null && _document.Workspace.EditingPrefab) ExitPrefabShortcut();
            _sceneDrag = null;
            return true;
        }
        if (key == EditorWindow.Key.F) { FrameSceneSelection(); return true; }
        if (key == EditorWindow.Key.Home) { GoToSceneHome(); return true; }
        SceneGizmoMode? mode = key switch
        {
            EditorWindow.Key.Q => SceneGizmoMode.View, EditorWindow.Key.W => SceneGizmoMode.Move,
            EditorWindow.Key.E => SceneGizmoMode.Rotate, EditorWindow.Key.R => SceneGizmoMode.Scale,
            EditorWindow.Key.T => SceneGizmoMode.Rect, EditorWindow.Key.Y => SceneGizmoMode.Transform,
            _ => null
        };
        if (mode is not { } tool) return false;
        SelectSceneTool(tool);
        return true;
    }
}
