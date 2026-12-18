using BladeEngine;

namespace BladeEditor;

internal sealed partial class EditableMeshSculpt
{
    private struct Triangle(int a, int b, int c)
    {
        internal readonly int A = a, B = b, C = c;
        internal Vector3d Normal, Tangent, Bitangent;
    }

    private readonly record struct HalfEdge(int From, int To, int Face);

    private struct PositionEdge
    {
        internal int Count;
        internal HalfEdge First, Second;
    }

    private (int[] PositionGroup, int[][] Positions, int[] NormalGroup, int[][] Normals) FindVertexGroups()
    {
        // Pair only unambiguous, oppositely wound edges. Coincidence at an isolated vertex is not a weld.
        var positionIds = new int[_positions.Length];
        var positions = new Dictionary<Vector3d, int>();
        for (int vertex = 0; vertex < _positions.Length; vertex++)
        {
            var position = _positions[vertex];
            if (!positions.TryGetValue(position, out int id)) positions.Add(position, id = positions.Count);
            positionIds[vertex] = id;
        }

        var edges = new Dictionary<(int, int), PositionEdge>();
        for (int face = 0; face < _triangles.Length; face++)
        {
            var triangle = _triangles[face];
            if (triangle.Normal == Vector3d.Zero) continue;
            Add(triangle.A, triangle.B, face);
            Add(triangle.B, triangle.C, face);
            Add(triangle.C, triangle.A, face);
        }

        var welds = new VertexGroups(_positions.Length);
        var normalWelds = new VertexGroups(_positions.Length);
        var authoredNormals = Mesh.Normals.Span;
        foreach (var edge in edges.Values)
        {
            if (edge.Count != 2) continue;
            var first = edge.First;
            var second = edge.Second;
            if (positionIds[first.From] != positionIds[second.To]) continue;
            welds.Union(first.From, second.To);
            welds.Union(first.To, second.From);

            // With no authored directions the original dihedral distinguishes hard edges from UV splits.
            bool smooth = Vector3d.Dot(Unit(_triangles[first.Face].Normal), Unit(_triangles[second.Face].Normal)) >= 0.5;
            if (CanSmooth(first.From, second.To, smooth, authoredNormals)) normalWelds.Union(first.From, second.To);
            if (CanSmooth(first.To, second.From, smooth, authoredNormals)) normalWelds.Union(first.To, second.From);
        }

        var (positionGroup, positionMembers) = welds.Collect();
        var (normalGroup, normalMembers) = normalWelds.Collect();
        return (positionGroup, positionMembers, normalGroup, normalMembers);

        void Add(int from, int to, int face)
        {
            int a = positionIds[from], b = positionIds[to];
            if (a == b) return;
            var key = EdgeKey(a, b);
            edges.TryGetValue(key, out var edge);
            var halfEdge = new HalfEdge(from, to, face);
            if (edge.Count == 0) edge.First = halfEdge;
            if (edge.Count == 1) edge.Second = halfEdge;
            edge.Count++;
            edges[key] = edge;
        }
    }

    private static bool CanSmooth(int a, int b, bool geometricSmooth, ReadOnlySpan<Vector3f> authored)
    {
        if (authored.IsEmpty) return geometricSmooth;
        var left = authored[a];
        var right = authored[b];
        if (left == Vector3f.Zero || right == Vector3f.Zero) return geometricSmooth;
        return Vector3d.Dot(Unit(new(left.X, left.Y, left.Z)), Unit(new(right.X, right.Y, right.Z))) >= 0.999;
    }

    private (int[][] Faces, int[][] Neighbors, int[][] SmoothingNeighbors) BuildAdjacency()
    {
        var edgeCounts = new Dictionary<(int, int), int>();
        var groupFaces = new List<int>?[_groupVertices.Length];
        // Edges incident to a degenerate strip connector do not connect its neighboring surfaces.
        for (int face = 0; face < _triangles.Length; face++)
        {
            var triangle = _triangles[face];
            if (triangle.Normal == Vector3d.Zero) continue;
            int a = _positionGroup[triangle.A], b = _positionGroup[triangle.B], c = _positionGroup[triangle.C];
            (groupFaces[a] ??= []).Add(face);
            (groupFaces[b] ??= []).Add(face);
            (groupFaces[c] ??= []).Add(face);
            AddEdge(a, b);
            AddEdge(b, c);
            AddEdge(c, a);
        }

        var neighbors = new List<int>?[_groupVertices.Length];
        var boundary = new List<int>?[_groupVertices.Length];
        var nonManifold = new bool[_groupVertices.Length];
        foreach (var ((a, b), count) in edgeCounts)
        {
            (neighbors[a] ??= []).Add(b);
            (neighbors[b] ??= []).Add(a);
            if (count == 1)
            {
                (boundary[a] ??= []).Add(b);
                (boundary[b] ??= []).Add(a);
            }
            if (count > 2) nonManifold[a] = nonManifold[b] = true;
        }

        var adjacent = new int[_groupVertices.Length][];
        var smooth = new int[_groupVertices.Length][];
        for (int group = 0; group < adjacent.Length; group++)
        {
            adjacent[group] = neighbors[group]?.ToArray() ?? [];
            // A regular open boundary smooths along its contour. Ambiguous junctions stay fixed under smoothing.
            smooth[group] = nonManifold[group] ? [] : boundary[group] switch
            {
                null => adjacent[group],
                { Count: 2 } edge => edge.ToArray(),
                _ => []
            };
        }
        return (groupFaces.Select(faces => faces?.ToArray() ?? []).ToArray(), adjacent, smooth);

        void AddEdge(int a, int b)
        {
            if (a == b) return;
            var key = EdgeKey(a, b);
            edgeCounts.TryGetValue(key, out int count);
            edgeCounts[key] = count + 1;
        }
    }

