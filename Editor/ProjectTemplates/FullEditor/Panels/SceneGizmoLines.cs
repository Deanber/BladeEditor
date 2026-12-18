using BladeEngine;

namespace BladeEditor;

/// <summary>Turns logical-pixel wire segments into native world-space triangle ribbons.</summary>
internal sealed class SceneGizmoLines
{
    internal const int MaximumLines = 16384;
    internal const int MaximumBatches = 256;
    private readonly record struct Key(uint Color, bool DepthTest);
    private readonly Dictionary<Key, Batch> _batches = new();
    private readonly List<Batch> _pool = [];
    private IReadOnlyList<SceneToolMesh> _geometry = Array.Empty<SceneToolMesh>();
    private SceneGizmo.View? _view;
    private double _dpi;
    private int _attempted;
    private bool _building;

    internal bool Truncated { get; private set; }
    internal int LineCount { get; private set; }

    /// <param name="view">A frozen camera whose dimensions are physical client pixels.</param>
    /// <param name="pixelsPerDip">Logical wire width is multiplied by this DPI scale exactly once.</param>
    internal void Begin(SceneGizmo.View? view, double pixelsPerDip = 1)
    {
        _view = Valid(view) && double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? view : null;
        _dpi = pixelsPerDip; _attempted = 0; LineCount = 0; Truncated = false; _building = true;
        _batches.Clear();
    }

