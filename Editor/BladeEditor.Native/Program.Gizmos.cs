using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private SceneGizmoMode _gizmoMode = SceneGizmoMode.Move;
    private bool _localAxes;
    private SceneGizmoProjection? _gizmoProjection;
    private SceneUiRect? _uiRect;
    private SceneGizmoPoint? _gizmoPointer;
    private SceneGizmoDrag? _gizmoDrag;
    private SceneUiRect.Gesture? _rectDrag;
    private GameObject? _gestureOwner;
    private (Vector3d Position, Quaterniond Rotation, Vector3d Scale) _gestureStart;
    private IReadOnlyList<SceneToolMesh> _gizmoGeometry = [];
    private readonly SceneComponentIcons _sceneComponentIcons = new();
    private readonly SceneComponentGizmos _sceneComponentGizmos = new();
    private bool _gizmoDirty = true;

    private void SelectSceneTool(SceneGizmoMode mode)
    {
        CancelObjectGesture();
        if (_activeSculptTool != null) ChangeSculptTool(null);
        _gizmoMode = mode;
        _gizmoDirty = _dirty = _publish = true;
    }

    private void UpdateSceneTools()
    {
        if (!_gizmoDirty) return;
        _gizmoDirty = false;
        _gizmoProjection = null;
        _uiRect = null;
        double scale = Math.Max(_bounds.Scale, 1e-4f);
        if (!_game && _viewportWidth > 0 && _viewportHeight > 0 && _activeSculptTool == null &&
            _document.Selection is { } owner && _gizmoMode != SceneGizmoMode.View &&
            _editorLayers.IsVisible(EditorLayers.Handles))
        {
            var camera = _document.Editor.SceneCamera;
            if (_sceneUiPreview && _gizmoMode is SceneGizmoMode.Rect or SceneGizmoMode.Move or SceneGizmoMode.Transform)
                _uiRect = SceneUiRect.Project(camera, owner, _viewportWidth, _viewportHeight,
                    (float)(96 * scale / _window.UiScale), moveOnly: _gizmoMode == SceneGizmoMode.Move);
            _gizmoProjection = _uiRect?.MoveProjection ?? (_uiRect == null
                ? SceneGizmo.Project(camera, owner, _gizmoMode, _viewportWidth, _viewportHeight, scale, _localAxes) : null);
        }
        var hover = _gizmoPointer is { } point ? SceneGizmo.HitTest(_gizmoProjection, point.X, point.Y) : null;
        var geometry = _activeSculptTool != null ? BuildSculptPreview(scale) :
            SceneToolGeometry.Build(_gizmoProjection, _uiRect, scale, hover, _uiRect?.HitTest(_gizmoPointer, scale) ?? -1);
        if (!_game && _viewportWidth > 0 && _viewportHeight > 0 && _activeSculptTool == null)
        {
            var editor = _document.Editor;
            var output = _gameView.Resolve(_lastGameWidth, _lastGameHeight, _lastGameDpi);
            _sceneComponentIcons.Update(editor, _editorLayers, _viewportWidth, _viewportHeight, scale);
            _sceneComponentGizmos.Update(editor, _editorLayers, _viewportWidth, _viewportHeight, scale, output.Width, output.Height);
            if (_sceneComponentIcons.Geometry.Count != 0 || _sceneComponentGizmos.Geometry.Count != 0)
                geometry = [.. geometry, .. _sceneComponentIcons.Geometry, .. _sceneComponentGizmos.Geometry];
        }
        else
        {
            _sceneComponentIcons.Clear();
            _sceneComponentGizmos.Clear();
        }
        if (SceneToolGeometry.Same(_gizmoGeometry, geometry)) return;
        _gizmoGeometry = geometry;
        _publisher.SetSceneTools(geometry);
        _publisher.InvalidateTransform(false);
    }

    private bool HandleGizmoInput(EditorWindow.Input input, int x, int y, bool inside)
    {
        if (_document.Workspace.IsPlaying || _gizmoMode == SceneGizmoMode.View || _activeSculptTool != null ||
            !_editorLayers.IsVisible(EditorLayers.Handles)) return false;
        var point = new SceneGizmoPoint(x, y);
        if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape && _gestureOwner != null)
        {
            CancelObjectGesture();
            return true;
        }
        if (input.Kind is EditorWindow.InputKind.PointerMove or EditorWindow.InputKind.PointerLeave)
        {
            SceneGizmoPoint? hover = inside && input.Kind != EditorWindow.InputKind.PointerLeave ? point : null;
            if (_gizmoPointer != hover)
            {
                _gizmoPointer = hover;
                if (_gizmoProjection != null || _uiRect != null) _gizmoDirty = _publish = true;
            }
        }
        if (_gestureOwner is { } active)
        {
            if (input.Kind == EditorWindow.InputKind.PointerMove)
            {
                ApplyObjectGesture(active, point);
                return true;
            }
            if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 0)
            {
                ApplyObjectGesture(active, point);
                bool changed = _rectDrag?.HasChanged == true ||
                    active.Transform is { } transform &&
                    _gestureStart != (transform.LocalPosition, transform.LocalRotation, transform.LocalScale);
                ClearObjectGesture();
                if (changed) _document.Editor.CommitViewportEdit(active);
                return true;
            }
        }
        if (!inside || input.Kind != EditorWindow.InputKind.PointerDown || input.Button != 0 ||
            _document.Selection is not { Transform: { } selected } owner) return false;
        _rectDrag = _uiRect?.Begin(point, _bounds.Scale);
        if (_rectDrag == null && _gizmoProjection?.CameraView is { } view &&
            SceneGizmo.HitTest(_gizmoProjection, x, y) is { } handle)
            _gizmoDrag = SceneGizmo.TryBeginDrag(view, owner, handle, x, y, _localAxes);
        if (_rectDrag == null && _gizmoDrag == null) return false;
        _gestureOwner = owner;
        _gestureStart = (selected.LocalPosition, selected.LocalRotation, selected.LocalScale);
        return true;
    }

    private void ApplyObjectGesture(GameObject owner, SceneGizmoPoint point)
    {
        if (_rectDrag != null) _rectDrag.Apply(point);
        else if (owner.Transform is { } transform && _gizmoDrag!.Update(point.X, point.Y, out var value))
        {
            transform.Position = value.WorldPosition;
            transform.Rotation = value.WorldRotation;
            transform.LocalScale = value.LocalScale;
        }
        _gizmoDirty = true;
        _document.Editor.InvalidateTransformPreview(true);
    }

    private void ClearObjectGesture()
    {
        _gestureOwner = null;
        _rectDrag = null;
        _gizmoDrag = null;
    }

    private void CancelObjectGesture()
    {
        if (_gestureOwner == null) return;
        if (_rectDrag != null) _rectDrag.Restore();
        else if (_gestureOwner.Transform is { } transform)
        {
            transform.LocalPosition = _gestureStart.Position;
            transform.LocalRotation = _gestureStart.Rotation;
            transform.LocalScale = _gestureStart.Scale;
        }
        ClearObjectGesture();
        _gizmoDirty = true;
        _document.Editor.InvalidateTransformPreview(true);
    }
}
