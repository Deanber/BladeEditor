using System;

namespace BladeEngine.TwoD;

public enum TextureImportType
{
    Default = 0,
    NormalMap = 1,
    Sprite2DAndUI = 2,
    LinearMask = 3,
    Lightmap = 4,
    Cursor = 5
}

public enum TextureShape
{
    Texture2D = 0,
    Cube = 1
}

public enum TextureAlphaSource
{
    InputTextureAlpha = 0,
    FromGrayScale = 1,
    None = 2
}

public enum TextureNonPowerOf2
{
    None = 0,
    ToNearest = 1,
    ToLarger = 2,
    ToSmaller = 3
}

public enum TextureMipFilter
{
    BoxFilter = 0,
    KaiserFilter = 1
}

public enum TextureFilterMode
{
    Point = 0,
    Bilinear = 1,
    Trilinear = 2
}

public enum TextureWrapMode
{
    Repeat = 0,
    Clamp = 1,
    Mirror = 2,
    MirrorOnce = 3
}

public enum TextureCompression
{
    None = 0,
    LowQuality = 1,
    NormalQuality = 2,
    HighQuality = 3
}

public enum SpriteImportMode
{
    Single = 0,
    Multiple = 1
}

public enum SpriteMeshType
{
    FullRect = 0,
    Tight = 1
}

public enum SpriteSliceMode
{
    Single = 0,
    GridByCellCount = 1,
    GridByCellSize = 2
}

/// <summary>Unity-style 2D texture importer settings serialized into the asset's .meta file.</summary>
public sealed record Texture2DImportSettings(
    TextureImportType TextureType = TextureImportType.Default,
    TextureShape TextureShape = TextureShape.Texture2D,
    bool SRgb = true,
    TextureAlphaSource AlphaSource = TextureAlphaSource.InputTextureAlpha,
    bool AlphaIsTransparency = true,
    TextureNonPowerOf2 NonPowerOf2 = TextureNonPowerOf2.None,
    bool ReadWriteEnabled = false,
    bool StreamingMipMaps = false,
    bool GenerateMipMaps = true,
    TextureMipFilter MipMapFilter = TextureMipFilter.BoxFilter,
    TextureWrapMode WrapMode = TextureWrapMode.Repeat,
    TextureFilterMode FilterMode = TextureFilterMode.Bilinear,
    int AnisoLevel = 1,
    int MaxSize = 2048,
    TextureCompression Compression = TextureCompression.NormalQuality,
    SpriteImportMode SpriteMode = SpriteImportMode.Single,
    SpriteMeshType MeshType = SpriteMeshType.Tight,
    int ExtrudeEdges = 1,
    float PixelsPerUnit = 100f,
    float PivotX = 0.5f,
    float PivotY = 0.5f,
    SpriteSliceMode SliceMode = SpriteSliceMode.Single,
    int GridColumns = 1,
    int GridRows = 1,
    int CellWidth = 32,
    int CellHeight = 32);

/// <summary>Generated Texture2D sub-asset metadata produced by Texture2DImporter.</summary>
public sealed record Texture2DSubAsset(
    Guid AssetId,
    string Name,
    int Width,
    int Height,
    bool SRgb,
    bool HasAlpha,
    bool GenerateMipMaps,
    TextureFilterMode FilterMode,
    TextureWrapMode WrapMode,
    TextureCompression Compression);

/// <summary>Generated Sprite sub-asset metadata produced when TextureType is Sprite2DAndUI.</summary>
public sealed record SpriteSubAsset(
    Guid AssetId,
    string Name,
    int RectX,
    int RectY,
    int RectWidth,
    int RectHeight,
    float PixelsPerUnit,
    float PivotX,
    float PivotY);