    internal bool AddLine(Vector3d fromWorld, Vector3d toWorld, uint color, double widthPixels = 1, bool depthTest = true)
    {
        if (!_building || _view is not { } view) return false;
        if (++_attempted > MaximumLines) { Truncated = true; return false; }
        double width = widthPixels * _dpi;
        if (!SceneGizmo.Finite(fromWorld) || !SceneGizmo.Finite(toWorld) || !double.IsFinite(width) || width <= 0 || width > 4096 || (color >> 24) == 0)
            return false;
        // Subtract the double camera origin before any float conversion or projection.
        Vector3d CameraSpace(Vector3d world)
        {
            var offset = world - view.Position;
            return new(Vector3d.Dot(offset, view.Right), Vector3d.Dot(offset, view.Up), Vector3d.Dot(offset, view.Forward));
        }
        var a = CameraSpace(fromWorld); var b = CameraSpace(toWorld);
        if (!Bounded(a) || !Bounded(b)) return false;
        if (!ClipDepth(ref a, ref b, view.Lens.NearClip, lower: true) ||
            !ClipDepth(ref a, ref b, view.Lens.FarClip, lower: false)) return false;
        // Clipping in double and then storing a ribbon as float can put an
        // exactly-on-near-plane vertex back outside the GPU clip volume. Keep
        // a small float precision guard inside the visible side. Rescale XY
        // with depth so this does not move the projected endpoint or line width.
        double guardedNear = Math.Min(view.Lens.FarClip,
            view.Lens.NearClip + Math.Min((view.Lens.FarClip - view.Lens.NearClip) * 0.25,
                Math.Max(1, view.Lens.NearClip) * (32 * 1.1920928955078125e-7)));
        // At the far boundary, a few world-space ULPs are insufficient for a
        // perspective depth buffer: Z/W can still round to the clear value 1.
        // Invert the actual float projection at a representable NDC distance
        // below 1 so both GPU clipping and the normal Less depth test retain it.
        float range = view.Lens.FarClip - view.Lens.NearClip;
        const double depthTarget = 1 - 4 * 5.9604644775390625e-8;
        double guardedFar;
        if (view.Orthographic)
        {
            float depthScale = 1f / range, depthOffset = -view.Lens.NearClip / range;
            guardedFar = (depthTarget - depthOffset) / depthScale;
        }
        else
        {
            float depthScale = view.Lens.FarClip / range, depthOffset = -view.Lens.NearClip * depthScale;
            guardedFar = -depthOffset / (depthScale - depthTarget);
        }
        guardedFar = Math.Max(guardedNear, Math.Min(view.Lens.FarClip, guardedFar));
        KeepInsideDepth(ref a);
        KeepInsideDepth(ref b);
        void KeepInsideDepth(ref Vector3d point)
        {
            double depth = Math.Clamp(point.Z, guardedNear, guardedFar);
            if (point.Z == depth) return;
            double scale = view.Orthographic ? 1 : depth / point.Z;
            point = new(point.X * scale, point.Y * scale, depth);
        }
        double viewportWidth = view.Width * view.Region.Width, viewportHeight = view.Height * view.Region.Height;
        double left = view.Lens.CenterX - view.Lens.HalfWidth * (1 + width / viewportWidth);
        double right = view.Lens.CenterX + view.Lens.HalfWidth * (1 + width / viewportWidth);
        double bottom = view.Lens.CenterY - view.Lens.HalfHeight * (1 + width / viewportHeight);
        double top = view.Lens.CenterY + view.Lens.HalfHeight * (1 + width / viewportHeight);
        double Scale(Vector3d point) => view.Orthographic ? 1 : point.Z;
        if (!Clip(ref a, ref b, a.X - left * Scale(a), b.X - left * Scale(b)) ||
            !Clip(ref a, ref b, right * Scale(a) - a.X, right * Scale(b) - b.X) ||
            !Clip(ref a, ref b, a.Y - bottom * Scale(a), b.Y - bottom * Scale(b)) ||
            !Clip(ref a, ref b, top * Scale(a) - a.Y, top * Scale(b) - b.Y)) return false;

        double dx = (b.X / Scale(b) - a.X / Scale(a)) * viewportWidth / (2 * view.Lens.HalfWidth);
        double dy = -(b.Y / Scale(b) - a.Y / Scale(a)) * viewportHeight / (2 * view.Lens.HalfHeight);
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (!double.IsFinite(length) || length < 1e-6) return false;
        double nx = -dy / length * width * 0.5, ny = -dx / length * width * 0.5;
        Vector3d Offset(Vector3d point, double side)
        {
            double scale = Scale(point);
            return view.Right * (point.X + side * nx * 2 * view.Lens.HalfWidth * scale / viewportWidth) +
                view.Up * (point.Y + side * ny * 2 * view.Lens.HalfHeight * scale / viewportHeight) + view.Forward * point.Z;
        }
        var p0 = Offset(a, -1); var p1 = Offset(b, -1); var p2 = Offset(b, 1); var p3 = Offset(a, 1);
        if (!FloatFinite(p0) || !FloatFinite(p1) || !FloatFinite(p2) || !FloatFinite(p3)) return false;
        var key = new Key(color, depthTest);
        if (!_batches.TryGetValue(key, out var batch))
        {
            if (_batches.Count == MaximumBatches) { Truncated = true; return false; }
            if (_batches.Count == _pool.Count) _pool.Add(new Batch());
            batch = _pool[_batches.Count]; batch.Reset(color, depthTest, view.Position); _batches.Add(key, batch);
        }
        batch.Quad(p0, p1, p2, p3); ++LineCount; return true;
    }

    internal IReadOnlyList<SceneToolMesh> Complete()
    {
        if (!_building) return _geometry;
        _building = false;
        if (_batches.Count == 0) { _geometry = Array.Empty<SceneToolMesh>(); return _geometry; }
        bool unchanged = _geometry.Count == _batches.Count;
        SceneToolMesh[]? replacement = null;
        int index = 0;
        foreach (var batch in _batches.Values)
        {
            var previous = index < _geometry.Count ? _geometry[index] : null;
            bool same = batch.Same(previous);
            unchanged &= same;
            if (!same || replacement != null)
            {
                if (replacement == null)
                {
                    replacement = new SceneToolMesh[_batches.Count];
                    for (int before = 0; before < index; ++before) replacement[before] = _geometry[before];
                }
                replacement[index] = same ? previous! : batch.Complete();
            }
            ++index;
        }
        if (!unchanged) _geometry = replacement ?? _geometry.Take(_batches.Count).ToArray();
        return _geometry;
    }

    internal void Clear()
    {
        _view = null; _building = false; _attempted = 0; LineCount = 0; Truncated = false;
        _batches.Clear(); _pool.Clear(); _geometry = Array.Empty<SceneToolMesh>();
    }

