using System;
using System.Collections.Generic;
using System.Linq;
using BladeEngine;

namespace BladeEditor;

internal enum SceneGizmoMode { View, Move, Rotate, Scale, Rect, Transform }
internal enum SceneGizmoAxis { X, Y, Z, Screen, All }
internal enum SceneGizmoShape { Line, Ring, Point, BoundsCorner }

/// <summary>Continuous physical client pixels, measured from the top left.</summary>
internal readonly record struct SceneGizmoPoint(double X, double Y);

internal sealed record SceneGizmoHandle(SceneGizmoMode Operation, SceneGizmoAxis Axis,
    SceneGizmoShape Shape, IReadOnlyList<SceneGizmoPoint> Points, double HitRadius, int BoundsIndex = -1)
{
    /// <summary>World-unit positions relative to the projection's double-precision pivot.</summary>
    internal IReadOnlyList<Vector3d> WorldOffsets { get; init; } = [];
    internal Vector3d WorldAxis { get; init; }
    internal double WorldSize { get; init; }
    internal double DpiScale { get; init; } = 1;
    internal SceneGizmoPoint DragOrigin { get; init; }
    internal SceneGizmoPoint ScreenDirection { get; init; }
    internal double ScalePixels { get; init; }
}

internal sealed record SceneGizmoProjection(SceneGizmoPoint Pivot, Vector3d WorldPivot,
    double WorldSize, IReadOnlyList<SceneGizmoHandle> Handles)
{
    internal SceneGizmo.View? CameraView { get; init; }
}

/// <summary>The host applies these values and owns history/cancel/commit policy.</summary>
internal readonly record struct SceneGizmoTransform(Vector3d WorldPosition, Quaterniond WorldRotation, Vector3d LocalScale);

