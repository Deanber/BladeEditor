using System.Runtime.CompilerServices;
using BladeEngine;

namespace BladeEditor;

internal static class ScenePicking
{
    private static readonly ConditionalWeakTable<Mesh, MeshBounds> BoundsCache = new();

    internal static GameObject? FindObject(Scene scene, Camera camera, uint visibleLayers,
        int x, int y, int width, int height)
    {
        var ray = camera.ViewportPointToRay((x + 0.5) / width, 1 - (y + 0.5) / height, (double)width / height);
        double forward = Vector3d.Dot(ray.Direction, camera.transform!.Rotation.Forward);
        double closest = (camera.FarClip - camera.NearClip) / forward;
        return FindClosest(scene, ray, visibleLayers, except: null, terrainOwner: null, ref closest)?.gameObject;
    }

    // Sculpt uses the same triangle and culling rules as selection. Only
    // depth-writing surfaces can hide the selected brush surface.
    internal static bool IsMeshOccluded(Scene scene, CameraRay ray, uint visibleLayers, MeshRenderer renderer,
        double distance) => FindClosest(scene, ray, visibleLayers, renderer, terrainOwner: null, ref distance) != null;

    internal static bool IsTerrainOccluded(Scene scene, CameraRay ray, uint visibleLayers, GameObject terrainOwner,
        double distance) => FindClosest(scene, ray, visibleLayers, except: null, terrainOwner, ref distance) != null;

    private static MeshRenderer? FindClosest(Scene scene, CameraRay ray, uint visibleLayers, MeshRenderer? except,
        GameObject? terrainOwner, ref double closest)
    {
        MeshRenderer? selection = null;
        foreach (var renderable in scene.CollectRenderables())
        {
            if (renderable is not MeshRenderer { Mesh: { } mesh } renderer)
                continue;
            if (except != null && (renderer == except || renderer.Material?.DepthWrite == false))
                continue;
            if (terrainOwner != null && ((!renderer.IsAttached && renderer.gameObject == terrainOwner) ||
                renderer.Material?.DepthWrite == false))
                continue;

            int layer = renderer.gameObject.Layer;
            if ((visibleLayers & (1u << ((uint)layer < 32 ? layer : 0))) == 0)
                continue;

            var topology = renderer.Material?.Topology ?? PrimitiveTopology.TriangleList;
            if (topology is not (PrimitiveTopology.TriangleList or PrimitiveTopology.TriangleStrip))
                continue;
            if (!SceneRenderData.CanRegisterMesh(mesh))
                continue;

            var world = renderer.GetWorldMatrix();
            if (SceneRenderData.IsFinite(world) && FindMeshHit(mesh, world, renderer.transform!.Position, ray, topology,
                renderer.Material?.CullMode ?? CullMode.Back, ref closest))
                selection = renderer;
        }
        return selection;
    }

    private static bool FindMeshHit(Mesh mesh, Matrix4x4f world, Vector3d position, CameraRay ray, PrimitiveTopology topology,
        CullMode cull, ref double closest)
    {
        var transform = new RayRelativeTransform(world, position - ray.Origin);
        var bounds = BoundsCache.GetValue(mesh, static geometry => new MeshBounds(geometry));
        if (bounds.Revision != mesh.Revision)
        {
            BoundsCache.Remove(mesh);
            bounds = BoundsCache.GetValue(mesh, static geometry => new MeshBounds(geometry));
        }
        if (!bounds.Intersects(transform, ray.Direction, closest))
            return false;

        var vertices = mesh.Vertices.Span;
        var indices = mesh.Indices.Span;
        int count = indices.IsEmpty ? mesh.VertexCount : indices.Length;
        bool strip = topology == PrimitiveTopology.TriangleStrip;
        bool hit = false;
        for (int index = 0; index + 2 < count; index += strip ? 1 : 3)
        {
            int first = index;
            int second = index + 1;
            if (strip && (index & 1) != 0)
                (first, second) = (second, first);

            var a = transform.Transform(ReadVertex(vertices, VertexIndex(indices, first)));
            var b = transform.Transform(ReadVertex(vertices, VertexIndex(indices, second)));
            var c = transform.Transform(ReadVertex(vertices, VertexIndex(indices, index + 2)));
            if (TryTriangle(ray.Direction, a, b, c, cull, out double distance) && distance < closest)
            {
                closest = distance;
                hit = true;
            }
        }
        return hit;
    }

