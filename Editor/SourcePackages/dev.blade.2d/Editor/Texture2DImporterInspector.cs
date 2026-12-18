using System;
using BladeEditor.Extensibility;
using BladeEngine.TwoD;

namespace BladeEditor.TwoD;

/// <summary>Unity-style Texture Importer Inspector owned by the dev.blade.2d package.</summary>
public sealed class Texture2DImporterInspector : IAssetImporterInspector
{
    public string ImporterId => Texture2DImporter.Id;

    public void Draw(AssetInspectorContext context)
    {
        var fields = context.Fields;
        var saved = Texture2DImporter.ParseSettings(context.ReadSettingsJson());
        var staged = saved;
        IInspectorFields? subGroup = null;

        fields.Header("Texture2D Import Settings (dev.blade.2d)");
        fields.ImagePreview(context.AssetPath, maxHeight: 150);

        fields.Choice("Texture Type", Enum.GetValues<TextureImportType>(), () => staged.TextureType, value =>
        {
            bool srgb = value is TextureImportType.Default or TextureImportType.Sprite2DAndUI;
            staged = staged with { TextureType = value, SRgb = srgb };
            ApplyAndRefresh();
        });
        fields.Choice("Texture Shape", Enum.GetValues<TextureShape>(), () => staged.TextureShape, value =>
        {
            staged = staged with { TextureShape = value };
            ApplyAndRefresh();
        });

        var colorAlpha = fields.Group("Color & Alpha", expanded: true);
        colorAlpha.Toggle("sRGB (Color Texture)", () => staged.SRgb, value => staged = staged with { SRgb = value });
        colorAlpha.Choice("Alpha Source", Enum.GetValues<TextureAlphaSource>(), () => staged.AlphaSource,
            value => staged = staged with { AlphaSource = value });
        colorAlpha.Toggle("Alpha Is Transparency", () => staged.AlphaIsTransparency,
            value => staged = staged with { AlphaIsTransparency = value });

        if (staged.TextureType == TextureImportType.Sprite2DAndUI)
        {
            var sprite = fields.Group("Sprite (2D and UI)", expanded: true);
            sprite.Choice("Sprite Mode", Enum.GetValues<SpriteImportMode>(), () => staged.SpriteMode, value =>
            {
                var slice = value == SpriteImportMode.Single ? SpriteSliceMode.Single :
                    staged.SliceMode == SpriteSliceMode.Single ? SpriteSliceMode.GridByCellCount : staged.SliceMode;
                staged = staged with { SpriteMode = value, SliceMode = slice };
                ApplyAndRefresh();
            });
            sprite.Number("Pixels Per Unit", () => staged.PixelsPerUnit, value =>
            {
                if (!double.IsFinite(value) || value < 1) return false;
                staged = staged with { PixelsPerUnit = (float)value };
                return true;
            }, "Enter a value >= 1.");
            sprite.Choice("Mesh Type", Enum.GetValues<SpriteMeshType>(), () => staged.MeshType,
                value => staged = staged with { MeshType = value });
            sprite.Slider("Extrude Edges", 0, 32, () => staged.ExtrudeEdges,
                value => staged = staged with { ExtrudeEdges = (int)value }, wholeNumbers: true);
            sprite.Vector2("Pivot", () => (staged.PivotX, staged.PivotY),
                value => staged = staged with { PivotX = Math.Clamp(value.X, 0f, 1f), PivotY = Math.Clamp(value.Y, 0f, 1f) });

            if (staged.SpriteMode == SpriteImportMode.Multiple)
            {
                sprite.Choice("Slice Mode", [SpriteSliceMode.GridByCellCount, SpriteSliceMode.GridByCellSize],
                    () => staged.SliceMode == SpriteSliceMode.Single ? SpriteSliceMode.GridByCellCount : staged.SliceMode,
                    value =>
                    {
                        staged = staged with { SliceMode = value };
                        ApplyAndRefresh();
                    });
                if (staged.SliceMode == SpriteSliceMode.GridByCellCount)
                {
                    sprite.Number("Grid Columns", () => staged.GridColumns, value =>
                    {
                        if (!double.IsFinite(value) || value < 1 || value > 256) return false;
                        staged = staged with { GridColumns = (int)value };
                        return true;
                    }, "Enter 1 to 256.");
                    sprite.Number("Grid Rows", () => staged.GridRows, value =>
                    {
                        if (!double.IsFinite(value) || value < 1 || value > 256) return false;
                        staged = staged with { GridRows = (int)value };
                        return true;
                    }, "Enter 1 to 256.");
                }
                else if (staged.SliceMode == SpriteSliceMode.GridByCellSize)
                {
                    sprite.Number("Cell Width", () => staged.CellWidth, value =>
                    {
                        if (!double.IsFinite(value) || value < 1) return false;
                        staged = staged with { CellWidth = (int)value };
                        return true;
                    }, "Enter >= 1.");
                    sprite.Number("Cell Height", () => staged.CellHeight, value =>
                    {
                        if (!double.IsFinite(value) || value < 1) return false;
                        staged = staged with { CellHeight = (int)value };
                        return true;
                    }, "Enter >= 1.");
                }
            }
        }

        var advanced = fields.Group("Advanced", expanded: false);
        advanced.Choice("Non-Power of 2", Enum.GetValues<TextureNonPowerOf2>(), () => staged.NonPowerOf2,
            value => staged = staged with { NonPowerOf2 = value });
        advanced.Toggle("Read/Write Enabled", () => staged.ReadWriteEnabled,
            value => staged = staged with { ReadWriteEnabled = value });
        advanced.Toggle("Streaming MipMaps", () => staged.StreamingMipMaps,
            value => staged = staged with { StreamingMipMaps = value });
        advanced.Toggle("Generate Mip Maps", () => staged.GenerateMipMaps,
            value => staged = staged with { GenerateMipMaps = value });
        advanced.Choice("Mip Map Filter", Enum.GetValues<TextureMipFilter>(), () => staged.MipMapFilter,
            value => staged = staged with { MipMapFilter = value });

        var sampling = fields.Group("Filtering & Wrapping", expanded: true);
        sampling.Choice("Wrap Mode", Enum.GetValues<TextureWrapMode>(), () => staged.WrapMode,
            value => staged = staged with { WrapMode = value });
        sampling.Choice("Filter Mode", Enum.GetValues<TextureFilterMode>(), () => staged.FilterMode,
            value => staged = staged with { FilterMode = value });
        sampling.Slider("Aniso Level", 0, 16, () => staged.AnisoLevel,
            value => staged = staged with { AnisoLevel = (int)value }, wholeNumbers: true);

        var platform = fields.Group("Platform & Compression", expanded: true);
        int[] maxSizes = [32, 64, 128, 256, 512, 1024, 2048, 4096, 8192];
        platform.Choice("Max Size", maxSizes, () => Array.IndexOf(maxSizes, staged.MaxSize) >= 0 ? staged.MaxSize : 2048,
            value => staged = staged with { MaxSize = value });
        platform.Choice("Compression", Enum.GetValues<TextureCompression>(), () => staged.Compression,
            value => staged = staged with { Compression = value });

        fields.Button("Changes", "Apply & Reimport", ApplyAndRefresh);
        fields.Button("Changes", "Revert", () =>
        {
            staged = Texture2DImporter.ParseSettings(context.ReadSettingsJson());
            fields.RefreshValues();
        });

        subGroup = fields.Group("Generated Sub-Assets", expanded: true);
        RefreshSubAssets();

        void ApplyAndRefresh()
        {
            context.WriteSettingsJsonAndReimport(Texture2DImporter.SerializeSettings(staged));
            saved = staged;
            RefreshSubAssets();
            fields.RefreshValues();
        }

        void RefreshSubAssets()
        {
            if (subGroup == null) return;
            subGroup.Clear();
            var result = context.GetImportResult();
            if (result == null)
            {
                subGroup.Message("Not imported yet.");
                return;
            }
            var metaSubAssets = context.GetSubAssets();
            subGroup.ReadOnlyText("Importer", result.ImporterId);
            subGroup.ReadOnlyText("Asset Category", result.Category.ToString());
            foreach (var sub in result.SubAssets)
            {
                ulong localId = 0;
                foreach (var entry in metaSubAssets)
                {
                    if (string.Equals(entry.Key, sub.StableKey, StringComparison.Ordinal))
                    {
                        localId = entry.LocalId;
                        break;
                    }
                }
                string summary = sub.Payload switch
                {
                    Texture2DSubAsset tex => $"Texture2D ({tex.Width}×{tex.Height}, {(tex.SRgb ? "sRGB" : "Linear")}, {tex.FilterMode}, ID:{localId})",
                    SpriteSubAsset sp => $"Sprite ({sp.RectX},{sp.RectY} {sp.RectWidth}×{sp.RectHeight}, PPU {sp.PixelsPerUnit}, ID:{localId})",
                    _ => $"{sub.Type} (ID:{localId})"
                };
                subGroup.ReadOnlyText(sub.Name, summary);
            }
        }
    }
}