    private static bool Valid(SceneGizmo.View? view) => view != null && SceneGizmo.Finite(view.Position) &&
        SceneGizmo.Finite(view.Right) && SceneGizmo.Finite(view.Up) && SceneGizmo.Finite(view.Forward) &&
        double.IsFinite(view.Width + view.Height) && view.Width >= 1 && view.Height >= 1 && view.Region.IsValid &&
        float.IsFinite(view.Lens.NearClip + view.Lens.FarClip + view.Lens.HalfWidth + view.Lens.HalfHeight + view.Lens.CenterX + view.Lens.CenterY) &&
        view.Lens.NearClip > 0 && view.Lens.FarClip > view.Lens.NearClip && view.Lens.HalfWidth > 0 && view.Lens.HalfHeight > 0;
    private static bool Bounded(Vector3d point) => SceneGizmo.Finite(point) &&
        Math.Abs(point.X) < 1e150 && Math.Abs(point.Y) < 1e150 && Math.Abs(point.Z) < 1e150;
    private static bool FloatFinite(Vector3d point) => float.IsFinite((float)point.X) && float.IsFinite((float)point.Y) && float.IsFinite((float)point.Z);
    private static Vector3d Lerp(Vector3d a, Vector3d b, double t) => a * (1 - t) + b * t;
    private static bool ClipDepth(ref Vector3d a, ref Vector3d b, double plane, bool lower)
    {
        double da = lower ? a.Z - plane : plane - a.Z, db = lower ? b.Z - plane : plane - b.Z;
        // A point constructed on the plane can drift a few double ULPs when
        // transformed to world space and back. Do not reject the whole edge
        // before the float-safe near guard below has a chance to retain it.
        double tolerance = Math.Max(1, Math.Abs(plane)) * (64 * 2.220446049250313e-16);
        if (da < 0 && da >= -tolerance) { a = new(a.X, a.Y, plane); da = 0; }
        if (db < 0 && db >= -tolerance) { b = new(b.X, b.Y, plane); db = 0; }
        bool clipA = da < 0, clipB = db < 0;
        if (!Clip(ref a, ref b, da, db)) return false;
        if (clipA) a = new(a.X, a.Y, plane);
        if (clipB) b = new(b.X, b.Y, plane);
        return true;
    }
    private static bool Clip(ref Vector3d a, ref Vector3d b, double da, double db)
    {
        if (!double.IsFinite(da) || !double.IsFinite(db) || da < 0 && db < 0) return false;
        if (da >= 0 && db >= 0) return true;
        double scale = Math.Max(Math.Abs(da), Math.Abs(db));
        double t = (da / scale) / (da / scale - db / scale);
        var point = Lerp(a, b, t);
        if (da < 0) a = point; else b = point;
        return Bounded(point);
    }

    private sealed class Batch
    {
        private readonly List<float> _vertices = [];
        private readonly List<uint> _indices = [];
        private uint _color;
        private bool _depthTest;
        private Vector3d _origin;
        internal void Reset(uint color, bool depthTest, Vector3d origin)
        { _color = color; _depthTest = depthTest; _origin = origin; _vertices.Clear(); _indices.Clear(); }
        internal void Quad(Vector3d a, Vector3d b, Vector3d c, Vector3d d)
        {
            uint first = (uint)(_vertices.Count / Mesh.FloatsPerVertex);
            Vertex(a); Vertex(b); Vertex(c); Vertex(d);
            _indices.Add(first); _indices.Add(first + 1); _indices.Add(first + 2);
            _indices.Add(first); _indices.Add(first + 2); _indices.Add(first + 3);
        }
        private void Vertex(Vector3d point)
        {
            _vertices.Add((float)point.X); _vertices.Add((float)point.Y); _vertices.Add((float)point.Z);
            _vertices.Add(0); _vertices.Add(0);
        }
        internal bool Same(SceneToolMesh? mesh) => mesh != null && mesh.Color == _color && mesh.DepthTest == _depthTest && mesh.Origin == _origin &&
            mesh.Vertices.AsSpan().SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_vertices)) &&
            mesh.Indices.AsSpan().SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_indices));
        internal SceneToolMesh Complete() => new(_vertices.ToArray(), _indices.ToArray(), _color, _origin, _depthTest);
    }
}