/// <summary>Host-independent handle projection, hit testing and drag geometry.</summary>
internal static class SceneGizmo
{
    internal static SceneGizmoProjection? Project(Camera camera, GameObject selection, SceneGizmoMode mode,
        double width, double height, double dpiScale = 1, bool localAxes = false)
    {
        if (mode == SceneGizmoMode.View || selection.IsDestroyed || selection.Transform is not { } transform ||
            !double.IsFinite(dpiScale) || dpiScale <= 0 || !View.TryCreate(camera, width, height, out var view))
            return null;
        Vector3d pivot = transform.Position;
        Quaterniond rotation = transform.Rotation.Normalized;
        if (!Finite(pivot) || !Finite(transform.LocalScale) || !Finite(rotation)) return null;
        Vector3d offset = pivot - view.Position;
        if (!view.ProjectOffset(offset, out var screen)) return null;
        double depth = Vector3d.Dot(offset, view.Forward);
        double unitsPerPixel = 2 * view.Lens.HalfHeight * (view.Orthographic ? 1 : depth) / (height * view.Region.Height);
        double size = unitsPerPixel * 90 * dpiScale;
        if (!double.IsFinite(size) || size <= 0) return null;
        var handles = new List<SceneGizmoHandle>();
        if (mode == SceneGizmoMode.Rect)
        {
            Bounds();
            return new(screen, pivot, size, handles.AsReadOnly()) { CameraView = view };
        }
        bool move = mode is SceneGizmoMode.Move or SceneGizmoMode.Transform;
        bool rotate = mode is SceneGizmoMode.Rotate or SceneGizmoMode.Transform;
        bool scale = mode is SceneGizmoMode.Scale or SceneGizmoMode.Transform;
        foreach (var axis in new[] { SceneGizmoAxis.X, SceneGizmoAxis.Y, SceneGizmoAxis.Z })
        {
            Vector3d basis = Basis(axis);
            Vector3d direction = localAxes ? rotation.RotateVector(basis) : basis;
            if (move) Axis(SceneGizmoMode.Move, axis, direction, 1);
            // Scale changes stored local dimensions. A world nonuniform scale
            // of a rotated object would require shear, which Transform cannot store.
            if (scale) Axis(SceneGizmoMode.Scale, axis, rotation.RotateVector(basis), mode == SceneGizmoMode.Transform ? 0.62 : 1);
            if (rotate) Ring(axis, direction, mode == SceneGizmoMode.Transform ? 0.76 : 0.86);
        }
        if (rotate) Ring(SceneGizmoAxis.Screen, view.Forward, mode == SceneGizmoMode.Transform ? 1.04 : 1.08);
        if (move) Add(SceneGizmoMode.Move, SceneGizmoAxis.Screen, SceneGizmoShape.Point, [screen], view.Forward, 8 * dpiScale,
            worldOffsets: [Vector3d.Zero]);
        if (scale)
        {
            var marker = mode == SceneGizmoMode.Transform ? (view.Right - view.Up) * (17 * dpiScale * unitsPerPixel) : Vector3d.Zero;
            if (view.ProjectOffset(offset + marker, out var point))
                Add(SceneGizmoMode.Scale, SceneGizmoAxis.All, SceneGizmoShape.Point, [point], Vector3d.Zero, 8 * dpiScale,
                    worldOffsets: [marker]);
        }
        return new(screen, pivot, size, handles.AsReadOnly()) { CameraView = view };

        void Add(SceneGizmoMode operation, SceneGizmoAxis axis, SceneGizmoShape shape,
            SceneGizmoPoint[] points, Vector3d direction, double radius, int bounds = -1,
            SceneGizmoPoint? origin = null, SceneGizmoPoint? screenDirection = null, double scalePixels = 0,
            Vector3d[]? worldOffsets = null)
        {
            handles.Add(new(operation, axis, shape, Array.AsReadOnly(points), radius, bounds)
            {
                WorldAxis = direction.Normalized, WorldSize = size, DpiScale = dpiScale,
                DragOrigin = origin ?? screen, ScreenDirection = screenDirection ?? default,
                ScalePixels = scalePixels > 0 ? scalePixels : 90 * dpiScale,
                WorldOffsets = Array.AsReadOnly(worldOffsets ?? [])
            });
        }
        void Axis(SceneGizmoMode operation, SceneGizmoAxis axis, Vector3d direction, double length)
        {
            if (!view.ProjectOffset(offset + direction * (size * length), out var end)) return;
            double projectedLength = Distance(screen, end);
            if (projectedLength < 10 * dpiScale)
            {
                // End-on axes remain explicitly selectable and use a vertical
                // screen fallback rather than an ill-conditioned ray/line solve.
                var marker = (view.Right + view.Up) * (20 * dpiScale * unitsPerPixel);
                if (view.ProjectOffset(offset + marker, out end))
                    Add(operation, axis, SceneGizmoShape.Point, [end], direction, 7 * dpiScale, worldOffsets: [marker]);
            }
            else if (operation == SceneGizmoMode.Scale)
                Add(operation, axis, SceneGizmoShape.Point, [end], direction, 7 * dpiScale,
                    worldOffsets: [direction * (size * length)]);
            else if (view.ProjectOffset(offset + direction * (size * 0.16), out var start))
                Add(operation, axis, SceneGizmoShape.Line, [start, end], direction, 6 * dpiScale,
                    worldOffsets: [direction * (size * 0.16), direction * (size * length)]);
        }
        void Ring(SceneGizmoAxis axis, Vector3d direction, double radius)
        {
            Vector3d u = Vector3d.Cross(direction, Math.Abs(direction.Y) < 0.8 ? Vector3d.Up : Vector3d.Right).Normalized;
            Vector3d v = Vector3d.Cross(direction, u).Normalized;
            var points = new SceneGizmoPoint[65];
            var worldPoints = new Vector3d[points.Length];
            for (int i = 0; i < points.Length; ++i)
            {
                double angle = 2 * Math.PI * i / (points.Length - 1);
                worldPoints[i] = (u * Math.Cos(angle) + v * Math.Sin(angle)) * (size * radius);
                if (!view.ProjectOffset(offset + worldPoints[i], out points[i]))
                    return;
            }
            Add(SceneGizmoMode.Rotate, axis, SceneGizmoShape.Ring, points, direction, 6 * dpiScale, worldOffsets: worldPoints);
        }
        void Bounds()
        {
            Vector3d min = new(-0.5), max = new(0.5);
            var mesh = selection.GetComponent<MeshFilter>()?.SharedMesh ?? selection.GetComponent<MeshRenderer>()?.Mesh;
            if (mesh is { VertexCount: > 0 })
            {
                min = new(double.PositiveInfinity); max = new(double.NegativeInfinity);
                var data = mesh.Vertices.Span;
                for (int i = 0; i < mesh.VertexCount; ++i)
                {
                    int start = i * Mesh.FloatsPerVertex;
                    min = new(Math.Min(min.X, data[start]), Math.Min(min.Y, data[start + 1]), Math.Min(min.Z, data[start + 2]));
                    max = new(Math.Max(max.X, data[start]), Math.Max(max.Y, data[start + 1]), Math.Max(max.Z, data[start + 2]));
                }
            }
            // Pick the object's most camera-facing local plane. Its corners are
            // real world geometry, not a screen-space rectangle unprojected later.
            Vector3d worldScale = transform.Scale;
            Vector3d localCenter = (min + max) * 0.5;
            Vector3d extents = (max - min) * 0.5;
            var centerWorld = rotation.RotateVector(new(localCenter.X * worldScale.X,
                localCenter.Y * worldScale.Y, localCenter.Z * worldScale.Z));
            Vector3d[] axes = [rotation.Right, rotation.Up, rotation.Forward];
            double[] dimensions = [extents.X * worldScale.X, extents.Y * worldScale.Y, extents.Z * worldScale.Z];
            int normal = Enumerable.Range(0, 3).MaxBy(index => Math.Abs(Vector3d.Dot(axes[index], view.Forward)));
            int[] plane = Enumerable.Range(0, 3).Where(index => index != normal).ToArray();
            int horizontal = Math.Abs(Vector3d.Dot(axes[plane[0]], view.Right)) >= Math.Abs(Vector3d.Dot(axes[plane[1]], view.Right)) ? plane[0] : plane[1];
            int vertical = plane.First(index => index != horizontal);
            Vector3d halfWidth = axes[horizontal] * dimensions[horizontal];
            Vector3d halfHeight = axes[vertical] * dimensions[vertical];
            if (Vector3d.Dot(halfWidth, view.Right) < 0) halfWidth = -halfWidth;
            if (Vector3d.Dot(halfHeight, view.Up) < 0) halfHeight = -halfHeight;
            Vector3d[] worldPoints = [centerWorld - halfWidth + halfHeight, centerWorld + halfWidth + halfHeight,
                centerWorld + halfWidth - halfHeight, centerWorld - halfWidth - halfHeight,
                centerWorld + halfHeight, centerWorld + halfWidth, centerWorld - halfHeight, centerWorld - halfWidth];
            if (!view.ProjectOffset(offset + centerWorld, out var center)) return;
            var points = new SceneGizmoPoint[worldPoints.Length];
            for (int i = 0; i < worldPoints.Length; i++)
                if (!view.ProjectOffset(offset + worldPoints[i], out points[i])) return;
            for (int i = 0; i < 8; ++i)
            {
                var outward = new SceneGizmoPoint(points[i].X - center.X, points[i].Y - center.Y);
                SceneGizmoAxis axis = i < 4 ? SceneGizmoAxis.All : (SceneGizmoAxis)(i % 2 == 0 ? vertical : horizontal);
                Vector3d direction = i < 4 ? Vector3d.Zero : axes[i % 2 == 0 ? vertical : horizontal];
                double lengthOut = Math.Sqrt(outward.X * outward.X + outward.Y * outward.Y);
                Add(SceneGizmoMode.Scale, axis, SceneGizmoShape.BoundsCorner, [points[i]], direction, 8 * dpiScale,
                    i, center, lengthOut > 0 ? new(outward.X / lengthOut, outward.Y / lengthOut) : new(1, 0), Math.Max(6 * dpiScale, lengthOut),
                    worldOffsets: [worldPoints[i]]);
            }
            Add(SceneGizmoMode.Move, SceneGizmoAxis.Screen, SceneGizmoShape.Point, [center], view.Forward, 8 * dpiScale, 8,
                worldOffsets: [centerWorld]);
        }
    }

