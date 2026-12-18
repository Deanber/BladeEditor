using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

/// <summary>Adapts the shared Scene gesture to authored, instance-local static mesh geometry.</summary>
internal sealed class MeshSculptSceneTool(ProjectWorkspace workspace, Action<Exception> report) : ISceneSculptTool
{
    private EditableMeshSculpt? _geometry;
    private PrimitiveTopology _topology;

    public string Name => "Mesh Sculpt";
    public string Icon => "M4,19 L9,14 M7,17 L10,20 M9,14 L10,9 L18,3 L21,6 L15,14 Z M3,22 L21,22";
    public SceneSculptBrush Brush { get; set; } = new(SceneSculptMode.Raise, 0.75, 0.5, 1);

    public bool CanUse(GameObject selection) => !workspace.IsPlaying && workspace.Project != null && Target(selection) is { } target &&
        workspace.IsSculptMesh(target.Mesh) && !UsesSharedCopy(selection.Scene!, target.Filter, target.Mesh);

    internal static bool CanCreateCopy(MeshFilter filter) => filter.SharedMesh is { } mesh &&
        filter.gameObject.GetComponents<MeshRenderer>().Any(renderer =>
            FilterOf(renderer) == filter && EditableMeshSculpt.Supports(mesh, TopologyOf(renderer)));

    internal static void CreateCopy(ProjectWorkspace workspace, MeshFilter filter)
    {
        if (!CanCreateCopy(filter) || filter.SharedMesh is not { } source || filter.gameObject.IsDestroyed)
            throw new InvalidOperationException("Select a Mesh Filter used by a triangle mesh renderer.");
        filter.SharedMesh = workspace.CreateSculptMesh(source);
    }

    public bool TryPick(in SceneSculptContext context, out SceneSculptHit hit)
    {
        hit = default;
        if (Target(context.Selection) is not { } target ||
            !Pick(context.Editor, target.Renderer, Geometry(target.Mesh, TopologyOf(target.Renderer)), context.Ray, out var meshHit))
            return false;

        hit = new(meshHit.Position, meshHit.Normal, meshHit.Position);
        return true;
    }

    public ISceneSculptStroke? BeginStroke(in SceneSculptContext context, in SceneSculptHit hit, SceneSculptBrush brush)
    {
        try
        {
            if (!CanUse(context.Selection) || Target(context.Selection) is not { } target ||
                !ReferenceEquals(workspace.TryLoadSculptMesh(target.Mesh.AssetId), target.Mesh))
                return null;

            var geometry = Geometry(target.Mesh, TopologyOf(target.Renderer));
            geometry.BeginStroke();
            return new Stroke(this, context.Editor, target.Filter, target.Renderer, geometry, brush);
        }
        catch (Exception error) when (ProjectFiles.IsOperationError(error))
        {
            report(error);
            return null;
        }
    }

    public void DrawPreview(SceneGizmoLines lines, GameObject selection, in SceneSculptHit hit, SceneSculptBrush brush)
    {
        const int segments = 48;
        const uint color = 0xff67d5ff;
        var normal = hit.Normal.Normalized;
        var axis = Math.Abs(normal.Y) < 0.9 ? Vector3d.Up : Vector3d.Right;
        var right = Vector3d.Cross(axis, normal).Normalized * brush.Radius;
        var up = Vector3d.Cross(normal, right);
        var center = hit.Position + normal * (brush.Radius * 0.002);
        var previous = center + right;
        for (int index = 1; index <= segments; index++)
        {
            double angle = 2 * Math.PI * index / segments;
            var point = center + Math.Cos(angle) * right + Math.Sin(angle) * up;
            lines.AddLine(previous, point, color, 1.4, depthTest: false);
            previous = point;
        }
        lines.AddLine(center, center + normal * (brush.Radius * 0.22), color, 1.4, depthTest: false);
    }

    private EditableMeshSculpt Geometry(Mesh mesh, PrimitiveTopology topology)
    {
        if (_geometry is not { } geometry || !ReferenceEquals(geometry.Mesh, mesh) ||
            geometry.Revision != mesh.Revision || _topology != topology)
        {
            _geometry = new(mesh, topology);
            _topology = topology;
        }
        return _geometry;
    }

    private static bool Pick(EditorScene editor, MeshRenderer renderer, EditableMeshSculpt geometry, CameraRay ray,
        out MeshSculptHit hit)
    {
        hit = default;
        var camera = editor.SceneCamera;
        double cosine = Vector3d.Dot(ray.Direction, camera.transform!.Rotation.Forward);
        if (cosine <= 0 || !double.IsFinite(cosine) || renderer.transform is not { } transform)
            return false;
        double far = (camera.FarClip - camera.NearClip) / cosine;
        var cull = renderer.Material?.CullMode ?? CullMode.Back;
        return geometry.TryPick(ray, renderer.GetWorldMatrix(), cull, far, out hit, transform.Position) &&
            (renderer.Material?.DepthTest == false ||
                !ScenePicking.IsMeshOccluded(editor.Scene, ray, editor.VisibleLayers, renderer, hit.Distance));
    }

