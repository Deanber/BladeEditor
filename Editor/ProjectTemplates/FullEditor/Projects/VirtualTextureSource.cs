using System.IO;

namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    internal IEnumerable<ProjectAsset> VirtualTextures => Items.Where(IsVirtualTexture);
    internal ProjectAsset RequireVirtualTexture(Guid id)
    {
        var asset = Find(id);
        if (asset == null || !IsVirtualTexture(asset))
            throw new FileNotFoundException("The virtual texture asset is missing.");
        ValidateAssetPath(asset.FullPath);
        if (!File.Exists(asset.FullPath))
            throw new FileNotFoundException("The virtual texture file is missing.", asset.FullPath);
        return asset;
    }

    internal static bool IsVirtualTexture(ProjectAsset asset) =>
        asset.Kind != AssetKind.Folder && Path.GetExtension(asset.RelativePath).Equals(VirtualTextureImporter.Extension, StringComparison.OrdinalIgnoreCase) &&
        !ProjectAssetRules.IsEditorOnly(asset.RelativePath) && !ProjectAssetRules.IsStreamingAsset(asset.RelativePath);
}
