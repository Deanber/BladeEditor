using System.Buffers.Binary;
using System.Runtime.InteropServices;
using BladeEngine;
using BladeEngine.UI;

namespace BladeEditor.Projects;

internal static class AssetImages
{
    internal static bool IsMaterialImage(ProjectAsset asset) => asset.Kind == AssetKind.Image && SupportsMaterialImage(asset.FullPath);
    internal static bool SupportsMaterialImage(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff";

    internal static MaterialTextureData LoadMaterialImage(ProjectAsset asset, int maxSize)
    {
        var image = Decode(asset.FullPath, maxSize, 128 * 1024 * 1024, still: false);
        return new MaterialTextureData(image.Width, image.Height, image.Rgba);
    }

    internal static UiSprite LoadUiSprite(ProjectAsset asset, int size = 128)
    {
        if (asset.Kind != AssetKind.Image || asset.Size > 48 * 1024 * 1024)
            throw new IOException($"Cannot use '{asset.Name}' as a UI image.");
        var image = Decode(asset.FullPath, size, size * size * 4, still: false);
        var pixels = new uint[checked(image.Width * image.Height)];
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                int source = (y * image.Width + x) * 4;
                int destination = (image.Height - 1 - y) * image.Width + x;
                pixels[destination] = BinaryPrimitives.ReadUInt32LittleEndian(image.Rgba.AsSpan(source, 4));
            }
        }
        return new UiSprite { AssetId = asset.Id, Width = image.Width, Height = image.Height, Pixels = pixels };
    }

    internal static (int Width, int Height, bool HasAlpha) ReadHeader(string path)
    {
        try
        {
            var image = Decode(path, 0, 128 * 1024 * 1024, still: false);
            bool alpha = false;
            for (int i = 3; i < image.Rgba.Length && !alpha; i += 4) alpha = image.Rgba[i] < byte.MaxValue;
            return (image.Width, image.Height, alpha);
        }
        catch (IOException) { return (1, 1, false); }
    }

    internal static VirtualTextureImageSource Decode(string path, int maxSize, int byteLimit, bool still)
    {
        int status = DecodeImage(path, (uint)maxSize, (uint)byteLimit, still ? 1 : 0, out int width, out int height, out nint buffer);
        if (status < 0) throw new IOException($"Cannot decode image '{Path.GetFileName(path)}'.", Marshal.GetExceptionForHR(status));
        try
        {
            var bytes = new byte[checked(width * height * 4)];
            Marshal.Copy(buffer, bytes, 0, bytes.Length);
            return new(width, height, bytes);
        }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    [DllImport(NativeRenderHost.Library, EntryPoint = "BladeEditorApp_DecodeImage",
        CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int DecodeImage(string path, uint maxSide, uint byteLimit, int stillImage,
        out int width, out int height, out nint pixels);
}

/// <summary>Editor-only source pixels. Keep scene thumbnails and authored sprite metrics unchanged.</summary>
internal sealed class SceneUiSpriteCache(ProjectWorkspace workspace)
{
    private sealed record Entry(DateTime Stamp, UiTexture? Texture)
    {
        internal long LastUse;
    }
    private readonly Dictionary<(string Path, int Side), Entry> _entries = [];
    private long _use;
    private int _pixels;

    internal UiTexture? Resolve(Guid id, int side)
    {
        var asset = workspace.Project?.Assets.Find(id) ?? workspace.Packages.Find(id);
        if (asset is not { Kind: AssetKind.Image }) return null;
        var key = (asset.FullPath, side);
        DateTime stamp = File.GetLastWriteTimeUtc(asset.FullPath);
        if (!_entries.TryGetValue(key, out var entry) || entry.Stamp != stamp)
        {
            UiTexture? texture = null;
            try
            {
                var sprite = AssetImages.LoadUiSprite(asset, side);
                texture = new UiTexture(sprite.Width, sprite.Height, sprite.Pixels);
            }
            catch (IOException) { } // A missing or undecodable source retains its embedded fallback.
            _pixels -= entry?.Texture?.Pixels.Length ?? 0;
            _pixels += texture?.Pixels.Length ?? 0;
            _entries[key] = entry = new(stamp, texture);
        }
        entry.LastUse = ++_use;
        while (_entries.Count > 256 || _pixels > 16 * 1024 * 1024)
        {
            var oldest = _entries.MinBy(pair => pair.Value.LastUse);
            _pixels -= oldest.Value.Texture?.Pixels.Length ?? 0;
            _entries.Remove(oldest.Key);
        }
        return entry.Texture;
    }
}

internal sealed record VirtualTextureImageSource(int Width, int Height, byte[] Rgba)
{
    internal static VirtualTextureImageSource Decode(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var image = AssetImages.Decode(path, 0, 512 * 1024 * 1024, still: true);
        cancellation.ThrowIfCancellationRequested();
        return image;
    }
}