    private static CameraRay RayThrough(Camera camera, Vector3d point)
    {
        var transform = camera.transform!;
        var forward = transform.Rotation.Forward;
        var offset = point - transform.Position;
        if (camera.IsOrthographic)
            return new(point + forward * (camera.NearClip - Vector3d.Dot(offset, forward)), forward);

        var direction = offset.Normalized;
        double cosine = Vector3d.Dot(direction, forward);
        return cosine > 0 ? new(transform.Position + direction * (camera.NearClip / cosine), direction) : default;
    }

    private static (MeshRenderer Renderer, MeshFilter Filter, Mesh Mesh)? Target(GameObject owner)
    {
        foreach (var renderer in owner.GetComponents<MeshRenderer>())
            if (renderer.isActiveAndEnabled && renderer.Enabled && FilterOf(renderer) is { } filter &&
                renderer.Mesh is { } mesh && EditableMeshSculpt.Supports(mesh, TopologyOf(renderer)))
                return (renderer, filter, mesh);
        return null;
    }

    private static MeshFilter? FilterOf(MeshRenderer renderer) => renderer.Filter ?? renderer.GetComponent<MeshFilter>();
    private static PrimitiveTopology TopologyOf(MeshRenderer renderer) =>
        renderer.Material?.Topology ?? PrimitiveTopology.TriangleList;

    private static bool UsesSharedCopy(Scene scene, MeshFilter filter, Mesh mesh) =>
        scene.Objects.SelectMany(item => item.Components).OfType<MeshFilter>()
            .Any(other => other != filter && other.SharedMesh is { } bound &&
                bound.AssetId == mesh.AssetId && bound.AssetLocalId == mesh.AssetLocalId);

    private void Replay(Guid id, PrimitiveTopology topology, MeshSculptDelta delta, bool redo)
    {
        var mesh = workspace.TryLoadSculptMesh(id) ??
            throw new InvalidOperationException("The sculpt copy is no longer available.");
        var geometry = Geometry(mesh, topology);
        if (!geometry.ApplyDelta(delta, redo))
            throw new InvalidOperationException("The sculpt copy changed since this stroke was recorded.");

        try { workspace.SaveSculptMesh(mesh); }
        catch
        {
            geometry.ApplyDelta(delta, !redo);
            throw;
        }
    }

    private sealed class Stroke(MeshSculptSceneTool tool, EditorScene editor, MeshFilter filter,
        MeshRenderer renderer, EditableMeshSculpt geometry, SceneSculptBrush brush) : ISceneSculptStroke
    {
        private readonly PrimitiveTopology _strokeTopology = TopologyOf(renderer);
        private readonly Matrix4x4f _world = renderer.GetWorldMatrix();
        private readonly Vector3d _origin = renderer.transform!.Position;
        private bool _complete;

        public void Dab(in SceneSculptHit hit)
        {
            if (_complete) return;
            if (!IsLive()) { Cancel(); return; }

            // Interpolated gesture points can leave the surface at creases. Reproject
            // each dab through the unjittered Scene camera to the visible triangle.
            var ray = RayThrough(editor.SceneCamera, hit.Position);
            if (!Pick(editor, renderer, geometry, ray, out var sample)) return;
            var (mode, strength) = brush.Mode switch
            {
                SceneSculptMode.Smooth => (MeshSculptMode.Smooth, brush.Strength),
                SceneSculptMode.Flatten => (MeshSculptMode.Flatten, brush.Strength),
                SceneSculptMode.Lower => (MeshSculptMode.RaiseLower, -brush.Radius * 0.2 * brush.Strength),
                _ => (MeshSculptMode.RaiseLower, brush.Radius * 0.2 * brush.Strength)
            };
            if (geometry.Dab(sample, _world, mode, brush.Radius, strength, brush.Falloff))
                editor.InvalidateRender();
        }

        public void Commit()
        {
            if (_complete) return;
            if (!IsLive()) { Cancel(); return; }
            _complete = true;
            var delta = geometry.EndStroke();
            if (delta == null) return;
            try { tool.Save(geometry.Mesh, _strokeTopology, delta); }
            finally { editor.InvalidateRender(); }
        }

        public void Cancel()
        {
            if (_complete) return;
            _complete = true;
            if (geometry.Mesh.Revision == geometry.Revision && geometry.CancelStroke())
                editor.InvalidateRender();
        }

        private bool IsLive() => renderer.isActiveAndEnabled && renderer.Enabled &&
            renderer.gameObject.Scene == editor.Scene && renderer.gameObject == editor.Selection &&
            ReferenceEquals(filter.SharedMesh, geometry.Mesh) && geometry.Mesh.Revision == geometry.Revision &&
            TopologyOf(renderer) == _strokeTopology && renderer.transform?.Position == _origin &&
            renderer.GetWorldMatrix().Equals(_world);
    }

    private void Save(Mesh mesh, PrimitiveTopology topology, MeshSculptDelta delta)
    {
        try { workspace.SaveSculptMesh(mesh); }
        catch (Exception error) when (ProjectFiles.IsOperationError(error))
        {
            Geometry(mesh, topology).ApplyDelta(delta, redo: false);
            report(error);
            return;
        }
        Guid id = mesh.AssetId;
        workspace.RecordSceneAssetEdit(redo => Replay(id, topology, delta, redo));
    }
}
