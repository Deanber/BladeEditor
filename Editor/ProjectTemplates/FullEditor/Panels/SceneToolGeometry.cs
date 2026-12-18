using BladeEngine;

namespace BladeEditor;

/// <summary>Regular world-space triangles rendered as Scene tools.</summary>
internal sealed record SceneToolMesh(float[] Vertices, uint[] Indices, uint Color, Vector3d Origin, bool DepthTest = false);

internal static class SceneToolGeometry
{
    private const uint Black = 0xff000000;
    private const uint X = 0xff6e67f2, Y = 0xff68dc81, Z = 0xffff9e67;
    private const uint Neutral = 0xfff1ede6, RectColor = 0xffedd06f, Highlight = 0xff63d4ff;

    internal static IReadOnlyList<SceneToolMesh> Build(SceneGizmoProjection? projection, SceneUiRect? rect,
        double dpi, SceneGizmoHandle? hover, int rectHover)
    {
        var view = rect?.CameraView ?? projection?.CameraView;
        if (view == null || !double.IsFinite(dpi) || dpi <= 0) return [];
        var origin = projection?.WorldPivot ?? rect!.Origin;
        var batches = new Dictionary<uint, Builder> { [Black] = new(Black, origin) };
        if (rect != null)
        {
            var rectPoints = projection == null ? rect.WorldOffsets :
                rect.WorldOffsets.Select(offset => offset + (rect.Origin - origin)).ToArray();
            Path(rectPoints, RectColor, 1.4, true);
            if (!rect.MoveOnly)
                for (int i = 0; i < rectPoints.Count; i++)
                    Square(rectPoints[i], rectHover == i ? Highlight : RectColor, 3.5);
        }
        if (projection != null)
        {
            var corners = projection.Handles.Where(handle => handle.Shape == SceneGizmoShape.BoundsCorner && handle.BoundsIndex is >= 0 and < 4)
                .OrderBy(handle => handle.BoundsIndex).Select(handle => handle.WorldOffsets[^1]).ToArray();
            if (corners.Length == 4) Path(corners, RectColor, 1.4, true);
            foreach (var handle in projection.Handles)
            {
                var points = handle.WorldOffsets;
                if (points.Count == 0) continue;
                bool highlighted = SameHandle(handle, hover);
                uint color = highlighted ? Highlight : handle.Shape == SceneGizmoShape.BoundsCorner ? RectColor : AxisColor(handle.Axis);
                switch (handle.Shape)
                {
                    case SceneGizmoShape.Ring:
                        Path(points, color, highlighted ? 2.6 : 1.7, true);
                        break;
                    case SceneGizmoShape.Line:
                        Path(points, color, highlighted ? 2.6 : 1.7, false);
                        if (points.Count > 1 && handle.Operation == SceneGizmoMode.Move) Arrow(points[^2], points[^1], color);
                        break;
                    case SceneGizmoShape.Point:
                        if (handle.Axis is SceneGizmoAxis.X or SceneGizmoAxis.Y or SceneGizmoAxis.Z)
                            Line(Vector3d.Zero, points[^1], color, highlighted ? 2.6 : 1.7);
                        Square(points[^1], color, highlighted ? 4.5 : 3.5);
                        break;
                    case SceneGizmoShape.BoundsCorner:
                        Square(points[^1], color, highlighted ? 4.5 : 3.5);
                        break;
                }
            }
        }
        return batches.Values.Where(batch => batch.Indices.Count != 0).Select(batch => batch.Complete()).ToArray();

        Builder Batch(uint color)
        {
            if (!batches.TryGetValue(color, out var batch)) batches.Add(color, batch = new(color, origin));
            return batch;
        }
        double Pixel(Vector3d point)
        {
            double depth = Vector3d.Dot((origin - view.Position) + point, view.Forward);
            return 2 * view.Lens.HalfHeight * (view.Orthographic ? 1 : Math.Max(view.Lens.NearClip, depth)) /
                (view.Height * view.Region.Height) * dpi;
        }
        void Path(IReadOnlyList<Vector3d> points, uint color, double width, bool closed)
        {
            for (int i = 1; i < points.Count; i++) Line(points[i - 1], points[i], color, width);
            if (closed && points.Count > 2 && points[0] != points[^1]) Line(points[^1], points[0], color, width);
        }
        void Line(Vector3d a, Vector3d b, uint color, double width)
        {
            var direction = b - a;
            if (!SceneGizmo.Finite(direction) || direction.SqrMagnitude < 1e-24) return;
            var perpendicular = Vector3d.Cross(view.Forward, direction).Normalized;
            if (perpendicular.SqrMagnitude < 0.5) perpendicular = view.Right;
            double pixel = (Pixel(a) + Pixel(b)) * 0.5;
            Quad(Batch(Black), a, b, perpendicular * (pixel * (width + 1.6) * 0.5));
            Quad(Batch(color), a, b, perpendicular * (pixel * width * 0.5));
        }
        void Square(Vector3d center, uint color, double radius)
        {
            double pixel = Pixel(center);
            Billboard(Batch(Black), center, (radius + 0.5) * pixel);
            Billboard(Batch(color), center, Math.Max(0.5, radius - 0.5) * pixel);
        }
        void Billboard(Builder batch, Vector3d center, double radius)
        {
            var right = view.Right * radius; var up = view.Up * radius;
            batch.Quad(center - right - up, center + right - up, center + right + up, center - right + up);
        }
        void Arrow(Vector3d start, Vector3d tip, uint color)
        {
            var direction = (tip - start).Normalized;
            var side = Vector3d.Cross(view.Forward, direction).Normalized;
            if (side.SqrMagnitude < 0.5) side = view.Right;
            double pixel = Pixel(tip);
            Batch(Black).Triangle(tip + direction * pixel, tip - direction * (10 * pixel) + side * (5 * pixel), tip - direction * (10 * pixel) - side * (5 * pixel));
            Batch(color).Triangle(tip, tip - direction * (9 * pixel) + side * (4 * pixel), tip - direction * (9 * pixel) - side * (4 * pixel));
        }
    }

