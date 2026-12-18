using System.Globalization;
using System.IO;
using System.Numerics;
using BladeEditor.Extensibility;
using BladeEngine;
using BladeProject.Assets;

namespace BladeEditor.Projects;

internal sealed record ModelHierarchyNode(AssetHierarchyNode Identity, string Name,
    Vector3d Position, Quaterniond Rotation, Vector3d Scale);

internal sealed record ModelHierarchy(IReadOnlyList<ModelHierarchyNode> Nodes, IReadOnlyDictionary<ulong, Mesh> Meshes,
    ModelAnimationData? Animation);

internal sealed partial class AssetCatalog
{
    private readonly Dictionary<Guid, (string Path, string Hash, ModelHierarchy Hierarchy)> _modelHierarchies = [];

    internal ModelHierarchy LoadModelHierarchy(Guid id, Func<string, ImportedModelHierarchy> importer)
    {
        RequireWritable();
        var asset = Require(id);
        if (asset.Kind != AssetKind.Model) throw new InvalidOperationException("Select a model asset.");
        string hash = Hash();
        if (_modelHierarchies.TryGetValue(id, out var entry) && entry.Path == asset.FullPath && entry.Hash == hash)
            return entry.Hierarchy;

        var model = importer(asset.FullPath);
        var nodes = model.Nodes.ToDictionary(node => node.Id);
        var children = model.Nodes.ToLookup(node => node.ParentId);
        var ordered = new List<ImportedModelNode>(nodes.Count);
        ordered.AddRange(children[0]);
        for (int index = 0; index < ordered.Count; index++)
            ordered.AddRange(children[ordered[index].Id]);
        if (ordered.Count != nodes.Count || model.Meshes.Any(mesh => !nodes.ContainsKey(mesh.NodeId)))
            throw new InvalidDataException("The model hierarchy contains orphaned or cyclic nodes.");

        var poses = ordered.Select(node => Decompose(node.LocalTransform)).ToArray();
        var meshes = model.Meshes.Select(CreateImportedMesh).ToArray();
        if (Hash() != hash) throw new IOException("The model changed during import. Import it again.");

        const string skeletonKey = "skeleton";
        bool hasSkin = model.Meshes.Any(mesh => mesh.Skin != null);
        if (model.Meshes.Any(mesh => mesh.Skin?.Bones.Any(bone => !nodes.ContainsKey(bone.NodeId)) == true) ||
            model.Clips.Any(clip => clip.NodeIds.Any(node => !nodes.ContainsKey(node))))
            throw new InvalidDataException("An animation or skin references a missing model node.");
        var meshKeys = model.Meshes.ToLookup(mesh => mesh.NodeId, LocalMeshKey);
        var keys = ordered.Select(node => (NodeKey(node.Id), "modelNode"))
            .Concat(model.Meshes.Select(mesh => (LocalMeshKey(mesh), mesh.Skin == null ? "modelMesh" : "skinnedMesh")))
            .Concat(model.Clips.Select(clip => (ClipKey(clip.Id), "animationClip")))
            .Concat(hasSkin ? [(skeletonKey, "skeleton")] : Array.Empty<(string, string)>());
        var clips = model.Clips.Select(clip => DecodeTracks(clip)).ToArray();
        var graph = ordered.Select(node => (NodeKey(node.Id), node.ParentId != 0 ? NodeKey(node.ParentId) : null,
            meshKeys[node.Id].ToArray())).ToArray();
        var references = _database.GetOrCreateSubAssets(id, keys, graph);
        var identities = _database.GetModelHierarchy(id);
        var posesById = ordered.Select((node, index) => (node.Name, Pose: poses[index], references[index].LocalId))
            .ToDictionary(node => node.LocalId);
        var nodeIds = ordered.Select((node, index) => (node.Id, references[index].LocalId)).ToDictionary(node => node.Id, node => node.LocalId);
        var localMeshes = new Dictionary<ulong, Mesh>();
        var skins = new List<ModelSkin>();
        for (int index = 0; index < meshes.Length; index++)
        {
            AssetReference reference = references[ordered.Count + index];
            meshes[index].AssetId = id;
            meshes[index].AssetLocalId = reference.LocalId;
            localMeshes.Add(reference.LocalId, meshes[index]);
            if (model.Meshes[index].Skin is { } skin)
                skins.Add(new(reference.LocalId, skin.Bones.Select(bone => new ModelBone(nodeIds[bone.NodeId],
                    Array.ConvertAll(bone.BindFromMesh, coordinate => (float)coordinate))).ToArray(),
                    skin.Indices, skin.Weights));
        }
        var animations = model.Clips.Select((clip, index) =>
            new ModelClip(references[ordered.Count + meshes.Length + index].LocalId, clip.Name, clip.Duration,
                clip.NodeIds.Select((node, track) => new ModelTrack(nodeIds[node], clips[index][track])).ToArray())).ToArray();
        var skeleton = hasSkin ? new ModelSkeleton(references[^1].LocalId,
            skins.SelectMany(skin => skin.Bones).Select(bone => bone.NodeId).Distinct().ToArray()) : null;
        var hierarchy = new ModelHierarchy(identities.Select(identity =>
        {
            var (name, pose, _) = posesById[identity.LocalId];
            return new ModelHierarchyNode(identity, name, pose.Position, pose.Rotation, pose.Scale);
        }).ToArray(), localMeshes, hasSkin || animations.Length != 0
            ? new ModelAnimationData(id, skeleton, animations, skins.ToArray())
            : null);
        _modelHierarchies[id] = (asset.FullPath, hash, hierarchy);
        return hierarchy;

        string Hash()
        {
            using var input = ProjectFiles.OpenRead(asset.FullPath);
            return MeshFingerprint(input);
        }
    }

