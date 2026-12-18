using BladeEngine;

namespace BladeEditor;

internal enum MeshSculptMode { RaiseLower, Smooth, Flatten }

internal readonly record struct MeshSculptVertexFrame(Vector3d Normal, Vector3d Tangent, double TangentSign);
internal readonly record struct MeshSculptBounds(Vector3d Min, Vector3d Max);

internal readonly record struct MeshSculptHit(EditableMeshSculpt Geometry, uint Revision, int TriangleIndex,
    double Distance, Vector3d Position, Vector3d Normal, Vector3d LocalPosition, double Side);

internal readonly record struct MeshSculptChange(int Vertex, Vector3d Before, Vector3d After);

internal readonly record struct MeshSculptRenderFrame(Vector3f Normal, MeshTangent Tangent);

internal readonly record struct MeshSculptFrameChange(int Vertex, MeshSculptRenderFrame Before, MeshSculptRenderFrame After);

internal readonly record struct MeshSculptStreams(bool Normals, bool Tangents);

internal sealed class MeshSculptDelta(Mesh mesh, ulong topology, MeshSculptChange[] changes,
    MeshSculptFrameChange[] frameChanges, MeshSculptStreams beforeStreams, MeshSculptStreams afterStreams)
{
    private readonly WeakReference<Mesh> _original = new(mesh);
    private readonly Guid _assetId = mesh.AssetId;
    private readonly ulong _assetLocalId = mesh.AssetLocalId;

    internal int Count => changes.Length;
    internal ReadOnlySpan<MeshSculptChange> Changes => changes;
    internal IReadOnlyList<MeshSculptFrameChange> FrameChanges { get; } = Array.AsReadOnly(frameChanges);
    internal MeshSculptStreams BeforeStreams => beforeStreams;
    internal MeshSculptStreams AfterStreams => afterStreams;

    internal bool Matches(Mesh target, ulong targetTopology) => topology == targetTopology &&
        (_assetId == Guid.Empty ? _original.TryGetTarget(out var original) && ReferenceEquals(original, target) :
            target.AssetId == _assetId && target.AssetLocalId == _assetLocalId);
}

/// <summary>Edits the selected instance's independent mesh. Render indices and UVs stay in their original slots.</summary>
internal sealed partial class EditableMeshSculpt
{
    private readonly float[] _vertices;
    private readonly uint[] _indices;
    private readonly Vector3d[] _positions;
    private readonly Triangle[] _triangles;
    private readonly int[][] _vertexFaces;
    private readonly int[] _positionGroup;
    private readonly int[][] _groupVertices;
    private readonly int[][] _groupFaces;
    private readonly int[][] _neighbors;
    private readonly int[][] _smoothingNeighbors;
    private readonly int[] _normalGroup;
    private readonly int[][] _normalVertices;
    private readonly MeshSculptVertexFrame[] _vertexFrames;
    private readonly Vector3f[] _renderNormals;
    private readonly MeshTangent[] _renderTangents;
    private readonly MeshSculptStreams _authoredStreams;
    private MeshSculptStreams _streams;
    private readonly ulong _topology;
    private uint _revision;
    private Stroke? _stroke;
    private MeshSculptHit? _flattenPlane;

    private sealed class Stroke(MeshSculptStreams streams)
    {
        internal MeshSculptStreams Streams => streams;
        internal Dictionary<int, Vector3d> Positions { get; } = [];
        internal Dictionary<int, MeshSculptRenderFrame> Frames { get; } = [];
    }

    internal Mesh Mesh { get; }
    internal uint Revision => _revision;
    internal IReadOnlyList<MeshSculptVertexFrame> VertexFrames { get; }
    internal MeshSculptBounds Bounds
    {
        get
        {
            var bounds = _nodes[0].Bounds.Merge(_unusedVertices);
            return new(bounds.Min, bounds.Max);
        }
    }

    internal static bool Supports(Mesh mesh, PrimitiveTopology topology)
    {
        int count = mesh.IndexCount == 0 ? mesh.VertexCount : mesh.IndexCount;
        return count >= 3 && (topology == PrimitiveTopology.TriangleStrip ||
            topology == PrimitiveTopology.TriangleList && count % 3 == 0);
    }

