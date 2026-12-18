using System.Numerics;
using BladeEngine;

namespace BladeEditor;

/// <summary>Native Scene-only component billboards and physical-client-pixel picking.</summary>
internal sealed class SceneComponentIcons
{
    private sealed record Shape(Vector2[] Vertices, uint[] Indices, uint Color, double Size);
    private readonly record struct Bounds(double Left, double Top, double Right, double Bottom)
    {
        internal bool Contains(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
    }
    private readonly record struct Marker(GameObject Owner, Component Component, string LayerId, Shape Shape,
        Vector3d Origin, Vector3d Right, Vector3d Up, double HalfWidth, double HalfHeight,
        double HorizontalOffset, double Depth, Bounds HitBounds, int Order);

    private readonly List<SceneToolMesh> _geometry = [];
    private readonly List<Marker> _markers = [];
    private readonly List<Marker> _next = [];
    private readonly List<(EditorLayer Layer, Component Component)> _matches = [];
    private readonly Dictionary<EditorGizmoIcon, Shape> _customShapes = [];
    private IReadOnlyList<EditorLayer>? _registrations;
    private EditorScene? _editor;
    private IEditorLayerService? _layers;

    internal IReadOnlyList<SceneToolMesh> Geometry => _geometry;

    internal void Clear()
    {
        _geometry.Clear(); _markers.Clear(); _next.Clear(); _matches.Clear(); _customShapes.Clear();
        _registrations = null; _editor = null; _layers = null;
    }

    internal void Update(EditorScene editor, IEditorLayerService? layers, int width, int height, double pixelsPerDip)
    {
        if (layers == null || !double.IsFinite(pixelsPerDip) || pixelsPerDip <= 0 ||
            !SceneGizmo.View.TryCreate(editor.SceneCamera, width, height, out var view))
        { Clear(); return; }

        var registrations = layers.GetLayers();
        if (!ReferenceEquals(_registrations, registrations))
        {
            _customShapes.Clear();
            _registrations = registrations;
        }
        _editor = editor; _layers = layers; _next.Clear();
        double left = view.Region.X * width, right = (view.Region.X + view.Region.Width) * width;
        double top = height * (1 - view.Region.Y - view.Region.Height), bottom = height * (1 - view.Region.Y);
        double iconDistance = editor.SceneCameraData.Settings.IconDistance;
        foreach (var owner in editor.Scene.Objects)
        {
            if (!Visible(owner, editor) || owner.Transform is not { } transform) continue;
            var origin = transform.Position;
            var offset = origin - view.Position;
            if (iconDistance > 0 && owner != editor.Selection && Vector3d.Dot(offset, offset) > iconDistance * iconDistance)
                continue;
            if (!view.ProjectOffset(offset, out var point)) continue;
            double depth = Vector3d.Dot(offset, view.Forward);
            double scale = view.Orthographic ? 1 : depth;
            double pixelWidth = 2 * view.Lens.HalfWidth * scale / (width * view.Region.Width);
            double pixelHeight = 2 * view.Lens.HalfHeight * scale / (height * view.Region.Height);
            if (!double.IsFinite(pixelWidth + pixelHeight) || pixelWidth <= 0 || pixelHeight <= 0) continue;
            _matches.Clear();
            foreach (var layer in registrations)
            {
                if (!layer.IsVisible || !layer.HasIcon || layer.ComponentType is not { } componentType) continue;
                foreach (var component in owner.Components)
                    if (component.isActiveAndEnabled && componentType.IsInstanceOfType(component))
                    { _matches.Add((layer, component)); break; }
            }
            double totalWidth = 0;
            foreach (var match in _matches) totalWidth += GetShape(match.Layer, match.Component).Size * pixelsPerDip;
            totalWidth += Math.Max(0, _matches.Count - 1) * 3 * pixelsPerDip;
            double cursor = -totalWidth * 0.5;
            foreach (var (layer, component) in _matches)
            {
                var shape = GetShape(layer, component);
                double size = shape.Size * pixelsPerDip, radius = size * 0.5, horizontalOffset = cursor + radius;
                cursor += size + 3 * pixelsPerDip;
                double x = point.X + horizontalOffset;
                var bounds = new Bounds(Math.Max(left, x - radius), Math.Max(top, point.Y - radius),
                    Math.Min(right, x + radius), Math.Min(bottom, point.Y + radius));
                if (bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom) continue;
                _next.Add(new(owner, component, layer.Id, shape, origin, view.Right, view.Up,
                    radius * pixelWidth, radius * pixelHeight, horizontalOffset * pixelWidth,
                    depth, bounds, _next.Count));
            }
        }
        _matches.Clear();
        // Native renders later markers last; picking uses the same nearest-first order.
        _next.Sort(static (a, b) => { int depth = b.Depth.CompareTo(a.Depth); return depth != 0 ? depth : a.Order.CompareTo(b.Order); });
        if (_markers.Count == _next.Count && _markers.SequenceEqual(_next)) { _next.Clear(); return; }
        _markers.Clear(); _markers.AddRange(_next); _next.Clear(); _geometry.Clear();
        foreach (var marker in _markers)
        {
            var shape = marker.Shape;
            var vertices = new float[shape.Vertices.Length * Mesh.FloatsPerVertex];
            for (int i = 0; i < shape.Vertices.Length; ++i)
            {
                var point = shape.Vertices[i];
                var worldOffset = marker.Right * (marker.HorizontalOffset + point.X * marker.HalfWidth) +
                    marker.Up * (point.Y * marker.HalfHeight);
                int index = i * Mesh.FloatsPerVertex;
                vertices[index] = (float)worldOffset.X; vertices[index + 1] = (float)worldOffset.Y; vertices[index + 2] = (float)worldOffset.Z;
            }
            _geometry.Add(new(vertices, shape.Indices, shape.Color, marker.Origin));
        }
    }

    internal GameObject? Pick(double clientX, double clientY)
    {
        if (!double.IsFinite(clientX) || !double.IsFinite(clientY) || _editor == null || _layers == null) return null;
        var registrations = _layers.GetLayers();
        for (int i = _markers.Count - 1; i >= 0; --i)
        {
            var marker = _markers[i];
            if (!marker.HitBounds.Contains(clientX, clientY) || !Visible(marker.Owner, _editor) ||
                !ReferenceEquals(marker.Owner.Scene, _editor.Scene) || !marker.Component.isActiveAndEnabled) continue;
            foreach (var layer in registrations)
                if (layer.Id == marker.LayerId && layer.IsVisible && layer.ComponentType?.IsInstanceOfType(marker.Component) == true)
                    return marker.Owner;
        }
        return null;
    }

    private static bool Visible(GameObject owner, EditorScene editor) => !owner.IsDestroyed && owner.ActiveInHierarchy &&
        (editor.VisibleLayers & (1u << Math.Clamp(owner.Layer, 0, 31))) != 0;

    private Shape GetShape(EditorLayer layer, Component component)
    {
        if (layer.Icon is not { } icon) return component is Camera ? CameraShape : component is Light ? LightShape : ComponentShape;
        if (!_customShapes.TryGetValue(icon, out var shape))
            _customShapes.Add(icon, shape = new(icon.Vertices, icon.Indices, icon.Color, icon.SizePixels));
        return shape;
    }

    private static readonly Shape CameraShape = CameraIcon();
    private static readonly Shape LightShape = LightIcon();
    private static readonly Shape ComponentShape = new([new(0, 0.9f), new(0.9f, 0), new(0, -0.9f), new(-0.9f, 0)],
        [0, 1, 2, 0, 2, 3], 0xffe9d4b8, 24);

    private static Shape CameraIcon()
    {
        var shape = new IconBuilder();
        shape.Line(new(-0.85f, -0.55f), new(0.35f, -0.55f));
        shape.Line(new(0.35f, -0.55f), new(0.35f, 0.55f));
        shape.Line(new(0.35f, 0.55f), new(-0.85f, 0.55f));
        shape.Line(new(-0.85f, 0.55f), new(-0.85f, -0.55f));
        shape.Line(new(0.35f, -0.2f), new(0.9f, -0.55f));
        shape.Line(new(0.9f, -0.55f), new(0.9f, 0.55f));
        shape.Line(new(0.9f, 0.55f), new(0.35f, 0.2f));
        return shape.Complete(0xffe9d4b8);
    }

    private static Shape LightIcon()
    {
        var shape = new IconBuilder();
        for (int i = 0; i < 16; ++i)
        {
            double angle = i * Math.PI / 8, next = (i + 1) * Math.PI / 8;
            shape.Line(new((float)(Math.Cos(angle) * 0.4), (float)(Math.Sin(angle) * 0.4)),
                new((float)(Math.Cos(next) * 0.4), (float)(Math.Sin(next) * 0.4)), 0.085f);
        }
        for (int i = 0; i < 8; ++i)
        {
            double angle = i * Math.PI / 4;
            var ray = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
            shape.Line(ray * 0.64f, ray * 0.9f, 0.1f);
        }
        return shape.Complete(0xff63d4ff);
    }

    private sealed class IconBuilder
    {
        private readonly List<Vector2> _vertices = [];
        private readonly List<uint> _indices = [];
        internal void Line(Vector2 a, Vector2 b, float thickness = 0.1f)
        {
            var direction = Vector2.Normalize(b - a);
            var side = new Vector2(-direction.Y, direction.X) * (thickness * 0.5f);
            uint start = (uint)_vertices.Count;
            _vertices.AddRange([a - side, b - side, b + side, a + side]);
            _indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
        }
        internal Shape Complete(uint color) => new(_vertices.ToArray(), _indices.ToArray(), color, 24);
    }
}