    internal static SceneGizmoHandle? HitTest(SceneGizmoProjection? projection, double x, double y)
    {
        if (projection is null || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        var point = new SceneGizmoPoint(x, y);
        SceneGizmoHandle? best = null;
        double bestScore = double.PositiveInfinity;
        foreach (var handle in projection.Handles)
        {
            if (handle.Points.Count == 0 || handle.HitRadius <= 0) continue;
            double distance = handle.Shape is SceneGizmoShape.Point or SceneGizmoShape.BoundsCorner
                ? Distance(point, handle.Points[^1]) : double.PositiveInfinity;
            for (int i = 1; handle.Shape is SceneGizmoShape.Line or SceneGizmoShape.Ring && i < handle.Points.Count; ++i)
                distance = Math.Min(distance, SegmentDistance(point, handle.Points[i - 1], handle.Points[i]));
            double score = distance / handle.HitRadius;
            if (score <= 1 && score < bestScore) { best = handle; bestScore = score; }
        }
        return best;
    }

    internal static SceneGizmoDrag? TryBeginDrag(Camera camera, GameObject selection, SceneGizmoHandle handle,
        double x, double y, double width, double height, bool localAxes = false)
    {
        return View.TryCreate(camera, width, height, out var view)
            ? TryBeginDrag(view, selection, handle, x, y, localAxes) : null;
    }

    internal static SceneGizmoDrag? TryBeginDrag(View view, GameObject selection, SceneGizmoHandle handle,
        double x, double y, bool localAxes = false)
    {
        if (selection.IsDestroyed || selection.Transform is not { } transform ||
            !double.IsFinite(x) || !double.IsFinite(y)) return null;
        if (handle.Operation is not (SceneGizmoMode.Move or SceneGizmoMode.Rotate or SceneGizmoMode.Scale)) return null;
        var result = new SceneGizmoDrag(view, selection, transform, handle, new(x, y), localAxes);
        return result.IsValid ? result : null;
    }

    internal static Vector3d Basis(SceneGizmoAxis axis) => axis switch
    {
        SceneGizmoAxis.X => Vector3d.Right, SceneGizmoAxis.Y => Vector3d.Up, SceneGizmoAxis.Z => Vector3d.Forward, _ => Vector3d.Zero
    };
    internal static bool Finite(Vector3d value) => double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);
    internal static bool Finite(Quaterniond value) => double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z) && double.IsFinite(value.W);
    internal static double Distance(SceneGizmoPoint a, SceneGizmoPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static double SegmentDistance(SceneGizmoPoint p, SceneGizmoPoint a, SceneGizmoPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double length = dx * dx + dy * dy;
        double t = length < 1e-20 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0, 1);
        return Distance(p, new(a.X + t * dx, a.Y + t * dy));
    }

    /// <summary>Frozen camera. Right is intentionally negated to match CameraPose.</summary>
    internal sealed class View
    {
        internal Vector3d Position, Right, Up, Forward;
        internal CameraProjectionParameters Lens;
        internal CameraViewportRect Region;
        internal double Width, Height;
        internal bool Orthographic => Lens.Projection == CameraProjection.Orthographic;
        internal static bool TryCreate(Camera camera, double width, double height, out View view)
        {
            view = null!;
            if (camera.transform is not { } transform || width < 1 || height < 1 || !double.IsFinite(width + height) ||
                !camera.ViewportRect.IsValid) return false;
            try
            {
                var rotation = transform.Rotation.Normalized;
                var region = camera.ViewportRect;
                var lens = camera.GetProjectionParameters((float)(width * region.Width / (height * region.Height)));
                if (!Finite(transform.Position) || !Finite(rotation) || lens.HalfWidth <= 0 || lens.HalfHeight <= 0) return false;
                view = new() { Position = transform.Position, Right = rotation.Right, Up = rotation.Up,
                    Forward = rotation.Forward, Lens = lens, Region = region, Width = width, Height = height };
                return true;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException) { return false; }
        }
        internal bool ProjectOffset(Vector3d offset, out SceneGizmoPoint point)
        {
            point = default;
            double depth = Vector3d.Dot(offset, Forward);
            if (!Finite(offset) || depth < Lens.NearClip - 1e-8 || depth > Lens.FarClip) return false;
            double x = Vector3d.Dot(offset, Right), y = Vector3d.Dot(offset, Up);
            if (!Orthographic) { x /= depth; y /= depth; }
            double vx = 0.5 + (x - Lens.CenterX) / (2 * Lens.HalfWidth);
            double vy = 0.5 + (y - Lens.CenterY) / (2 * Lens.HalfHeight);
            point = new((Region.X + vx * Region.Width) * Width, Height - (Region.Y + vy * Region.Height) * Height);
            return double.IsFinite(point.X) && double.IsFinite(point.Y);
        }
        // Origins are relative to a supplied pivot, preserving small offsets in large worlds.
        internal CameraRay Ray(SceneGizmoPoint point, Vector3d pivot)
        {
            double vx = (point.X / Width - Region.X) / Region.Width;
            double vy = ((Height - point.Y) / Height - Region.Y) / Region.Height;
            double scale = Orthographic ? 1 : Lens.NearClip;
            var offset = Forward * Lens.NearClip +
                Right * ((Lens.CenterX + (2 * vx - 1) * Lens.HalfWidth) * scale) +
                Up * ((Lens.CenterY + (2 * vy - 1) * Lens.HalfHeight) * scale);
            return new((Position - pivot) + offset, Orthographic ? Forward : offset.Normalized);
        }
    }
}