    private void UpdateFace(int face)
    {
        ref var triangle = ref _triangles[face];
        var edge1 = _positions[triangle.B] - _positions[triangle.A];
        var edge2 = _positions[triangle.C] - _positions[triangle.A];
        triangle.Normal = Vector3d.Cross(edge1, edge2);
        triangle.Tangent = triangle.Bitangent = Vector3d.Zero;
        int a = triangle.A * Mesh.FloatsPerVertex, b = triangle.B * Mesh.FloatsPerVertex, c = triangle.C * Mesh.FloatsPerVertex;
        double u1 = (double)_vertices[b + 3] - _vertices[a + 3], v1 = (double)_vertices[b + 4] - _vertices[a + 4];
        double u2 = (double)_vertices[c + 3] - _vertices[a + 3], v2 = (double)_vertices[c + 4] - _vertices[a + 4];
        double determinant = u1 * v2 - u2 * v1;
        if (determinant == 0 || triangle.Normal == Vector3d.Zero) return;

        double areaWeight = triangle.Normal.Magnitude / determinant;
        triangle.Tangent = (edge1 * v2 - edge2 * v1) * areaWeight;
        triangle.Bitangent = (edge2 * u1 - edge1 * u2) * areaWeight;
    }

    private void UpdateVertexFrames(int group, bool updateRenderFrames = false)
    {
        var members = _normalVertices[group];
        var sum = Vector3d.Zero;
        foreach (int vertex in members)
            foreach (int face in _vertexFaces[vertex]) sum += _triangles[face].Normal;
        var normal = Unit(sum);
        if (normal == Vector3d.Zero) normal = Vector3d.Up;

        foreach (int vertex in members)
        {
            var tangent = Vector3d.Zero;
            var bitangent = Vector3d.Zero;
            foreach (int face in _vertexFaces[vertex])
            {
                tangent += _triangles[face].Tangent;
                bitangent += _triangles[face].Bitangent;
            }
            tangent = Unit(tangent - normal * Vector3d.Dot(normal, tangent));
            if (tangent == Vector3d.Zero)
                tangent = Unit(Vector3d.Cross(Math.Abs(normal.Z) < 0.9 ? Vector3d.Forward : Vector3d.Up, normal));
            double sign = Vector3d.Dot(Vector3d.Cross(normal, tangent), bitangent) < 0 ? -1 : 1;
            var frame = new MeshSculptVertexFrame(normal, tangent, sign);
            if (updateRenderFrames)
            {
                _stroke?.Frames.TryAdd(vertex, RenderFrame(vertex));
                var previous = _vertexFrames[vertex];
                _renderNormals[vertex] = _authoredStreams.Normals
                    ? RotateDirection(_renderNormals[vertex], previous, frame) : normal.ToFloat();
                if (_authoredStreams.Tangents)
                {
                    var original = _renderTangents[vertex];
                    var direction = RotateDirection(new(original.X, original.Y, original.Z), previous, frame);
                    _renderTangents[vertex] = new(direction.X, direction.Y, direction.Z, original.W);
                }
                else _renderTangents[vertex] = GeneratedTangent(frame);
            }
            _vertexFrames[vertex] = frame;
        }
    }

    private static Vector3f RotateDirection(Vector3f direction, MeshSculptVertexFrame from, MeshSculptVertexFrame to)
    {
        if (direction == Vector3f.Zero || from == to) return direction;
        var vector = new Vector3d(direction.X, direction.Y, direction.Z);
        var localTangent = Vector3d.Dot(vector, from.Tangent);
        var localBitangent = Vector3d.Dot(vector, Vector3d.Cross(from.Normal, from.Tangent));
        var localNormal = Vector3d.Dot(vector, from.Normal);
        return Unit(to.Tangent * localTangent + Vector3d.Cross(to.Normal, to.Tangent) * localBitangent + to.Normal * localNormal).ToFloat();
    }

    private static (int, int) EdgeKey(int a, int b) => a < b ? (a, b) : (b, a);

    private sealed class VertexGroups
    {
        private readonly int[] _parents;

        internal VertexGroups(int count) => _parents = Enumerable.Range(0, count).ToArray();

        internal void Union(int a, int b)
        {
            int left = Find(a), right = Find(b);
            if (left != right) _parents[Math.Max(left, right)] = Math.Min(left, right);
        }

        private int Find(int vertex)
        {
            while (_parents[vertex] != vertex)
            {
                _parents[vertex] = _parents[_parents[vertex]];
                vertex = _parents[vertex];
            }
            return vertex;
        }

        internal (int[] Map, int[][] Members) Collect()
        {
            var map = new int[_parents.Length];
            var groups = new List<List<int>>();
            for (int vertex = 0; vertex < _parents.Length; vertex++)
            {
                int root = Find(vertex);
                if (root == vertex)
                {
                    map[vertex] = groups.Count;
                    groups.Add([vertex]);
                }
                else groups[map[vertex] = map[root]].Add(vertex);
            }
            return (map, groups.Select(group => group.ToArray()).ToArray());
        }
    }
}
