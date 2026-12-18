using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using BladeEngine;
using BladeProject.Assets;

namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    private const int SculptMeshVersion = 1;

    internal Mesh CreateSculptMesh(Guid parent, Mesh source)
    {
        RequireWritable();
        ArgumentNullException.ThrowIfNull(source);
        if (source.AssetId == Guid.Empty && source.AssetLocalId != 0)
            throw new ArgumentException("A mesh sub-asset requires a source GUID.", nameof(source));

        var provenance = new SculptMeshProvenance(SculptMeshVersion, source.AssetId == Guid.Empty
            ? null : new AssetReference(source.AssetId, source.AssetLocalId));
        var data = DescribeSculptMesh(source, provenance);
        string name = SculptMeshFileName(source.Name);
        string path = ProjectFiles.CreateUnique(RequireFolder(parent), name, MeshExtension, Exists,
            candidate => ProjectFiles.Write(candidate, output => WriteSculptDocument(output, data)));
        Guid id = RegisterNew(path, directory: false);
        Refresh();
        return LoadMesh(id);
    }

    /// <summary>Tests the live catalog binding without reading the asset during pointer movement.</summary>
    internal bool IsSculptMesh(Mesh mesh) => mesh.AssetLocalId == 0 && Find(mesh.AssetId)?.Kind == AssetKind.Mesh &&
        _sharedMeshes.TryGetValue(mesh.AssetId, out var cached) && cached.Sculpt != null && ReferenceEquals(cached.Mesh, mesh);

    internal Mesh? TryLoadSculptMesh(Guid id)
    {
        if (Find(id)?.Kind != AssetKind.Mesh) return null;
        var shared = LoadSharedMesh(id);
        return shared.Sculpt != null ? shared.Mesh : null;
    }

    internal AssetReference? TryGetSculptMeshSource(Guid id) => Find(id)?.Kind == AssetKind.Mesh
        ? LoadSharedMesh(id).Sculpt?.Source : null;

    internal void SaveSculptMesh(Mesh mesh)
    {
        RequireWritable();
        ArgumentNullException.ThrowIfNull(mesh);
        Guid id = mesh.AssetId;
        if (id == Guid.Empty || mesh.AssetLocalId != 0 ||
            !_sharedMeshes.TryGetValue(id, out var edit) || !ReferenceEquals(mesh, edit.Mesh) || edit.Sculpt is not { } provenance)
            throw new InvalidOperationException("Open the editable copy before saving its sculpt changes.");

        var asset = Require(id);
        if (asset.Kind != AssetKind.Mesh)
            throw new InvalidOperationException("The editable mesh asset is no longer available.");
        var data = DescribeSculptMesh(mesh, provenance);
        using var writeLock = AcquireAssetWriteLock();
        ValidateAssetPath(asset.FullPath);
        string metadataPath = asset.FullPath + ".meta";
        CheckNoLinks(metadataPath);
        if (AssetMetadata.Read(metadataPath).Guid != id)
            throw new IOException("The editable mesh asset identity changed while it was open.");

        string temporary = ProjectFiles.TemporaryPath(Path.GetDirectoryName(asset.FullPath)!);
        try
        {
            string fingerprint;
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                WriteSculptDocument(output, data);
                output.Position = 0;
                fingerprint = MeshFingerprint(output);
            }
            using (var input = ProjectFiles.OpenRead(asset.FullPath))
                if (MeshFingerprint(input) != edit.Fingerprint)
                    throw new IOException("The editable mesh changed on disk while it was open. Reopen it before saving.");

            File.Move(temporary, asset.FullPath, overwrite: true);
            _sharedMeshes[id] = edit with { Path = asset.FullPath, Fingerprint = fingerprint };
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static MeshDocument DescribeSculptMesh(Mesh mesh, SculptMeshProvenance source)
    {
        if (!HasSculptGeometry(mesh.VertexCount, mesh.IndexCount))
            throw new InvalidDataException("An editable mesh requires triangle geometry.");
        return new(mesh.Name, mesh.Vertices.ToArray(), mesh.Indices.ToArray(), source,
            mesh.Normals.IsEmpty ? null : MemoryMarshal.Cast<Vector3f, float>(mesh.Normals.Span).ToArray(),
            mesh.Tangents.IsEmpty ? null : MemoryMarshal.Cast<MeshTangent, float>(mesh.Tangents.Span).ToArray());
    }

    // The renderer owns the topology. Each supported triangle layout starts with three elements.
    private static bool HasSculptGeometry(int vertices, int indices) => (indices == 0 ? vertices : indices) >= 3;

    private static void WriteSculptDocument(Stream output, MeshDocument data)
    {
        JsonSerializer.Serialize(output, data, MeshJsonOptions);
        if (output is FileStream file) file.Flush(flushToDisk: true);
    }

    private static string SculptMeshFileName(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "Sculpt Mesh";
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        int length = Math.Min(source.Length, 80);
        if (char.IsHighSurrogate(source[length - 1])) length--;
        string stem = new string(source.Take(length).Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim().TrimEnd('.', ' ');
        return stem.Length == 0 ? "Sculpt Mesh" : $"Sculpt {stem}";
    }
}