    private static void Quad(Builder batch, Vector3d a, Vector3d b, Vector3d side) => batch.Quad(a - side, b - side, b + side, a + side);
    private static uint AxisColor(SceneGizmoAxis axis) => axis switch { SceneGizmoAxis.X => X, SceneGizmoAxis.Y => Y, SceneGizmoAxis.Z => Z, _ => Neutral };
    private static bool SameHandle(SceneGizmoHandle a, SceneGizmoHandle? b) => b != null && a.Operation == b.Operation &&
        a.Axis == b.Axis && a.Shape == b.Shape && a.BoundsIndex == b.BoundsIndex;

    internal static bool Same(IReadOnlyList<SceneToolMesh> a, IReadOnlyList<SceneToolMesh> b) => a.Count == b.Count && a.Zip(b).All(pair =>
        pair.First.Color == pair.Second.Color && pair.First.Origin == pair.Second.Origin && pair.First.DepthTest == pair.Second.DepthTest &&
        pair.First.Vertices.AsSpan().SequenceEqual(pair.Second.Vertices) && pair.First.Indices.AsSpan().SequenceEqual(pair.Second.Indices));

    private sealed class Builder(uint color, Vector3d origin)
    {
        private readonly List<float> _vertices = [];
        internal List<uint> Indices { get; } = [];
        private uint Vertex(Vector3d point)
        {
            uint index = (uint)(_vertices.Count / Mesh.FloatsPerVertex);
            _vertices.AddRange([(float)point.X, (float)point.Y, (float)point.Z, 0, 0]);
            return index;
        }
        internal void Triangle(Vector3d a, Vector3d b, Vector3d c)
        {
            if (!SceneGizmo.Finite(a) || !SceneGizmo.Finite(b) || !SceneGizmo.Finite(c)) return;
            Indices.AddRange([Vertex(a), Vertex(b), Vertex(c)]);
        }
        internal void Quad(Vector3d a, Vector3d b, Vector3d c, Vector3d d)
        {
            if (!SceneGizmo.Finite(a) || !SceneGizmo.Finite(b) || !SceneGizmo.Finite(c) || !SceneGizmo.Finite(d)) return;
            uint first = Vertex(a); Vertex(b); Vertex(c); Vertex(d);
            Indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }
        internal SceneToolMesh Complete() => new(_vertices.ToArray(), Indices.ToArray(), color, origin);
    }
}
