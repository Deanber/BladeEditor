using BladeEngine;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    private readonly Dictionary<Guid, string> _materialBindingErrors = [];
    internal Material? TryLoadMaterial(Guid id)
    {
        var catalog = Project?.Assets.Find(id) != null ? Project.Assets : Packages;
        if (catalog.Find(id) is not { Kind: AssetKind.Material }) return null;
        var material = catalog.LoadMaterial(id);
        ResolveMaterialTextures(material);
        return material;
    }

    internal void ApplyMaterialToRenderers(Material material)
    {
        foreach (var renderer in _scene.Scene.Objects.SelectMany(owner => owner.Components).OfType<MeshRenderer>())
            if (renderer.Material?.AssetId == material.AssetId)
                renderer.Material = material;
        _scene.InvalidateRender();
    }

    internal void RefreshMaterialBindings(bool refreshMeshes = true, GameObject? subtree = null)
    {
        if (refreshMeshes) RefreshMeshBindings(subtree);
        var materials = new Dictionary<Guid, Material?>();
        var failed = new HashSet<Guid>();
        var renderers = subtree?.GetComponentsInChildren<MeshRenderer>(includeInactive: true)
            ?? _scene.Scene.Objects.SelectMany(owner => owner.Components).OfType<MeshRenderer>();
        foreach (var renderer in renderers)
        {
            if (renderer.Material is not { } current) continue;
            if (current.AssetId != Guid.Empty)
            {
                if (!materials.TryGetValue(current.AssetId, out var loaded))
                {
                    try
                    {
                        loaded = TryLoadMaterial(current.AssetId);
                        _materialBindingErrors.Remove(current.AssetId);
                    }
                    catch (Exception error) when (ProjectFiles.IsOperationError(error))
                    {
                        BindingError(current.AssetId, error);
                        loaded = null;
                    }
                    materials.Add(current.AssetId, loaded);
                }
                if (loaded != null) renderer.Material = loaded;
                else ResolveMaterialTextures(current);
            }
            else
            {
                ResolveMaterialTextures(current);
                if (current.ShaderAssetId == Guid.Empty) continue;
                var catalog = Project?.Assets.Find(current.ShaderAssetId) != null ? Project.Assets : Packages;
                if (catalog.Find(current.ShaderAssetId) is { Kind: AssetKind.Shader })
                {
                    if (failed.Contains(current.ShaderAssetId)) continue;
                    try
                    {
                        current.SetShader(catalog.LoadShader(current.ShaderAssetId), false);
                        _materialBindingErrors.Remove(current.ShaderAssetId);
                    }
                    catch (Exception error) when (ProjectFiles.IsOperationError(error))
                    { BindingError(current.ShaderAssetId, error); failed.Add(current.ShaderAssetId); }
                }
            }
        }
        _scene.InvalidateRender();
    }

    private void BindingError(Guid id, Exception error)
    {
        // A failed reload retains each renderer's last valid
        // material. Report a changed failure once, then retry on the next refresh.
        if (_materialBindingErrors.GetValueOrDefault(id) == error.Message) return;
        _materialBindingErrors[id] = error.Message;
        BladeEditor.Diagnostics.EditorDebug.LogException(error);
    }
}