    internal EditableMeshSculpt(Mesh mesh, PrimitiveTopology topology = PrimitiveTopology.TriangleList)
    {
        if (!Supports(mesh, topology)) throw new ArgumentException("Sculpting requires a triangle list or strip.", nameof(mesh));

        Mesh = mesh;
        _revision = mesh.Revision;
        _vertices = mesh.Vertices.ToArray();
        _indices = mesh.Indices.ToArray();
        _positions = new Vector3d[mesh.VertexCount];
        for (int vertex = 0; vertex < _positions.Length; vertex++)
        {
            int offset = vertex * Mesh.FloatsPerVertex;
            _positions[vertex] = new(_vertices[offset], _vertices[offset + 1], _vertices[offset + 2]);
        }

        int elementCount = _indices.Length == 0 ? _positions.Length : _indices.Length;
        bool strip = topology == PrimitiveTopology.TriangleStrip;
        _triangles = new Triangle[strip ? elementCount - 2 : elementCount / 3];
        var faces = new List<int>?[mesh.VertexCount];
        for (int face = 0; face < _triangles.Length; face++)
        {
            int first = strip ? face : face * 3;
            int a = VertexAt(first), b = VertexAt(first + 1), c = VertexAt(first + 2);
            if (strip && (face & 1) != 0) (a, b) = (b, a);
            _triangles[face] = new(a, b, c);
            UpdateFace(face);
            (faces[a] ??= []).Add(face);
            if (a != b) (faces[b] ??= []).Add(face);
            if (a != c && b != c) (faces[c] ??= []).Add(face);
        }

        _vertexFaces = faces.Select(item => item?.ToArray() ?? []).ToArray();
        (_positionGroup, _groupVertices, _normalGroup, _normalVertices) = FindVertexGroups();
        (_groupFaces, _neighbors, _smoothingNeighbors) = BuildAdjacency();
        _vertexFrames = new MeshSculptVertexFrame[_positions.Length];
        VertexFrames = Array.AsReadOnly(_vertexFrames);
        for (int group = 0; group < _normalVertices.Length; group++) UpdateVertexFrames(group);
        _authoredStreams = _streams = new(!mesh.Normals.IsEmpty, !mesh.Tangents.IsEmpty);
        _renderNormals = _streams.Normals ? mesh.Normals.ToArray() : _vertexFrames.Select(frame => frame.Normal.ToFloat()).ToArray();
        _renderTangents = _streams.Tangents ? mesh.Tangents.ToArray() : _vertexFrames.Select(GeneratedTangent).ToArray();
        _topology = TopologyFingerprint(topology);
        InitializePicking();

        int VertexAt(int index) => _indices.Length == 0 ? index : (int)_indices[index];
    }

    internal void BeginStroke()
    {
        RequireCurrent();
        if (_stroke != null) throw new InvalidOperationException("A mesh sculpt stroke is already active.");
        _stroke = new(_streams);
        _flattenPlane = null;
    }