/// <summary>A frozen drag session; Update calculates data and never mutates the owner.</summary>
internal sealed class SceneGizmoDrag
{
    private readonly SceneGizmo.View _view;
    private readonly GameObject _owner;
    private readonly Transform _transform;
    private readonly SceneGizmoHandle _handle;
    private readonly SceneGizmoPoint _start;
    private readonly SceneGizmoTransform _initial;
    private readonly Vector3d _axis;
    private readonly double _size;
    private readonly bool _axisRay, _rotationPlane;
    private readonly double _startAxis;
    private readonly Vector3d _startPlane, _startRotation;
    private readonly SceneGizmoPoint _screenAxis;
    private double _lastAngle, _angle;
    internal bool IsValid { get; }

    internal SceneGizmoDrag(SceneGizmo.View view, GameObject owner, Transform transform,
        SceneGizmoHandle handle, SceneGizmoPoint start, bool localAxes)
    {
        _view = view; _owner = owner; _transform = transform; _handle = handle; _start = start;
        _initial = new(transform.Position, transform.Rotation.Normalized, transform.LocalScale);
        _axis = handle.WorldAxis.SqrMagnitude > 0 ? handle.WorldAxis.Normalized :
            (localAxes || handle.Operation == SceneGizmoMode.Scale
                ? _initial.WorldRotation.RotateVector(SceneGizmo.Basis(handle.Axis)) : SceneGizmo.Basis(handle.Axis));
        if (handle.Axis == SceneGizmoAxis.Screen) _axis = view.Forward;
        _size = handle.WorldSize > 0 ? handle.WorldSize : 1;
        var ray = view.Ray(start, _initial.WorldPosition);
        _axisRay = AxisParameter(ray, _axis, out _startAxis);
        bool hasPlane = PlanePoint(ray, view.Forward, out _startPlane);
        _rotationPlane = PlanePoint(ray, _axis, out _startRotation) &&
            _startRotation.Magnitude > _size * 0.02 && _startRotation.Magnitude < _size * 20;
        if (view.ProjectOffset(_initial.WorldPosition - view.Position, out var origin) &&
            view.ProjectOffset((_initial.WorldPosition - view.Position) + _axis * _size, out var end))
        {
            double length = SceneGizmo.Distance(origin, end);
            _screenAxis = length > 10 * handle.DpiScale
                ? new((end.X - origin.X) / length, (end.Y - origin.Y) / length) : new(0, -1);
            // The virtual end-on marker is not on the geometric axis. Never
            // solve a nearly parallel axis/ray pair from that marker's offset.
            if (length <= 10 * handle.DpiScale) _axisRay = false;
        }
        else { _screenAxis = new(0, -1); _axisRay = false; }
        IsValid = SceneGizmo.Finite(_initial.WorldPosition) && SceneGizmo.Finite(_initial.LocalScale) &&
            SceneGizmo.Finite(_initial.WorldRotation) && (handle.Axis != SceneGizmoAxis.Screen || hasPlane);
    }