    private static int VertexIndex(ReadOnlySpan<uint> indices, int index) => indices.IsEmpty ? index : (int)indices[index];

    private static Vector3d ReadVertex(ReadOnlySpan<float> vertices, int index)
    {
        int offset = index * Mesh.FloatsPerVertex;
        return new(vertices[offset], vertices[offset + 1], vertices[offset + 2]);
    }

    private static bool TryTriangle(Vector3d direction, Vector3d a, Vector3d b, Vector3d c, CullMode cull,
        out double distance)
    {
        distance = 0;
        var edge1 = b - a;
        var edge2 = c - a;
        var perpendicular = Vector3d.Cross(direction, edge2);
        double determinant = Vector3d.Dot(edge1, perpendicular);
        if (determinant == 0 || (cull == CullMode.Back && determinant < 0) || (cull == CullMode.Front && determinant > 0))
            return false;

        double u = Vector3d.Dot(-a, perpendicular) / determinant;
        var cross = Vector3d.Cross(-a, edge1);
        double v = Vector3d.Dot(direction, cross) / determinant;
        const double tolerance = 1e-10;
        if (u < -tolerance || v < -tolerance || u + v > 1 + tolerance)
            return false;

        distance = Vector3d.Dot(edge2, cross) / determinant;
        return distance >= 0;
    }

    private readonly struct RayRelativeTransform(Matrix4x4f matrix, Vector3d offset)
    {
        private readonly Vector3d _x = new(matrix.M00, matrix.M10, matrix.M20);
        private readonly Vector3d _y = new(matrix.M01, matrix.M11, matrix.M21);
        private readonly Vector3d _z = new(matrix.M02, matrix.M12, matrix.M22);
        internal Vector3d Transform(Vector3d point) => offset + _x * point.X + _y * point.Y + _z * point.Z;

        internal Vector3d TransformExtents(Vector3d extent) => Abs(_x) * extent.X + Abs(_y) * extent.Y + Abs(_z) * extent.Z;

        private static Vector3d Abs(Vector3d value) => new(Math.Abs(value.X), Math.Abs(value.Y), Math.Abs(value.Z));
    }

    private sealed class MeshBounds
    {
        private readonly Vector3d _center;
        private readonly Vector3d _extent;
        internal uint Revision { get; }

        internal MeshBounds(Mesh mesh)
        {
            Revision = mesh.Revision;
            var vertices = mesh.Vertices.Span;
            var min = ReadVertex(vertices, 0);
            var max = min;
            for (int index = 1; index < mesh.VertexCount; index++)
            {
                var vertex = ReadVertex(vertices, index);
                min = new(Math.Min(min.X, vertex.X), Math.Min(min.Y, vertex.Y), Math.Min(min.Z, vertex.Z));
                max = new(Math.Max(max.X, vertex.X), Math.Max(max.Y, vertex.Y), Math.Max(max.Z, vertex.Z));
            }
            _center = (min + max) * 0.5;
            _extent = (max - min) * 0.5;
        }

        internal bool Intersects(RayRelativeTransform transform, Vector3d direction, double closest)
        {
            var center = transform.Transform(_center);
            var extent = transform.TransformExtents(_extent);
            double minimum = 0;
            return IntersectAxis(center.X, extent.X, direction.X, ref minimum, ref closest) &&
                IntersectAxis(center.Y, extent.Y, direction.Y, ref minimum, ref closest) &&
                IntersectAxis(center.Z, extent.Z, direction.Z, ref minimum, ref closest);
        }

        private static bool IntersectAxis(double center, double extent, double direction, ref double minimum, ref double maximum)
        {
            if (direction == 0)
                return Math.Abs(center) <= extent;

            double first = (center - extent) / direction;
            double second = (center + extent) / direction;
            minimum = Math.Max(minimum, Math.Min(first, second));
            maximum = Math.Min(maximum, Math.Max(first, second));
            return minimum <= maximum;
        }
    }
}
