using BladeEngine;

namespace BladeEditor;

/// <summary>Collects Editor-only component callbacks into native Scene line meshes.</summary>
internal sealed class SceneComponentGizmos
{
    private const int MaxFrameLines = 32768;
    private readonly EditorGizmoContext _context = new();
    private readonly SceneGizmoLines _lines = new();
    private readonly HashSet<EditorGizmoDrawer> _failed = [];
    private readonly HashSet<EditorGizmoDrawer> _failedThisFrame = [];
    private readonly List<EditorGizmoDrawer> _recovered = [];
    private IReadOnlyList<EditorLayer>? _registrations;
    private IReadOnlyList<SceneToolMesh> _geometry = [];
    private bool _budgetReported;
    private bool _updating, _clearRequested;

    internal IReadOnlyList<SceneToolMesh> Geometry => _geometry;
    internal event Action<Exception>? DrawFailed;

    internal void Clear()
    {
        // A drawer may change its category while it is running. Registry events
        // must not reset the borrowed context in the middle of that callback.
        if (_updating) { _clearRequested = true; return; }
        _context.Reset(false);
        _lines.Clear();
        _geometry = [];
        _failed.Clear();
        _failedThisFrame.Clear();
        _recovered.Clear();
        _registrations = null;
        _budgetReported = false;
    }

    internal void Update(EditorScene editor, IEditorLayerService? layers, int width, int height,
        double pixelsPerDip, int gameViewportWidth = 1920, int gameViewportHeight = 1080)
    {
        if (_updating) throw new InvalidOperationException("Scene gizmo collection cannot reenter itself.");
        _updating = true;
        try { UpdateCore(editor, layers, width, height, pixelsPerDip, gameViewportWidth, gameViewportHeight); }
        finally
        {
            _updating = false;
            if (_clearRequested) { _clearRequested = false; Clear(); }
        }
    }

    private void UpdateCore(EditorScene editor, IEditorLayerService? layers, int width, int height,
        double pixelsPerDip, int gameViewportWidth, int gameViewportHeight)
    {
        if (layers == null || !SceneGizmo.View.TryCreate(editor.SceneCamera, width, height, out var view))
        { Clear(); return; }
        var registrations = layers.GetLayers();
        if (!ReferenceEquals(_registrations, registrations))
        {
            _failed.Clear();
            _registrations = registrations;
        }
        _lines.Begin(view, pixelsPerDip);
        _failedThisFrame.Clear();
        int lineCount = 0;
        bool truncated = false;
        foreach (var owner in editor.Scene.Objects)
        {
            if (owner.IsDestroyed || !owner.ActiveInHierarchy || owner.Transform is not { } transform ||
                (editor.VisibleLayers & (1u << Math.Clamp(owner.Layer, 0, 31))) == 0) continue;
            bool selected = ReferenceEquals(owner, editor.Selection);
            bool inHierarchy = selected;
            for (var ancestor = owner.Parent; !inHierarchy && ancestor != null; ancestor = ancestor.Parent)
                inHierarchy = ReferenceEquals(ancestor, editor.Selection);
            var origin = transform.Position;
            var rotation = transform.Rotation.Normalized;
            var scale = transform.Scale;
            foreach (var registration in registrations)
            {
                if (!registration.IsVisible || registration.Drawers.Count == 0 || registration.ComponentType is not { } type) continue;
                foreach (var component in owner.Components)
                {
                    if (!component.isActiveAndEnabled || !type.IsInstanceOfType(component)) continue;
                    foreach (var drawer in registration.Drawers)
                    {
                        _context.Reset(selected, gameViewportWidth, gameViewportHeight, inHierarchy, selected);
                        if (!drawer.TryDraw(component, _context, out var error))
                        {
                            if (error != null)
                            {
                                _failedThisFrame.Add(drawer);
                                if (_failed.Add(drawer))
                                    DrawFailed?.Invoke(new InvalidOperationException($"Gizmo drawing failed for {type.FullName}.", error));
                            }
                            continue;
                        }
                        foreach (var line in _context.Lines)
                        {
                            if (lineCount++ >= MaxFrameLines) { truncated = true; goto Complete; }
                            var from = new Vector3d(line.From.X, line.From.Y, line.From.Z);
                            var to = new Vector3d(line.To.X, line.To.Y, line.To.Z);
                            if (line.UseTransformScale)
                            {
                                from = new(from.X * scale.X, from.Y * scale.Y, from.Z * scale.Z);
                                to = new(to.X * scale.X, to.Y * scale.Y, to.Z * scale.Z);
                            }
                            _lines.AddLine(origin + rotation.RotateVector(from), origin + rotation.RotateVector(to),
                                line.Color, line.WidthPixels, line.DepthTest);
                        }
                    }
                }
            }
        }
    Complete:
        _geometry = _lines.Complete();
        if ((truncated || _lines.Truncated) && !_budgetReported)
            DrawFailed?.Invoke(new InvalidOperationException("The Editor gizmo line budget was reached; remaining lines were omitted."));
        _budgetReported = truncated || _lines.Truncated;
        // One successful component must not clear another component's failure
        // from the same drawer. Recovery is determined across the whole frame.
        _recovered.Clear();
        foreach (var failed in _failed)
            if (!_failedThisFrame.Contains(failed)) _recovered.Add(failed);
        foreach (var recovered in _recovered) _failed.Remove(recovered);
        _recovered.Clear();
        _context.Reset(false);
    }
}