    internal bool Update(double x, double y, out SceneGizmoTransform result)
    {
        result = _initial;
        if (!IsValid || _owner.IsDestroyed || _owner.Transform != _transform || _owner.Scene?.IsUnloaded == true ||
            !double.IsFinite(x) || !double.IsFinite(y)) return false;
        var point = new SceneGizmoPoint(x, y);
        var ray = _view.Ray(point, _initial.WorldPosition);
        double dx = x - _start.X, dy = y - _start.Y;
        if (_handle.Operation == SceneGizmoMode.Move)
        {
            Vector3d delta;
            if (_handle.Axis == SceneGizmoAxis.Screen)
            {
                if (!PlanePoint(ray, _view.Forward, out var hit)) return false;
                delta = hit - _startPlane;
            }
            else delta = _axis * AxisDelta(ray, dx, dy);
            result = result with { WorldPosition = _initial.WorldPosition + delta };
        }
        else if (_handle.Operation == SceneGizmoMode.Rotate)
        {
            double angle;
            if (_rotationPlane && PlanePoint(ray, _axis, out var current) && current.SqrMagnitude > 1e-20)
            {
                var a = _startRotation.Normalized; var b = current.Normalized;
                double raw = Math.Atan2(Vector3d.Dot(_axis, Vector3d.Cross(a, b)), Math.Clamp(Vector3d.Dot(a, b), -1, 1));
                _angle += Math.IEEERemainder(raw - _lastAngle, 2 * Math.PI);
                _lastAngle = raw;
                angle = _angle;
            }
            else
            {
                // A ring seen edge-on has no stable ray/plane intersection.
                // Drag perpendicular to the projected axis in that case.
                angle = (-_screenAxis.Y * dx + _screenAxis.X * dy) / Math.Max(1, 90 * _handle.DpiScale);
            }
            result = result with { WorldRotation = (Quaterniond.FromAxisAngle(_axis, angle) * _initial.WorldRotation).Normalized };
        }
        else if (_handle.Operation == SceneGizmoMode.Scale)
        {
            double factor;
            if (_handle.Shape == SceneGizmoShape.BoundsCorner)
            {
                if (_handle.BoundsIndex < 4)
                {
                    double sx = _start.X - _handle.DragOrigin.X, sy = _start.Y - _handle.DragOrigin.Y;
                    double denominator = sx * sx + sy * sy;
                    if (denominator < 1e-12) return false;
                    factor = ((x - _handle.DragOrigin.X) * sx + (y - _handle.DragOrigin.Y) * sy) / denominator;
                }
                else factor = 1 + (dx * _handle.ScreenDirection.X + dy * _handle.ScreenDirection.Y) / _handle.ScalePixels;
            }
            else if (_handle.Axis == SceneGizmoAxis.All)
                factor = Math.Exp(Math.Clamp((dx - dy) / Math.Max(1, 100 * _handle.DpiScale), -7, 7));
            else factor = 1 + AxisDelta(ray, dx, dy) / _size;
            factor = Math.Clamp(factor, 0.001, 1000);
            var scale = _initial.LocalScale;
            if (_handle.Axis is SceneGizmoAxis.X or SceneGizmoAxis.All) scale.X *= factor;
            if (_handle.Axis is SceneGizmoAxis.Y or SceneGizmoAxis.All) scale.Y *= factor;
            if (_handle.Axis is SceneGizmoAxis.Z or SceneGizmoAxis.All) scale.Z *= factor;
            result = result with { LocalScale = scale };
        }
        return SceneGizmo.Finite(result.WorldPosition) && SceneGizmo.Finite(result.WorldRotation) && SceneGizmo.Finite(result.LocalScale);
    }

