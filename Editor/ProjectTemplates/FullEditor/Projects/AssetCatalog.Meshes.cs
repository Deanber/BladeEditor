using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BladeEditor.Extensibility;
using BladeEngine;
using BladeProject.Assets;

namespace BladeEditor.Projects;

internal sealed record ModelMeshAsset(AssetReference Reference, string Name, string ModelPath, Mesh Mesh);

internal sealed partial class AssetCatalog
{
    internal const string MeshExtension = ".blademesh";
    private static readonly JsonSerializerOptions MeshJsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record SculptMeshProvenance(int Version,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AssetReference? Source);
    private sealed record MeshDocument(string Name, float[] Vertices, uint[] Indices,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SculptMeshProvenance? Sculpt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float[]? Normals = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float[]? Tangents = null);
    private sealed record SharedMesh(string Path, string Fingerprint, Mesh Mesh, SculptMeshProvenance? Sculpt);
    private sealed record ImportedModel(string Path, string Fingerprint, IReadOnlyList<ModelMeshAsset> Meshes);
    private readonly Dictionary<Guid, ImportedModel> _importedModels = [];
    private readonly Dictionary<Guid, SharedMesh> _sharedMeshes = [];

    /// <summary>Standalone package/project meshes retain their asset identity without writing package metadata.</summary>
    internal Mesh LoadMesh(Guid id) => LoadSharedMesh(id).Mesh;

    private SharedMesh LoadSharedMesh(Guid id)
    {
        var asset = Require(id, indexedRead: true);
        if (asset.Kind != AssetKind.Mesh) throw new InvalidOperationException("Select a mesh resource.");
        using var input = ProjectFiles.OpenRead(asset.FullPath);
        string fingerprint = MeshFingerprint(input);
        if (_sharedMeshes.TryGetValue(id, out var cached) && cached.Fingerprint == fingerprint)
            return cached.Path == asset.FullPath ? cached : _sharedMeshes[id] = cached with { Path = asset.FullPath };
        input.Position = 0;
        var data = JsonSerializer.Deserialize<MeshDocument>(input, MeshJsonOptions)
            ?? throw new InvalidDataException("The mesh resource is empty.");
        if (data.Sculpt is { } sculpt && (sculpt.Version != SculptMeshVersion ||
            sculpt.Source is { Guid: var sourceId } && (sourceId == Guid.Empty || sourceId == id)))
            throw new InvalidDataException("The mesh resource has an invalid version or sculpt source identity.");
        if (data.Vertices == null || data.Indices == null) throw new InvalidDataException("A mesh resource requires vertices and indices.");
        int vertices = data.Vertices.Length / Mesh.FloatsPerVertex;
        if (data.Normals is { Length: > 0 } && data.Normals.Length != 3L * vertices ||
            data.Tangents is { Length: > 0 } && data.Tangents.Length != 4L * vertices)
            throw new InvalidDataException("Mesh attribute streams must have one value per vertex.");
        if (data.Sculpt != null ? !HasSculptGeometry(vertices, data.Indices.Length) :
            vertices == 0 || data.Indices.Length == 0 || data.Indices.Length % 3 != 0)
            throw new InvalidDataException("A mesh resource requires triangle geometry.");
        var mesh = new Mesh(data.Vertices, data.Indices, MemoryMarshal.Cast<float, Vector3f>(data.Normals.AsSpan()),
            MemoryMarshal.Cast<float, MeshTangent>(data.Tangents.AsSpan()),
            string.IsNullOrWhiteSpace(data.Name) ? Path.GetFileNameWithoutExtension(asset.Name) : data.Name) { AssetId = id };
        var shared = new SharedMesh(asset.FullPath, fingerprint, mesh, data.Sculpt);
        _sharedMeshes[id] = shared;
        return shared;
    }

    private static string MeshFingerprint(Stream input) => Convert.ToHexString(SHA256.HashData(input));

    /// <summary>Import geometry while the metadata database owns persistent model/sub-mesh identities.</summary>
    internal IReadOnlyList<ModelMeshAsset> LoadMeshes(Guid id, Func<string, IReadOnlyList<ImportedMesh>> import)
    {
        RequireWritable();
        var asset = Require(id);
        if (asset.Kind != AssetKind.Model) throw new InvalidOperationException("Select a model asset containing mesh resources.");
        string fingerprint = Hash();
        if (_importedModels.TryGetValue(id, out var cached) && cached.Path == asset.FullPath && cached.Fingerprint == fingerprint)
            return cached.Meshes;

        var imported = import(asset.FullPath);
        if (imported.Count == 0) throw new InvalidDataException($"The model contains no mesh resources: {asset.Name}");
        if (imported.Any(mesh => string.IsNullOrWhiteSpace(mesh.StableKey)) ||
            imported.Select(mesh => mesh.StableKey).Distinct(StringComparer.Ordinal).Count() != imported.Count)
            throw new InvalidDataException("A model importer must return a distinct stable key for every mesh.");
        var pending = imported.Select(mesh => (Source: mesh, Mesh: CreateImportedMesh(mesh))).ToArray();
        if (pending.Any(item => item.Mesh.VertexCount == 0 || item.Mesh.IndexCount == 0 || item.Mesh.IndexCount % 3 != 0))
            throw new InvalidDataException("Imported mesh resources require vertices and triangle indices.");
        if (Hash() != fingerprint) throw new IOException("The model changed during import. Import it again.");

        var references = _database.GetOrCreateSubAssets(id, pending.Select(item => (item.Source.StableKey, "mesh")));
        var meshes = new List<ModelMeshAsset>(pending.Length);
        for (int index = 0; index < pending.Length; index++)
        {
            var mesh = pending[index].Mesh;
            var reference = references[index];
            mesh.AssetId = reference.Guid;
            mesh.AssetLocalId = reference.LocalId;
            meshes.Add(new(reference, mesh.Name, asset.RelativePath, mesh));
        }
        var result = meshes.AsReadOnly();
        _importedModels[id] = new(asset.FullPath, fingerprint, result);
        return result;

        string Hash()
        {
            using var input = ProjectFiles.OpenRead(asset.FullPath);
            return Convert.ToHexString(SHA256.HashData(input));
        }

    }

    private static Mesh CreateImportedMesh(ImportedMesh source)
    {
        int vertexCount = source.Vertices.Length / Mesh.FloatsPerVertex;
        if ((source.Normals is { Length: > 0 } && source.Normals.Length != 3L * vertexCount) ||
            (source.Tangents is { Length: > 0 } && source.Tangents.Length != 4L * vertexCount))
            throw new InvalidDataException("Imported mesh attribute streams must have one value per vertex.");
        return new Mesh(source.Vertices, source.Indices, MemoryMarshal.Cast<float, Vector3f>(source.Normals.AsSpan()),
            MemoryMarshal.Cast<float, MeshTangent>(source.Tangents.AsSpan()),
            string.IsNullOrWhiteSpace(source.Name) ? source.StableKey : source.Name);
    }
}
