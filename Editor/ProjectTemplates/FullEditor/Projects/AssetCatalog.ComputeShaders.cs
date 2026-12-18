using System.IO;
using System.Text;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    internal void ValidateComputeShaderPath(string path)
    {
        ValidateAssetPath(path);
        if (!Path.GetExtension(path).Equals(ComputeShaderAsset.Extension, StringComparison.OrdinalIgnoreCase) ||
            ProjectAssetRules.IsStreamingAsset(Path.GetRelativePath(AssetsDirectory, path)))
            throw new ArgumentException("Choose a .compute source inside the project Assets folder, outside StreamingAssets.");
    }

    internal Guid WriteComputeShader(string path, string? importSource = null)
    {
        RequireWritable();
        ValidateComputeShaderPath(path);
        ProjectFiles.ValidateName(Path.GetFileName(path));
        ProjectFiles.Write(path, destination =>
        {
            if (importSource == null)
            {
                destination.Write(Encoding.UTF8.GetBytes(ComputeShaderAsset.StarterSource));
                return;
            }
            using var source = ProjectFiles.OpenRead(importSource);
            source.CopyTo(destination);
        });
        return RegisterNew(path, directory: false);
    }
}