    private double AxisDelta(CameraRay ray, double dx, double dy) =>
        _axisRay && AxisParameter(ray, _axis, out double value) ? value - _startAxis :
            (dx * _screenAxis.X + dy * _screenAxis.Y) * _size / Math.Max(1, 90 * _handle.DpiScale);

    private static bool AxisParameter(CameraRay ray, Vector3d axis, out double value)
    {
        value = 0;
        double dot = Vector3d.Dot(axis, ray.Direction), denominator = 1 - dot * dot;
        if (denominator < 1e-4 || axis.SqrMagnitude < 0.5) return false;
        value = (Vector3d.Dot(axis, ray.Origin) - dot * Vector3d.Dot(ray.Direction, ray.Origin)) / denominator;
        double rayDistance = value * dot - Vector3d.Dot(ray.Direction, ray.Origin);
        return double.IsFinite(value) && rayDistance >= 0;
    }
    private static bool PlanePoint(CameraRay ray, Vector3d normal, out Vector3d point)
    {
        point = default;
        double denominator = Vector3d.Dot(ray.Direction, normal);
        if (Math.Abs(denominator) < 1e-5) return false;
        double distance = -Vector3d.Dot(ray.Origin, normal) / denominator;
        if (!double.IsFinite(distance) || distance < 0) return false;
        point = ray.GetPoint(distance);
        return SceneGizmo.Finite(point);
    }
}
