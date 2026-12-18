using BladeEngine;

namespace BladeEditor;

internal sealed partial class EditableMeshSculpt
{
    private struct PickingNode
    {
        internal LocalBounds Bounds;
        internal int Parent, Left, Right, Start, Count;
    }

    private PickingNode[] _nodes = [];
    private int[] _triangleOrder = [], _triangleLeaves = [];
    private LocalBounds _unusedVertices;

    internal bool TryPick(CameraRay ray, Matrix4x4f world, CullMode cull, double maxDistance, out MeshSculptHit hit,
        Vector3d? worldOrigin = null)
    {
        hit = default;
        var direction = Unit(ray.Direction);
        if (Mesh.Revision != _revision || direction == Vector3d.Zero || !Finite(ray.Origin) || !(maxDistance > 0) ||
            !SculptTransform.TryCreate(world, worldOrigin, out var transform)) return false;

        var localOrigin = transform.ToLocalVector(ray.Origin - transform.Origin);
        var localDirection = transform.ToLocalVector(direction);
        double closest = maxDistance, side = 0;
        int picked = -1;
        var position = Vector3d.Zero;
        Visit(0);
        if (picked == -1) return false;

        var normal = Unit(transform.ToWorldNormal(_triangles[picked].Normal)) * (transform.Orientation * side);
        hit = new(this, _revision, picked, closest, ray.Origin + direction * closest, normal, position, side);
        return true;

        void Visit(int index)
        {
            ref readonly var node = ref _nodes[index];
            if (!node.Bounds.Intersects(localOrigin, localDirection, closest)) return;
            if (node.Count == 0)
            {
                Visit(node.Left);
                Visit(node.Right);
                return;
            }

            for (int element = node.Start; element < node.Start + node.Count; element++)
            {
                int face = _triangleOrder[element];
                var triangle = _triangles[face];
                var a = _positions[triangle.A];
                var edge1 = _positions[triangle.B] - a;
                var edge2 = _positions[triangle.C] - a;
                var perpendicular = Vector3d.Cross(localDirection, edge2);
                double determinant = Vector3d.Dot(edge1, perpendicular);
                double worldWinding = determinant * transform.Orientation;
                if (determinant == 0 || cull == CullMode.Back && worldWinding < 0 || cull == CullMode.Front && worldWinding > 0)
                    continue;

                var offset = localOrigin - a;
                double u = Vector3d.Dot(offset, perpendicular) / determinant;
                var cross = Vector3d.Cross(offset, edge1);
                double v = Vector3d.Dot(localDirection, cross) / determinant;
                const double tolerance = 1e-10;
                if (u < -tolerance || v < -tolerance || u + v > 1 + tolerance) continue;

                double distance = Vector3d.Dot(edge2, cross) / determinant;
                if (!double.IsFinite(distance) || distance < 0 || distance > closest || distance == closest && picked >= 0 && face >= picked)
                    continue;
                closest = distance;
                picked = face;
                position = a + edge1 * u + edge2 * v;
                side = Math.Sign(worldWinding);
            }
        }
    }

    private void InitializePicking()
    {
        _triangleOrder = Enumerable.Range(0, _triangles.Length).ToArray();
        _triangleLeaves = new int[_triangles.Length];
        _unusedVertices = LocalBounds.Empty;
        for (int vertex = 0; vertex < _positions.Length; vertex++)
            if (_vertexFaces[vertex].Length == 0) _unusedVertices = _unusedVertices.Include(_positions[vertex]);

        var centers = Enumerable.Range(0, _triangles.Length).Select(face => TriangleBounds(face).Center).ToArray();
        var comparers = new[]
        {
            Comparer<int>.Create((a, b) => centers[a].X.CompareTo(centers[b].X)),
            Comparer<int>.Create((a, b) => centers[a].Y.CompareTo(centers[b].Y)),
            Comparer<int>.Create((a, b) => centers[a].Z.CompareTo(centers[b].Z))
        };
        var nodes = new List<PickingNode>();
        Build(0, _triangles.Length, -1);
        _nodes = nodes.ToArray();

        int Build(int start, int count, int parent)
        {
            int id = nodes.Count;
            nodes.Add(default);
            var node = new PickingNode { Parent = parent, Bounds = LocalBounds.Empty };
            if (count <= 8)
            {
                node.Start = start;
                node.Count = count;
                for (int element = start; element < start + count; element++)
                {
                    int face = _triangleOrder[element];
                    node.Bounds = node.Bounds.Merge(TriangleBounds(face));
                    _triangleLeaves[face] = id;
                }
            }
            else
            {
                var centroidBounds = LocalBounds.Empty;
                for (int element = start; element < start + count; element++)
                    centroidBounds = centroidBounds.Include(centers[_triangleOrder[element]]);
                var size = centroidBounds.Max - centroidBounds.Min;
                int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
                Array.Sort(_triangleOrder, start, count, comparers[axis]);
                int leftCount = count / 2;
                node.Left = Build(start, leftCount, id);
                node.Right = Build(start + leftCount, count - leftCount, id);
                node.Bounds = nodes[node.Left].Bounds.Merge(nodes[node.Right].Bounds);
            }
            nodes[id] = node;
            return id;
        }
    }

