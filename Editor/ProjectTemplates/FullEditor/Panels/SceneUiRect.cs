using System.Numerics;
using BladeEngine;
using BladeEngine.UI;

namespace BladeEditor;

/// <summary>Editor rectangle handles for independently positioned Canvas children.</summary>
internal sealed class SceneUiRect
{
    internal const int BodyHandle = 4;
    private static readonly Vector2[] CornerFractions = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
    private readonly RectTransform _target;
    private readonly UiRect _rect;
    private readonly Matrix3x2 _parentInverse;
    private readonly Matrix3x2 _localTransform;
    private readonly Matrix3x2 _localInverse;
    private readonly Func<SceneGizmoPoint, Vector2?> _screenToCanvas;
    private readonly bool _editable;

    private SceneUiRect(RectTransform target, UiRect rect, SceneGizmoPoint[] corners, Matrix3x2 parentInverse,
        Matrix3x2 localTransform, Matrix3x2 localInverse, Func<SceneGizmoPoint, Vector2?> screenToCanvas, bool editable)
    {
        _target = target;
        _rect = rect;
        Corners = corners;
        _parentInverse = parentInverse;
        _localTransform = localTransform;
        _localInverse = localInverse;
        _screenToCanvas = screenToCanvas;
        _editable = editable;
    }

    internal IReadOnlyList<SceneGizmoPoint> Corners { get; }
    internal IReadOnlyList<Vector3d> WorldOffsets { get; init; } = [];
    internal Vector3d Origin { get; init; }
    internal SceneGizmo.View CameraView { get; init; } = null!;
    internal bool MoveOnly { get; init; }
    internal SceneGizmoProjection? MoveProjection { get; init; }

