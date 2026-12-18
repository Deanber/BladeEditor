using BladeEditor.Extensibility;
using BladeEngine;
using BladeProject.Assets;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    internal IEnumerable<ProjectAsset> MeshModels => (Project?.Assets.Items ?? []).Concat(Packages.Items)
        .Where(asset => (asset.Kind == AssetKind.Mesh || asset.Kind == AssetKind.Model && !asset.IsBuiltIn) &&
            !ProjectAssetRules.IsStreamingAsset(asset.RelativePath))
        .OrderBy(asset => asset.RelativePath, ProjectFiles.PathComparer);

    internal Mesh GetPrimitiveMesh(string name)
    {
        string relative = $"Packages/dev.blade.core/Meshes/{name}{AssetCatalog.MeshExtension}";
        var asset = Packages.Items.SingleOrDefault(asset => asset.Kind == AssetKind.Mesh &&
            asset.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase))
            ?? throw new System.IO.FileNotFoundException($"The shared primitive mesh is missing: {relative}");
        return Packages.LoadMesh(asset.Id);
    }

    internal IReadOnlyList<ModelMeshAsset> GetModelMeshes(Guid id)
    {
        var catalog = Project?.Assets.Find(id) != null ? Project.Assets : Packages;
        var asset = catalog.Find(id) ?? throw new System.IO.FileNotFoundException("The mesh resource is no longer available.");
        if (asset.Kind == AssetKind.Mesh)
        {
            var mesh = catalog.LoadMesh(id);
            return [new(new(id), mesh.Name, asset.RelativePath, mesh)];
        }
        return catalog.LoadMeshes(id, path => ModelImporters.Import(path, RequireProject().RootDirectory));
    }

    internal Mesh? TryLoadMesh(AssetReference reference)
    {
        var catalog = Project?.Assets.Find(reference.Guid) != null ? Project.Assets : Packages;
        var asset = catalog.Find(reference.Guid);
        if (asset is { Kind: AssetKind.Mesh }) return reference.LocalId == 0 ? catalog.LoadMesh(asset.Id) : null;
        if (asset is not { Kind: AssetKind.Model } || Project == null ||
            !ModelImporters.Supports(asset.FullPath, Project.RootDirectory)) return null;
        if (reference.LocalId != 0 && catalog.IsHierarchyMesh(reference))
            return GetModelHierarchy(reference.Guid).Meshes.GetValueOrDefault(reference.LocalId);
        var meshes = GetModelMeshes(reference.Guid);
        return reference.LocalId == 0 ? meshes.FirstOrDefault()?.Mesh :
            meshes.FirstOrDefault(mesh => mesh.Reference == reference)?.Mesh;
    }

    internal bool CanInstantiateModel(Guid id) => Project?.Assets.Find(id) is { Kind: AssetKind.Model } asset &&
        System.IO.Path.GetExtension(asset.FullPath).Equals(".fbx", StringComparison.OrdinalIgnoreCase) &&
        !ProjectAssetRules.IsStreamingAsset(asset.RelativePath) && !ProjectAssetRules.IsEditorOnly(asset.RelativePath);

    internal GameObject InstantiateModel(Guid id, GameObject? parent)
    {
        if (!CanInstantiateModel(id)) throw new InvalidOperationException("Select a project FBX model.");
        var asset = RequireProject().Assets.Find(id)!;
        return _scene.CreateModelHierarchy(System.IO.Path.GetFileNameWithoutExtension(asset.Name), parent, GetModelHierarchy(id));
    }

    private ModelHierarchy GetModelHierarchy(Guid id)
    {
        var project = RequireProject();
        return project.Assets.LoadModelHierarchy(id, path => ModelImporters.ImportHierarchy(path, project.RootDirectory));
    }

    private void RefreshMeshBindings(GameObject? subtree)
    {
        var meshes = new Dictionary<AssetReference, Mesh?>();
        var filters = subtree?.GetComponentsInChildren<MeshFilter>(includeInactive: true)
            ?? _scene.Scene.Objects.SelectMany(owner => owner.Components).OfType<MeshFilter>();
        foreach (var filter in filters)
        {
            if (filter.SharedMesh is not { AssetId: var id, AssetLocalId: var localId } || id == Guid.Empty) continue;
            var reference = new AssetReference(id, localId);
            if (!meshes.TryGetValue(reference, out var mesh))
            {
                // Inline scene geometry remains usable if its importer/source is temporarily unavailable.
                try { mesh = TryLoadMesh(reference); }
                catch (Exception error) when (ProjectFiles.IsOperationError(error)) { mesh = null; }
                meshes.Add(reference, mesh);
            }
            if (mesh != null) filter.SharedMesh = mesh;
        }
    }
}