    internal bool IsHierarchyMesh(AssetReference reference) =>
        _database.GetSubAssets(reference.Guid).Any(asset => asset.LocalId == reference.LocalId && asset.Type is "modelMesh" or "skinnedMesh");

    private static string NodeKey(ulong id) => "node/" + id.ToString(CultureInfo.InvariantCulture);
    private static string ClipKey(ulong id) => "clip/" + id.ToString(CultureInfo.InvariantCulture);
    private static string LocalMeshKey(ImportedMesh mesh) => (mesh.Skin == null ? "model-local/" : "model-skinned/") + mesh.StableKey;

    private static ModelPose[][] DecodeTracks(ImportedModelClip clip)
    {
        var tracks = new ModelPose[clip.NodeIds.Length][];
        int offset = 0;
        for (int track = 0; track < tracks.Length; track++)
        {
            tracks[track] = new ModelPose[clip.FrameCount];
            for (int frame = 0; frame < clip.FrameCount; frame++, offset += 16)
            {
                var pose = Decompose(clip.Transforms.AsSpan(offset, 16));
                tracks[track][frame] = new(pose.Position.X, pose.Position.Y, pose.Position.Z,
                    (float)pose.Rotation.X, (float)pose.Rotation.Y, (float)pose.Rotation.Z, (float)pose.Rotation.W,
                    (float)pose.Scale.X, (float)pose.Scale.Y, (float)pose.Scale.Z);
            }
        }
        return tracks;
    }

    private static (Vector3d Position, Quaterniond Rotation, Vector3d Scale) Decompose(ReadOnlySpan<double> matrix)
    {
        var basis = new Matrix4x4(
            (float)matrix[0], (float)matrix[1], (float)matrix[2], 0,
            (float)matrix[4], (float)matrix[5], (float)matrix[6], 0,
            (float)matrix[8], (float)matrix[9], (float)matrix[10], 0,
            0, 0, 0, 1);
        if (!Matrix4x4.Decompose(basis, out var scale, out var rotation, out _) ||
            !float.IsFinite(scale.X) || !float.IsFinite(scale.Y) || !float.IsFinite(scale.Z) ||
            !float.IsFinite(rotation.LengthSquared()))
            throw new InvalidDataException("An imported model node has a transform BladeEngine cannot represent.");
        return (new(matrix[12], matrix[13], matrix[14]), new(rotation.X, rotation.Y, rotation.Z, rotation.W),
            new(scale.X, scale.Y, scale.Z));
    }
}