    internal static SceneUiRect? Project(Camera camera, GameObject selected, int width, int height, float dpi,
        UiPreviewViewport? preview = null, bool moveOnly = false)
    {
        if (width <= 0 || height <= 0 || selected.GetComponent<RectTransform>() is not { enabled: true } target) return null;
        var chain = new Stack<GameObject>();
        GameObject? canvasOwner = selected;
        while (canvasOwner != null && canvasOwner.GetComponent<Canvas>() is not { enabled: true })
        {
            chain.Push(canvasOwner);
            canvasOwner = canvasOwner.Parent;
        }
        if (canvasOwner?.GetComponent<Canvas>() is not { } canvas) return null;
        if (preview is { } displayView && canvas.TargetDisplay != displayView.TargetDisplay) return null;
        if (!UiCanvasPreviewPlane.TryCreate(canvas, preview?.GameWidth ?? width, preview?.GameHeight ?? height,
            preview?.GameDpi ?? dpi, out var plane)) return null;
        if (!SceneGizmo.View.TryCreate(camera, width, height, out var view)) return null;

        bool canvasRoot = chain.Count == 0;
        var rect = plane.LogicalRect;
        var parentMatrix = Matrix3x2.Identity;
        // The WorldSpace plane already contains the root's spatial TRS. A screen
        // design plane remains axis aligned; only its content uses root 2D TRS.
        var matrix = canvasRoot || canvas.RenderMode == CanvasRenderMode.WorldSpace
            ? Matrix3x2.Identity : canvas.RectTransform.GetCanvasMatrix(rect);
        while (chain.TryPop(out var owner))
        {
            if (owner.GetComponent<RectTransform>() is not { enabled: true } current) continue;
            if (owner.Parent?.GetComponent<LayoutGroup>() is { enabled: true } &&
                owner.GetComponent<LayoutElement>() is not { enabled: true, IgnoreLayout: true }) return null;
            if (owner.GetComponent<ContentSizeFitter>() is { enabled: true } ||
                owner.GetComponent<AspectRatioFitter>() is { enabled: true }) return null;
            if (owner.Parent?.GetComponent<ScrollRect>() is { enabled: true } scroll &&
                ReferenceEquals(owner.Parent.Children.FirstOrDefault(child => child.Name == scroll.ContentName), owner))
                matrix = Matrix3x2.CreateTranslation(-scroll.ScrollOffset.X, scroll.ScrollOffset.Y) * matrix;
            rect = current.Resolve(rect);
            if (rect.IsEmpty) return null;
            parentMatrix = matrix;
            matrix = current.GetCanvasMatrix(rect) * matrix;
        }

        var local = canvasRoot ? Matrix3x2.Identity :
            Matrix3x2.CreateScale(target.LocalScale) * Matrix3x2.CreateRotation(Radians(target.Rotation));
        if (!Matrix3x2.Invert(parentMatrix, out var parentInverse) || !Matrix3x2.Invert(local, out var localInverse)) return null;
        var corners = new SceneGizmoPoint[4];
        var worldPoints = new Vector3d[4];
        for (int i = 0; i < corners.Length; i++)
        {
            Vector2 point = Vector2.Transform(rect.Position + rect.Size * CornerFractions[i], matrix);
            worldPoints[i] = plane.CanvasToWorldOffset(point);
            if (!view.ProjectOffset((plane.Origin - view.Position) + worldPoints[i], out corners[i])) return null;
            if (!double.IsFinite(corners[i].X) || !double.IsFinite(corners[i].Y)) return null;
        }
        return new SceneUiRect(target, rect, corners, parentInverse, local, localInverse, Unproject, !canvasRoot)
        {
            WorldOffsets = Array.AsReadOnly(worldPoints), Origin = plane.Origin, CameraView = view,
            MoveOnly = moveOnly, MoveProjection = moveOnly && !canvasRoot ? ProjectMove() : null
        };

        SceneGizmoProjection? ProjectMove()
        {
            var pivot = plane.CanvasToWorldOffset(Vector2.Transform(rect.Position + rect.Size * (Vector2)target.Pivot, matrix));
            var pivotFromEye = (plane.Origin - view.Position) + pivot;
            if (!view.ProjectOffset(pivotFromEye, out var screen)) return null;
            double depth = Vector3d.Dot(pivotFromEye, view.Forward);
            double dpiScale = dpi / 96d;
            double size = 2 * view.Lens.HalfHeight * (view.Orthographic ? 1 : depth) /
                (view.Height * view.Region.Height) * 90 * dpiScale;
            if (!double.IsFinite(size) || size <= 0) return null;
            var handles = new List<SceneGizmoHandle>();
            AddAxis(SceneGizmoAxis.X, Vector2.UnitX);
            AddAxis(SceneGizmoAxis.Y, Vector2.UnitY);
            handles.Add(new(SceneGizmoMode.Move, SceneGizmoAxis.Screen, SceneGizmoShape.Point, [screen], 8 * dpiScale)
                { WorldOffsets = [Vector3d.Zero] });
            return new(screen, plane.Origin + pivot, size, handles.AsReadOnly()) { CameraView = view };

            void AddAxis(SceneGizmoAxis axis, Vector2 direction)
            {
                var logical = Vector2.TransformNormal(direction, parentMatrix);
                var world = (plane.CanvasToWorldOffset(logical) - plane.CanvasToWorldOffset(Vector2.Zero)).Normalized;
                var tip = world * size;
                var shaft = tip * .16;
                if (!view.ProjectOffset(pivotFromEye + shaft, out var start) ||
                    !view.ProjectOffset(pivotFromEye + tip, out var end) ||
                    SceneGizmo.Distance(start, end) < 10 * dpiScale) return;
                handles.Add(new(SceneGizmoMode.Move, axis, SceneGizmoShape.Line, [start, end], 6 * dpiScale)
                    { WorldOffsets = [shaft, tip] });
            }
        }

        Vector2? Unproject(SceneGizmoPoint point)
        {
            // Keep the frozen ray relative to the same double-precision origin
            // used for drawing, including screen canvases at large world positions.
            var ray = view.Ray(point, plane.Origin);
            return plane.TryRaycastOffset(ray.Origin, ray.Direction, out var logical) ? logical : null;
        }
    }

