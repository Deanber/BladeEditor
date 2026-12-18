using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BladeEditor.Extensibility;
using BladeEngine.TwoD;

namespace BladeEditor.TwoD;

/// <summary>
/// Imports 2D image files (PNG/JPEG/BMP/GIF/TIFF/WEBP) as Engine Image assets,
/// generating a Texture2D sub-asset and optional Sprite sub-assets.
/// </summary>
public sealed class Texture2DImporter : IAssetImporter
{
    private readonly Func<string, (int Width, int Height, bool HasAlpha)> _readImageHeader;

    public Texture2DImporter(Func<string, (int Width, int Height, bool HasAlpha)> readImageHeader) =>
        _readImageHeader = readImageHeader ?? throw new ArgumentNullException(nameof(readImageHeader));

    public const string Id = "dev.blade.2d.texture2d";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] SupportedExtensions =
        [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp"];

    public string ImporterId => Id;
    public IReadOnlyList<string> Extensions => SupportedExtensions;
    public ImportedAssetKind Kind => ImportedAssetKind.Image;

    public static Texture2DImportSettings ParseSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Texture2DImportSettings();
        try
        {
            return JsonSerializer.Deserialize<Texture2DImportSettings>(json, JsonOptions) ?? new Texture2DImportSettings();
        }
        catch (JsonException)
        {
            return new Texture2DImportSettings();
        }
    }

    public static string SerializeSettings(Texture2DImportSettings settings) =>
        JsonSerializer.Serialize(settings, JsonOptions);

    // Ordinary textures have a single identity independent of their pixels.
    // Sprite slicing can depend on image dimensions and uses the full importer.
    internal static bool TryGetTextureIdentity(string path, string? json,
        out (string Key, string Type) texture, out string? defaults)
    {
        var settings = ParseSettings(json);
        texture = TextureIdentity(Path.GetFileNameWithoutExtension(path));
        defaults = string.IsNullOrWhiteSpace(json) ? SerializeSettings(settings) : null;
        return settings.TextureType != TextureImportType.Sprite2DAndUI;
    }

    private static (string Key, string Type) TextureIdentity(string name) =>
        ($"Texture2D:{name}", "BladeEngine.TwoD.Texture2D");

    public void Import(AssetImportContext context)
    {
        var settings = ParseSettings(context.ImporterSettingsJson);
        if (string.IsNullOrWhiteSpace(context.ImporterSettingsJson))
            context.UpdatedSettingsJson = SerializeSettings(settings);

        (int width, int height, bool hasAlpha) = _readImageHeader(context.AssetPath);
        int clampedWidth = Math.Clamp(width, 1, settings.MaxSize);
        int clampedHeight = Math.Clamp(height, 1, settings.MaxSize);
        bool srgb = settings.TextureType is TextureImportType.Default or TextureImportType.Sprite2DAndUI && settings.SRgb;

        string baseName = Path.GetFileNameWithoutExtension(context.AssetPath);
        var texture2D = new Texture2DSubAsset(
            context.AssetId,
            baseName,
            clampedWidth,
            clampedHeight,
            srgb,
            hasAlpha && settings.AlphaSource != TextureAlphaSource.None,
            settings.GenerateMipMaps,
            settings.FilterMode,
            settings.WrapMode,
            settings.Compression);
        var identity = TextureIdentity(baseName);
        context.AddSubAsset(identity.Key, baseName, identity.Type, texture2D);

        if (settings.TextureType == TextureImportType.Sprite2DAndUI)
            GenerateSprites(context, baseName, clampedWidth, clampedHeight, settings);
    }

    private static void GenerateSprites(AssetImportContext context, string baseName, int width, int height,
        Texture2DImportSettings settings)
    {
        float ppu = Math.Max(1f, settings.PixelsPerUnit);
        if (settings.SpriteMode == SpriteImportMode.Single || settings.SliceMode == SpriteSliceMode.Single)
        {
            var sprite = new SpriteSubAsset(context.AssetId, baseName, 0, 0, width, height, ppu, settings.PivotX, settings.PivotY);
            context.AddSubAsset($"Sprite:{baseName}", baseName, "BladeEngine.TwoD.Sprite", sprite);
            return;
        }

        int cols = settings.SliceMode == SpriteSliceMode.GridByCellCount
            ? Math.Clamp(settings.GridColumns, 1, 256)
            : Math.Max(1, width / Math.Max(1, settings.CellWidth));
        int rows = settings.SliceMode == SpriteSliceMode.GridByCellCount
            ? Math.Clamp(settings.GridRows, 1, 256)
            : Math.Max(1, height / Math.Max(1, settings.CellHeight));

        int cellW = settings.SliceMode == SpriteSliceMode.GridByCellCount ? Math.Max(1, width / cols) : Math.Max(1, settings.CellWidth);
        int cellH = settings.SliceMode == SpriteSliceMode.GridByCellCount ? Math.Max(1, height / rows) : Math.Max(1, settings.CellHeight);

        int index = 0;
        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                int x = col * cellW;
                int y = row * cellH;
                if (x >= width || y >= height) continue;
                int w = Math.Min(cellW, width - x);
                int h = Math.Min(cellH, height - y);
                string spriteName = $"{baseName}_{index++}";
                var sprite = new SpriteSubAsset(context.AssetId, spriteName, x, y, w, h, ppu, settings.PivotX, settings.PivotY);
                context.AddSubAsset($"Sprite:{spriteName}", spriteName, "BladeEngine.TwoD.Sprite", sprite);
            }
        }
    }

}
