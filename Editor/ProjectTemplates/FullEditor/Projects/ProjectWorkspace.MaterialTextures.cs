using System.IO;
using System.Runtime.InteropServices;
using BladeEngine;
using BladeEditor.TwoD;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    private readonly Dictionary<Guid, CachedMaterialImage> _materialImages = [];
    private readonly Dictionary<Guid, string> _materialImageErrors = [];
    private readonly Dictionary<Guid, CachedVirtualTail> _virtualTails = [];

    internal IEnumerable<ProjectAsset> MaterialVirtualTextures => (Project?.Assets.VirtualTextures ?? [])
        .Concat(Packages.VirtualTextures);

    internal IEnumerable<ProjectAsset> MaterialImages => (Project?.Assets.Items ?? []).Concat(Packages.Items)
        .Where(IsMaterialImage).OrderBy(asset => asset.RelativePath, ProjectFiles.PathComparer);

    internal string? MaterialImageError(Guid id) => _materialImageErrors.GetValueOrDefault(id);

    internal void ClearMaterialImageCache()
    {
        _materialImages.Clear();
        _materialImageErrors.Clear();
        _virtualTails.Clear();
    }

    internal void ResolveMaterialTextures(Material material)
    {
        foreach (var slot in Enum.GetValues<MaterialTextureSlot>())
        {
            var reference = material.GetTexture(slot);
            if (reference.AssetId == Guid.Empty) continue;
            if (reference.Sampling == MaterialTextureSampling.Virtual)
            {
                material.SetVirtualTextureSource(slot, ResolveVirtualTextureSource(slot, reference));
                continue;
            }
            material.SetTextureData(slot, ResolveMaterialImage(reference.AssetId));
        }
        if (material.Shader != null)
        {
            foreach (var property in material.Shader.Properties)
            {
                if (property.Kind != ShaderPropertyKind.Texture) continue;
                var reference = material.GetTexture(property.Name);
                if (reference.AssetId == Guid.Empty) continue;
                var pixels = reference.Sampling == MaterialTextureSampling.Regular ? ResolveMaterialImage(reference.AssetId) : null;
                material.SetTextureData(property.Name, pixels);
            }
        }
    }

    private MaterialVirtualTextureSource? ResolveVirtualTextureSource(MaterialTextureSlot slot, MaterialTextureReference reference)
    {
        try
        {
            var catalog = Project?.Assets.Find(reference.AssetId) != null ? Project.Assets : Packages;
            var asset = catalog.RequireVirtualTexture(reference.AssetId);
            var file = new FileInfo(asset.FullPath);
            if (!_virtualTails.TryGetValue(reference.AssetId, out var cached) ||
                !ProjectFiles.PathComparer.Equals(cached.Source.FullPath, file.FullName) ||
                cached.Size != file.Length || cached.Stamp != file.LastWriteTimeUtc)
            {
                using var input = ProjectFiles.OpenRead(file.FullName);
                var decoded = VirtualTextureImporter.ReadTail(input);
                var source = new MaterialVirtualTextureSource(reference.AssetId, file.FullName,
                    decoded.Encoding == VirtualTextureEncoding.Srgb ? TextureColorSpace.SRgb : TextureColorSpace.Linear,
                    decoded.Encoding == VirtualTextureEncoding.Normal, new MaterialTextureData(decoded.Width, decoded.Height, decoded.Rgba));
                cached = new(file.Length, file.LastWriteTimeUtc, source);
                _virtualTails[reference.AssetId] = cached;
            }
            return cached.Source.Matches(slot, reference) ? cached.Source : null;
        }
        catch (Exception failure) when (ProjectFiles.IsOperationError(failure))
        {
            _virtualTails.Remove(reference.AssetId);
            return null;
        }
    }

    private MaterialTextureData? ResolveMaterialImage(Guid id)
    {
        try
        {
            var catalog = Project?.Assets.Find(id) != null ? Project.Assets : Packages;
            var asset = catalog.Find(id);
            if (asset == null) throw new FileNotFoundException("Image asset is missing.");
            if (!IsMaterialImage(asset)) throw new InvalidDataException("Use a PNG, JPEG, BMP, GIF, or TIFF image from a regular asset folder.");

            // Only the full catalog resolver opens changed files. Aliases, stale paths,
            // and paths changed into reparse points cannot become texture inputs.
            var file = new FileInfo(asset.FullPath);
            long length = file.Length;
            DateTime timestamp = file.LastWriteTimeUtc;
            int maxSize = Math.Clamp(Texture2DImporter.ParseSettings(catalog.GetImporterSettingsJson(id)).MaxSize,
                1, MaterialTextureData.MaxDimension);
            if (_materialImages.TryGetValue(id, out var cached) && ProjectFiles.PathComparer.Equals(cached.Path, file.FullName) &&
                cached.Length == length && cached.Timestamp == timestamp && cached.MaxSize == maxSize &&
                cached.Pixels.TryGetTarget(out var loaded))
                return loaded;

            asset = catalog.RequireMaterialImage(id);
            if (!IsMaterialImage(asset)) throw new InvalidDataException("The image moved out of the regular asset folders.");
            file = new FileInfo(asset.FullPath);
            length = file.Length;
            timestamp = file.LastWriteTimeUtc;
            if (length > 128L * 1024 * 1024) throw new InvalidDataException("Material image files must be at most 128 MiB.");
            var pixels = AssetImages.LoadMaterialImage(asset, maxSize);
            _materialImages[id] = new(file.FullName, length, timestamp, maxSize, new(pixels));
            _materialImageErrors.Remove(id);
            return pixels;
        }
        catch (Exception error) when (ProjectFiles.IsOperationError(error) || error is COMException)
        {
            _materialImages.Remove(id);
            _materialImageErrors[id] = error.Message;
            return null;
        }
    }

    internal static bool IsMaterialImage(ProjectAsset asset) => AssetImages.IsMaterialImage(asset) &&
        !ProjectAssetRules.IsEditorOnly(asset.RelativePath) && !ProjectAssetRules.IsStreamingAsset(asset.RelativePath);

    private sealed record CachedMaterialImage(string Path, long Length, DateTime Timestamp, int MaxSize, WeakReference<MaterialTextureData> Pixels);
    private sealed record CachedVirtualTail(long Size, DateTime Stamp, MaterialVirtualTextureSource Source);
}