    internal int HitTest(SceneGizmoPoint? pointer, double dpi)
    {
        if (pointer is not { } point) return -1;
        double radiusSquared = 64 * dpi * dpi;
        for (int index = 0; !MoveOnly && index < Corners.Count; index++)
        {
            double x = point.X - Corners[index].X, y = point.Y - Corners[index].Y;
            if (x * x + y * y <= radiusSquared) return index;
        }
        bool positive = false, negative = false;
        for (int index = 0; index < Corners.Count; index++)
        {
            var from = Corners[index];
            var to = Corners[(index + 1) % Corners.Count];
            double side = (to.X - from.X) * (point.Y - from.Y) - (to.Y - from.Y) * (point.X - from.X);
            positive |= side > 0;
            negative |= side < 0;
        }
        return positive == negative ? -1 : BodyHandle;
    }

    internal Gesture? Begin(SceneGizmoPoint point, double dpi)
    {
        // Canvas roots expose their design outline without a resize gesture.
        // Screen design dimensions come from Game output, rather than SizeDelta.
        if (!_editable) return null;
        var move = SceneGizmo.HitTest(MoveProjection, point.X, point.Y);
        int handle = move != null ? BodyHandle : HitTest(point, dpi);
        if (handle < 0 || _screenToCanvas(point) is not { } canvasPoint) return null;
        return new Gesture(this, handle, Vector2.Transform(canvasPoint, _parentInverse), move?.Axis ?? SceneGizmoAxis.Screen);
    }

    private static float Radians(float degrees) => degrees * MathF.PI / 180;

    internal sealed class Gesture(SceneUiRect tool, int handle, Vector2 start, SceneGizmoAxis moveAxis)
    {
        private readonly Vector2 _position = tool._target.AnchoredPosition;
        private readonly Vector2 _size = tool._target.SizeDelta;
        internal GameObject Owner => tool._target.gameObject;
        private bool IsLive => !Owner.IsDestroyed && tool._target.IsAttached;
        internal bool HasChanged => IsLive && ((Vector2)tool._target.AnchoredPosition != _position ||
            (Vector2)tool._target.SizeDelta != _size);

        internal bool Apply(SceneGizmoPoint point)
        {
            if (!IsLive || tool._screenToCanvas(point) is not { } canvasPoint) return false;
            Vector2 delta = Vector2.Transform(canvasPoint, tool._parentInverse) - start;
            if (handle == BodyHandle)
            {
                if (moveAxis == SceneGizmoAxis.X) delta.Y = 0;
                if (moveAxis == SceneGizmoAxis.Y) delta.X = 0;
                return Set(_position + delta, _size);
            }

            Vector2 fraction = CornerFractions[handle];
            Vector2 localDelta = Vector2.TransformNormal(delta, tool._localInverse);
            Vector2 sizeDelta = localDelta * (2 * fraction - Vector2.One);
            sizeDelta = Vector2.Max(sizeDelta, Vector2.One - tool._rect.Size);
            Vector2 opposite = Vector2.One - fraction;
            Vector2 pivot = tool._target.Pivot;
            Vector2 positionDelta = Vector2.TransformNormal(sizeDelta * (pivot - opposite), tool._localTransform);
            return Set(_position + positionDelta, _size + sizeDelta);
        }

        internal bool Restore() => HasChanged && Set(_position, _size);

        private bool Set(Vector2 position, Vector2 size)
        {
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(size.X) || !float.IsFinite(size.Y) ||
                ((Vector2)tool._target.AnchoredPosition == position && (Vector2)tool._target.SizeDelta == size)) return false;
            tool._target.anchoredPosition = position;
            tool._target.SizeDelta = size;
            return true;
        }
    }
}
