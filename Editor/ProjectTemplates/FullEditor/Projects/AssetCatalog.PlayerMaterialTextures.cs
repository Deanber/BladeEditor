using System.IO;
using System.Runtime.InteropServices;
using BladeEditor.TwoD;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    internal IEnumerable<Guid> ReadAuthoredMaterialImageReferences(Guid id)
    {
        var asset = Require(id);
        if (asset.Kind == AssetKind.Material) return ReadMaterialAssetImageReferences(asset);
        if (asset.Kind is not (AssetKind.Scene or AssetKind.Prefab)) return [];
        using var stream = ProjectFiles.OpenRead(asset.FullPath);
        return SceneTransfer.ReadMaterialTextureReferences(stream, OpenSceneResource);

        Stream OpenSceneResource(string name)
        {
            if (!asset.IsBuiltIn) return ProjectFiles.OpenRead(SceneResourcePath(name));

            var package = asset;
            while (package.ParentId != Guid.Empty) package = Require(package.ParentId);
            string path = Path.Combine(package.FullPath, "Resources", "SceneData", name);
            ValidateAssetPath(path);
            return ProjectFiles.OpenRead(path);
        }
    }
}

internal static class PlayerMaterialTextureCooker
{
    internal static int Cook(string projectDirectory, string packageDirectory, IProgress<string> log, CancellationToken cancellation,
        IReadOnlySet<Guid>? selectedImages = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var project = new AssetCatalog(Path.Combine(projectDirectory, "Assets"));
        project.Refresh();
        var packages = new AssetCatalog(Path.Combine(AppContext.BaseDirectory, "Packages"), builtIn: true);
        packages.SetPackageRoots(SourcePackages.Roots(projectDirectory));
        var packageReferences = selectedImages ?? ReferencedPackageImages(project, packages, log, cancellation);
        var images = project.Items.Where(a => selectedImages == null || selectedImages.Contains(a.Id))
            .Concat(packages.Items.Where(asset => packageReferences.Contains(asset.Id)))
            .DistinctBy(asset => asset.Id).Where(ProjectWorkspace.IsMaterialImage).OrderBy(asset => asset.Id).ToArray();
        if (images.Length == 0) return 0;

        string destination = Path.Combine(packageDirectory, CookedMaterialTextures.DirectoryName);
        string staged = ProjectFiles.TemporaryPath(packageDirectory);
        Directory.CreateDirectory(staged);
        int count = 0;
        try
        {
            foreach (var candidate in images)
            {
                cancellation.ThrowIfCancellationRequested();
                var catalog = candidate.IsBuiltIn ? packages : project;
                MaterialTextureData image;
                try
                {
                    var asset = catalog.RequireMaterialImage(candidate.Id);
                    if (!ProjectWorkspace.IsMaterialImage(asset) || asset.Size > 128L * 1024 * 1024)
                        throw new InvalidDataException("Ordinary material images must be in regular asset folders and at most 128 MiB.");
                    var settings = Texture2DImporter.ParseSettings(catalog.GetImporterSettingsJson(asset.Id));
                    int maxSize = Math.Clamp(settings.MaxSize, 1, MaterialTextureData.MaxDimension);
                    image = AssetImages.LoadMaterialImage(asset, maxSize);
                }
                catch (Exception error) when (ProjectFiles.IsOperationError(error) || error is COMException)
                {
                    log.Report($"Could not cook material image '{candidate.RelativePath}'. {error.Message}");
                    continue;
                }

                string file = Path.Combine(staged, CookedMaterialTextures.FileName(candidate.Id));
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                CookedMaterialTextures.Write(output, image);
                count++;
            }

            cancellation.ThrowIfCancellationRequested();
            if (count > 0) Directory.Move(staged, destination);
            return count;
        }
        finally
        {
            if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true);
        }
    }

    private static HashSet<Guid> ReferencedPackageImages(AssetCatalog project, AssetCatalog packages, IProgress<string> log,
        CancellationToken cancellation)
    {
        var packageImages = packages.Items.Where(ProjectWorkspace.IsMaterialImage).Select(asset => asset.Id).ToHashSet();
        var references = new HashSet<Guid>();
        if (packageImages.Count == 0) return references;
        foreach (var catalog in new[] { project, packages })
            foreach (var asset in catalog.Items)
            {
                cancellation.ThrowIfCancellationRequested();
                if (asset.Kind is not (AssetKind.Scene or AssetKind.Prefab or AssetKind.Material) ||
                    ProjectAssetRules.IsEditorOnly(asset.RelativePath) || ProjectAssetRules.IsStreamingAsset(asset.RelativePath)) continue;
                try
                {
                    foreach (Guid id in catalog.ReadAuthoredMaterialImageReferences(asset.Id))
                        if (packageImages.Contains(id)) references.Add(id);
                }
                catch (Exception error) when (ProjectFiles.IsOperationError(error))
                {
                    log.Report($"Could not read material dependencies from '{asset.RelativePath}'. {error.Message}");
                }
            }
        return references;
    }
}