    private void RefitPicking(IEnumerable<int> faces)
    {
        var dirty = new HashSet<int>();
        foreach (int face in faces)
            for (int node = _triangleLeaves[face]; node >= 0 && dirty.Add(node); node = _nodes[node].Parent) { }

        // Children follow parents in the hierarchy's array. Update bottom-up.
        foreach (int index in dirty.OrderDescending())
        {
            ref var node = ref _nodes[index];
            if (node.Count == 0)
            {
                node.Bounds = _nodes[node.Left].Bounds.Merge(_nodes[node.Right].Bounds);
                continue;
            }
            var bounds = LocalBounds.Empty;
            for (int element = node.Start; element < node.Start + node.Count; element++)
                bounds = bounds.Merge(TriangleBounds(_triangleOrder[element]));
            node.Bounds = bounds;
        }
    }

    private LocalBounds TriangleBounds(int face)
    {
        var triangle = _triangles[face];
        return LocalBounds.Empty.Include(_positions[triangle.A]).Include(_positions[triangle.B]).Include(_positions[triangle.C]);
    }

    private readonly record struct LocalBounds(Vector3d Min, Vector3d Max)
    {
        internal static readonly LocalBounds Empty = new(new(double.PositiveInfinity), new(double.NegativeInfinity));
        internal Vector3d Center => (Min + Max) * 0.5;

        internal LocalBounds Merge(LocalBounds other) => new(
            new(Math.Min(Min.X, other.Min.X), Math.Min(Min.Y, other.Min.Y), Math.Min(Min.Z, other.Min.Z)),
            new(Math.Max(Max.X, other.Max.X), Math.Max(Max.Y, other.Max.Y), Math.Max(Max.Z, other.Max.Z)));

        internal LocalBounds Include(Vector3d point) => Merge(new(point, point));

        internal bool Intersects(Vector3d origin, Vector3d direction, double maximum)
        {
            double minimum = 0;
            return Axis(Min.X, Max.X, origin.X, direction.X) && Axis(Min.Y, Max.Y, origin.Y, direction.Y) &&
                Axis(Min.Z, Max.Z, origin.Z, direction.Z);

            bool Axis(double low, double high, double from, double slope)
            {
                if (slope == 0) return from >= low && from <= high;
                double first = (low - from) / slope, second = (high - from) / slope;
                minimum = Math.Max(minimum, Math.Min(first, second));
                maximum = Math.Min(maximum, Math.Max(first, second));
                return minimum <= maximum;
            }
        }
    }

    private readonly record struct SculptTransform(Vector3d X, Vector3d Y, Vector3d Z, Vector3d Origin,
        Vector3d InverseX, Vector3d InverseY, Vector3d InverseZ, double Orientation)
    {
        internal static bool TryCreate(Matrix4x4f world, Vector3d? worldOrigin, out SculptTransform transform)
        {
            transform = default;
            var x = new Vector3d(world.M00, world.M10, world.M20);
            var y = new Vector3d(world.M01, world.M11, world.M21);
            var z = new Vector3d(world.M02, world.M12, world.M22);
            var origin = worldOrigin ?? new(world.M03, world.M13, world.M23);
            var inverseX = Vector3d.Cross(y, z);
            var inverseY = Vector3d.Cross(z, x);
            var inverseZ = Vector3d.Cross(x, y);
            double determinant = Vector3d.Dot(x, inverseX);
            if (determinant == 0 || !double.IsFinite(determinant) || !Finite(origin)) return false;

            transform = new(x, y, z, origin, inverseX / determinant, inverseY / determinant, inverseZ / determinant,
                Math.Sign(determinant));
            return Finite(transform.InverseX) && Finite(transform.InverseY) && Finite(transform.InverseZ);
        }

        internal Vector3d ToWorldVector(Vector3d vector) => X * vector.X + Y * vector.Y + Z * vector.Z;

        internal Vector3d ToLocalVector(Vector3d vector) => new(Vector3d.Dot(InverseX, vector),
            Vector3d.Dot(InverseY, vector), Vector3d.Dot(InverseZ, vector));

        internal Vector3d ToWorldNormal(Vector3d normal) => InverseX * normal.X + InverseY * normal.Y + InverseZ * normal.Z;
    }
}