    internal bool Dab(MeshSculptHit hit, Matrix4x4f world, MeshSculptMode mode, double radius, double strength, double falloff = 1)
    {
        RequireCurrent();
        var stroke = _stroke ?? throw new InvalidOperationException("Begin a mesh sculpt stroke before applying a brush.");
        if (!ReferenceEquals(hit.Geometry, this) || hit.Revision != _revision || (uint)hit.TriangleIndex >= _triangles.Length ||
            !double.IsFinite(radius) || radius <= 0 || !double.IsFinite(strength) || strength == 0 || !double.IsFinite(falloff) ||
            !SculptTransform.TryCreate(world, null, out var transform)) return false;

        if (mode == MeshSculptMode.Flatten) _flattenPlane ??= hit;

        double falloffWidth = radius * Math.Clamp(falloff, 0, 1);
        var pending = new List<(int Vertex, Vector3d Position)>();
        var visited = new HashSet<int>();
        var queue = new Queue<int>();
        var triangle = _triangles[hit.TriangleIndex];
        Enqueue(triangle.A);
        Enqueue(triangle.B);
        Enqueue(triangle.C);
        while (queue.TryDequeue(out int group))
        {
            var position = GroupPosition(group);
            double distance = transform.ToWorldVector(position - hit.LocalPosition).Magnitude;
            if (distance >= radius) continue;
            foreach (int neighbor in _neighbors[group])
                if (visited.Add(neighbor)) queue.Enqueue(neighbor);

            double weight = falloffWidth > 0 ? Math.Min(1, (radius - distance) / falloffWidth) : 1;
            double attenuation = weight * weight * (3 - 2 * weight);
            double blend = Math.Clamp(strength * attenuation, 0, 1);
            var next = mode switch
            {
                MeshSculptMode.RaiseLower => position + Displace(group, hit, transform, strength * attenuation),
                MeshSculptMode.Smooth => Vector3d.Lerp(position, SmoothedPosition(group, position), blend),
                MeshSculptMode.Flatten => position + Flatten(position, _flattenPlane!.Value, transform, blend),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            // Quantize once to the render stream format so the live mesh and recorded delta agree exactly.
            next = new((float)next.X, (float)next.Y, (float)next.Z);
            if (!Finite(next) || next == position) continue;
            foreach (int vertex in _groupVertices[group])
            {
                stroke.Positions.TryAdd(vertex, _positions[vertex]);
                pending.Add((vertex, next));
            }
        }

        return UpdatePositions(pending);

        void Enqueue(int vertex)
        {
            int group = _positionGroup[vertex];
            if (visited.Add(group)) queue.Enqueue(group);
        }
    }

    internal MeshSculptDelta? EndStroke()
    {
        RequireCurrent();
        if (_stroke is not { } stroke) return null;
        _stroke = null;
        var changes = stroke.Positions.Where(entry => entry.Value != _positions[entry.Key]).OrderBy(entry => entry.Key)
            .Select(entry => new MeshSculptChange(entry.Key, entry.Value, _positions[entry.Key])).ToArray();
        if (changes.Length == 0)
        {
            UpdatePositions([], stroke.Frames.Select(entry => (entry.Key, entry.Value)), stroke.Streams);
            return null;
        }
        var frames = stroke.Frames.OrderBy(entry => entry.Key)
            .Select(entry => new MeshSculptFrameChange(entry.Key, entry.Value, RenderFrame(entry.Key))).ToArray();
        return new(Mesh, _topology, changes, frames, stroke.Streams, _streams);
    }

    internal bool CancelStroke()
    {
        if (_stroke is not { } stroke) return false;
        RequireCurrent();
        _stroke = null;
        return UpdatePositions(stroke.Positions.Select(entry => (entry.Key, entry.Value)),
            stroke.Frames.Select(entry => (entry.Key, entry.Value)), stroke.Streams);
    }

    internal bool ApplyDelta(MeshSculptDelta delta, bool redo)
    {
        if (_stroke != null || Mesh.Revision != _revision || !delta.Matches(Mesh, _topology) ||
            _streams != (redo ? delta.BeforeStreams : delta.AfterStreams)) return false;
        foreach (var change in delta.Changes)
            if ((uint)change.Vertex >= _positions.Length || _positions[change.Vertex] != (redo ? change.Before : change.After))
                return false;
        foreach (var change in delta.FrameChanges)
        {
            var expected = redo ? change.Before : change.After;
            if ((_streams.Normals && _renderNormals[change.Vertex] != expected.Normal) ||
                (_streams.Tangents && _renderTangents[change.Vertex] != expected.Tangent)) return false;
        }

        var pending = new (int Vertex, Vector3d Position)[delta.Count];
        for (int i = 0; i < pending.Length; i++)
        {
            var change = delta.Changes[i];
            pending[i] = (change.Vertex, redo ? change.After : change.Before);
        }
        return UpdatePositions(pending, delta.FrameChanges.Select(change => (change.Vertex, redo ? change.After : change.Before)),
            redo ? delta.AfterStreams : delta.BeforeStreams);
    }

    private Vector3d GroupPosition(int group) => _positions[_groupVertices[group][0]];

    private Vector3d Displace(int group, MeshSculptHit hit, SculptTransform transform, double strength)
    {
        var normal = Vector3d.Zero;
        foreach (int face in _groupFaces[group]) normal += _triangles[face].Normal;
        normal = Unit(transform.ToWorldNormal(normal)) * (transform.Orientation * hit.Side);
        if (normal == Vector3d.Zero) normal = hit.Normal;
        return transform.ToLocalVector(normal * strength);
    }

    private Vector3d SmoothedPosition(int group, Vector3d position)
    {
        var neighbors = _smoothingNeighbors[group];
        if (neighbors.Length == 0) return position;
        var sum = Vector3d.Zero;
        foreach (int neighbor in neighbors) sum += GroupPosition(neighbor) - position;
        return position + sum / neighbors.Length;
    }

    private static Vector3d Flatten(Vector3d position, MeshSculptHit plane, SculptTransform transform, double blend)
    {
        double height = Vector3d.Dot(transform.ToWorldVector(position - plane.LocalPosition), plane.Normal);
        return transform.ToLocalVector(plane.Normal * (-height * blend));
    }

    private bool UpdatePositions(IEnumerable<(int Vertex, Vector3d Position)> pending,
        IEnumerable<(int Vertex, MeshSculptRenderFrame Frame)>? restore = null, MeshSculptStreams? streams = null)
    {
        var dirtyFaces = new HashSet<int>();
        bool changed = false;
        foreach (var (vertex, position) in pending)
        {
            if (_positions[vertex] == position) continue;
            changed = true;
            _positions[vertex] = position;
            int offset = vertex * Mesh.FloatsPerVertex;
            _vertices[offset] = (float)position.X;
            _vertices[offset + 1] = (float)position.Y;
            _vertices[offset + 2] = (float)position.Z;
            dirtyFaces.UnionWith(_vertexFaces[vertex]);
        }
        var dirtyNormals = new HashSet<int>();
        foreach (int face in dirtyFaces)
        {
            UpdateFace(face);
            var triangle = _triangles[face];
            dirtyNormals.Add(_normalGroup[triangle.A]);
            dirtyNormals.Add(_normalGroup[triangle.B]);
            dirtyNormals.Add(_normalGroup[triangle.C]);
        }
        foreach (int group in dirtyNormals) UpdateVertexFrames(group, updateRenderFrames: restore == null);
        if (changed) RefitPicking(dirtyFaces);
        if (restore != null)
        {
            foreach (var (vertex, frame) in restore)
            {
                changed |= RenderFrame(vertex) != frame;
                _renderNormals[vertex] = frame.Normal;
                _renderTangents[vertex] = frame.Tangent;
            }
        }
        if (!changed && (streams == null || _streams == streams.Value)) return false;

        _streams = streams ?? new(true, true);
        Mesh.SetData(_vertices, _indices, _streams.Normals ? _renderNormals : default, _streams.Tangents ? _renderTangents : default);
        _revision = Mesh.Revision;
        return true;
    }

    private MeshSculptRenderFrame RenderFrame(int vertex) => new(_renderNormals[vertex], _renderTangents[vertex]);

    private static MeshTangent GeneratedTangent(MeshSculptVertexFrame frame) =>
        new((float)frame.Tangent.X, (float)frame.Tangent.Y, (float)frame.Tangent.Z, (float)frame.TangentSign);

    private void RequireCurrent()
    {
        if (Mesh.Revision != _revision) throw new InvalidOperationException("The editable mesh changed outside the sculpt session.");
    }

    private ulong TopologyFingerprint(PrimitiveTopology topology)
    {
        // Keeps history deltas small. A recreated mesh must have the same indexing and immutable attributes.
        ulong hash = 14695981039346656037ul;
        Mix((uint)topology);
        Mix((uint)_positions.Length);
        Mix((uint)_indices.Length);
        foreach (uint index in _indices) Mix(index);
        for (int offset = 0; offset < _vertices.Length; offset += Mesh.FloatsPerVertex)
            for (int channel = 3; channel < Mesh.FloatsPerVertex; channel++)
                Mix(BitConverter.SingleToUInt32Bits(_vertices[offset + channel]));
        return hash;

        void Mix(uint value) => hash = unchecked((hash ^ value) * 1099511628211ul);
    }

    private static bool Finite(Vector3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

    private static Vector3d Unit(Vector3d value)
    {
        double length = value.Magnitude;
        return length > 0 && double.IsFinite(length) ? value / length : Vector3d.Zero;
    }
}
