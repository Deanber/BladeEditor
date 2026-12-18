using System.IO;
using System.Threading;

namespace BladeEditor.Projects;

internal enum VirtualTextureEncoding : uint
{
    Linear = 0,
    Srgb = 1,
    Normal = 2
}

internal sealed record VirtualTextureImportOptions
{
    internal static VirtualTextureImportOptions Default { get; } = new();
    public int TileSize { get; init; } = 128;
    public int Gutter { get; init; } = 4;
    public VirtualTextureEncoding Encoding { get; init; } = VirtualTextureEncoding.Srgb;

    internal void Validate()
    {
        if (TileSize is < 4 or > 512 || (TileSize & (TileSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(TileSize), "Tile size must be a power of two between 4 and 512.");
        if (Gutter < 1 || Gutter > Math.Min(16, TileSize / 2))
            throw new ArgumentOutOfRangeException(nameof(Gutter), "Gutter must be between 1 and 16 texels and no wider than half the tile.");
        if (!Enum.IsDefined(Encoding))
            throw new ArgumentOutOfRangeException(nameof(Encoding));
    }
}

internal sealed record VirtualTextureImportResult(int Width, int Height, int MipCount, int TailFirstMip,
    int PageCount, long TailBytes, long FileBytes, int PreviewWidth, int PreviewHeight, byte[] PreviewRgba);
internal sealed record VirtualTextureTail(int Width, int Height, VirtualTextureEncoding Encoding, byte[] Rgba);

internal static class VirtualTextureImporter
{
    internal const string Extension = ".bevt";
    private const int HeaderBytes = 48;
    private const int MipDescriptorBytes = 16;
    private const int TexelBytes = 4;
    private const int MaxDimension = 32768;
    private const int MaxPreviewDimension = 128;
    private static readonly double[] SrgbToLinear = Enumerable.Range(0, 256).Select(value =>
    {
        double encoded = value / 255.0;
        return encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);
    }).ToArray();

    internal static int PixelBytes(int width, int height)
    {
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension)
            throw new InvalidDataException($"Texture dimensions must be between 1 and {MaxDimension}.");
        long required = (long)width * height * TexelBytes;
        if (required > Array.MaxLength)
            throw new InvalidDataException("The decoded image exceeds the Editor's RGBA8 buffer size.");
        return (int)required;
    }

    internal static VirtualTextureTail ReadTail(Stream input)
    {
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("BEVT"u8) || reader.ReadUInt32() != 1)
            throw new InvalidDataException("Unsupported virtual texture format.");
        uint width = reader.ReadUInt32(), height = reader.ReadUInt32(), tile = reader.ReadUInt32(), gutter = reader.ReadUInt32();
        uint encoding = reader.ReadUInt32(), mips = reader.ReadUInt32(), firstTail = reader.ReadUInt32(), pages = reader.ReadUInt32();
        ulong payload = reader.ReadUInt64();
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension ||
            tile is < 4 or > 512 || (tile & (tile - 1)) != 0 || gutter < 1 || gutter > Math.Min(16u, tile / 2) ||
            encoding > (uint)VirtualTextureEncoding.Normal ||
            mips != 32 - System.Numerics.BitOperations.LeadingZeroCount(Math.Max(width, height)) ||
            firstTail >= mips || payload != HeaderBytes + MipDescriptorBytes * mips)
            throw new InvalidDataException("Invalid virtual texture layout.");

        uint tailWidth = 0, tailHeight = 0;
        long tailPage = 0, page = 0;
        for (uint mip = 0; mip < mips; ++mip)
        {
            uint tilesX = (width + tile - 1) / tile, tilesY = (height + tile - 1) / tile;
            if (reader.ReadUInt32() != width || reader.ReadUInt32() != height ||
                reader.ReadUInt32() != tilesX || reader.ReadUInt32() != tilesY)
                throw new InvalidDataException("Invalid virtual texture mip index.");
            if (tailWidth == 0 && tilesX == 1 && tilesY == 1)
            {
                if (mip != firstTail) throw new InvalidDataException("Invalid virtual texture mip tail.");
                (tailWidth, tailHeight, tailPage) = (width, height, page);
            }
            page += tilesX * (long)tilesY;
            (width, height) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
        }

        int rowBytes = checked((int)((tile + 2 * gutter) * TexelBytes));
        int pageBytes = rowBytes * (int)(tile + 2 * gutter);
        if (pages != page || tailWidth == 0 || input.Length != (long)payload + page * pageBytes)
            throw new InvalidDataException("Invalid virtual texture file length.");
        int logicalRowBytes = checked((int)(tailWidth * TexelBytes));
        var pixels = new byte[logicalRowBytes * (int)tailHeight];
        var physical = new byte[pageBytes];
        input.Position = (long)payload + tailPage * pageBytes;
        input.ReadExactly(physical);
        int interior = (int)gutter * (rowBytes + TexelBytes);
        for (int row = 0; row < tailHeight; ++row)
            physical.AsSpan(interior + rowBytes * row, logicalRowBytes).CopyTo(pixels.AsSpan(row * logicalRowBytes));
        return new((int)tailWidth, (int)tailHeight, (VirtualTextureEncoding)encoding, pixels);
    }

    internal static VirtualTextureImportResult Write(Stream output, int width, int height, byte[] rgba,
        VirtualTextureImportOptions options, CancellationToken cancellation = default)
    {
        options.Validate();
        if (rgba.Length != PixelBytes(width, height))
            throw new ArgumentException("The image must contain four bytes per pixel.", nameof(rgba));
        cancellation.ThrowIfCancellationRequested();

        var mips = new List<Mip>();
        int pageCount = 0;
        int tailFirstMip = -1;
        for (int mipWidth = width, mipHeight = height; ;)
        {
            var mip = new Mip(mipWidth, mipHeight, options.TileSize);
            if (tailFirstMip < 0 && mip.TilesX == 1 && mip.TilesY == 1)
                tailFirstMip = mips.Count;
            mips.Add(mip);
            pageCount = checked(pageCount + mip.TilesX * mip.TilesY);
            if (mipWidth == 1 && mipHeight == 1)
                break;
            mipWidth = Math.Max(1, mipWidth / 2);
            mipHeight = Math.Max(1, mipHeight / 2);
        }

        int pageExtent = options.TileSize + 2 * options.Gutter;
        int pageBytes = pageExtent * pageExtent * TexelBytes;
        int payloadOffset = HeaderBytes + MipDescriptorBytes * mips.Count;
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("BEVT"u8);
        writer.Write(1u);
        writer.Write((uint)width);
        writer.Write((uint)height);
        writer.Write((uint)options.TileSize);
        writer.Write((uint)options.Gutter);
        writer.Write((uint)options.Encoding);
        writer.Write((uint)mips.Count);
        writer.Write((uint)tailFirstMip);
        writer.Write((uint)pageCount);
        writer.Write((ulong)payloadOffset);
        foreach (var mip in mips)
        {
            writer.Write((uint)mip.Width);
            writer.Write((uint)mip.Height);
            writer.Write((uint)mip.TilesX);
            writer.Write((uint)mip.TilesY);
        }

        var page = new byte[pageBytes];
        int previewWidth = 0;
        int previewHeight = 0;
        byte[] preview = [];
        byte[] pixels = rgba;
        for (int level = 0; level < mips.Count; level++)
        {
            Mip mip = mips[level];
            if (level > 0)
                pixels = Downsample(pixels, mips[level - 1], mip, options.Encoding, cancellation);
            if (previewWidth == 0 && level >= tailFirstMip && Math.Max(mip.Width, mip.Height) <= MaxPreviewDimension)
            {
                previewWidth = mip.Width;
                previewHeight = mip.Height;
                preview = pixels;
            }
            for (int y = 0; y < mip.TilesY; y++)
                for (int x = 0; x < mip.TilesX; x++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    CopyTile(pixels, mip, options, x, y, pageExtent, page);
                    writer.Write(page);
                }
        }

        return new VirtualTextureImportResult(width, height, mips.Count, tailFirstMip, pageCount,
            (long)(mips.Count - tailFirstMip) * pageBytes, payloadOffset + (long)pageCount * pageBytes,
            previewWidth, previewHeight, preview);
    }

    private static void CopyTile(ReadOnlySpan<byte> rgba, Mip mip, VirtualTextureImportOptions options,
        int tileX, int tileY, int pageExtent, Span<byte> page)
    {
        int firstX = tileX * options.TileSize - options.Gutter;
        int firstY = tileY * options.TileSize - options.Gutter;
        int left = Math.Max(0, -firstX);
        int interior = Math.Min(pageExtent, mip.Width - firstX) - left;
        int sourceX = Math.Max(0, firstX);
        for (int row = 0; row < pageExtent; row++)
        {
            int sourceY = Math.Clamp(firstY + row, 0, mip.Height - 1);
            var source = rgba.Slice(sourceY * mip.Width * TexelBytes, mip.Width * TexelBytes);
            var target = page.Slice(row * pageExtent * TexelBytes, pageExtent * TexelBytes);
            for (int i = 0; i < left; i++)
                source[..TexelBytes].CopyTo(target[(i * TexelBytes)..]);
            source.Slice(sourceX * TexelBytes, interior * TexelBytes).CopyTo(target[(left * TexelBytes)..]);
            for (int i = left + interior; i < pageExtent; i++)
                source[^TexelBytes..].CopyTo(target[(i * TexelBytes)..]);
        }
    }

    private static byte[] Downsample(byte[] rgba, Mip source, Mip target, VirtualTextureEncoding encoding, CancellationToken cancellation)
    {
        var reduced = new byte[PixelBytes(target.Width, target.Height)];
        var xFilters = new Area[target.Width];
        for (int x = 0; x < xFilters.Length; x++)
            xFilters[x] = new Area(x, source.Width, target.Width);
        double area = (double)source.Width * source.Height;
        for (int y = 0; y < target.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            var rows = new Area(y, source.Height, target.Height);
            for (int x = 0; x < target.Width; x++)
            {
                Area columns = xFilters[x];
                double red = 0;
                double green = 0;
                double blue = 0;
                double alpha = 0;
                for (int row = rows.First; row <= rows.Last; row++)
                    for (int column = columns.First; column <= columns.Last; column++)
                    {
                        int offset = (row * source.Width + column) * TexelBytes;
                        double weight = rows.Coverage(row) * columns.Coverage(column);
                        red += weight * Decode(rgba[offset], encoding);
                        green += weight * Decode(rgba[offset + 1], encoding);
                        blue += weight * Decode(rgba[offset + 2], encoding);
                        alpha += weight * rgba[offset + 3];
                    }

                if (encoding == VirtualTextureEncoding.Normal)
                {
                    double length = Math.Sqrt(red * red + green * green + blue * blue);
                    // Near-opposed normals can leave a quantization residual in the channels centered on 128.
                    if (length <= area * 2.0 / 255.0)
                    {
                        red = green = 0;
                        blue = 1;
                    }
                    else
                    {
                        red /= length;
                        green /= length;
                        blue /= length;
                    }
                }
                else
                {
                    red /= area;
                    green /= area;
                    blue /= area;
                }

                int destination = (y * target.Width + x) * TexelBytes;
                reduced[destination] = Encode(red, encoding);
                reduced[destination + 1] = Encode(green, encoding);
                reduced[destination + 2] = Encode(blue, encoding);
                reduced[destination + 3] = RoundByte(alpha / area);
            }
        }
        return reduced;
    }

    private static double Decode(byte value, VirtualTextureEncoding encoding) => encoding switch
    {
        VirtualTextureEncoding.Srgb => SrgbToLinear[value],
        VirtualTextureEncoding.Normal => 2.0 * value / 255.0 - 1.0,
        _ => value
    };

    private static byte Encode(double value, VirtualTextureEncoding encoding) => encoding switch
    {
        VirtualTextureEncoding.Srgb => RoundByte(255 * (value <= 0.0031308 ? 12.92 * value : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055)),
        VirtualTextureEncoding.Normal => RoundByte(255 * (0.5 * value + 0.5)),
        _ => RoundByte(value)
    };

    private static byte RoundByte(double value) => (byte)Math.Clamp(Math.Floor(value + 0.5), 0, 255);

    private readonly record struct Mip(int Width, int Height, int TileSize)
    {
        internal int TilesX => (Width + TileSize - 1) / TileSize;
        internal int TilesY => (Height + TileSize - 1) / TileSize;
    }

    // A target texel spans [begin, end) in units of 1 / targetDimension source texels.
    // This covers all source texels in odd dimensions while retaining floor-halving mip dimensions.
    private readonly record struct Area(int Index, int SourceDimension, int TargetDimension)
    {
        private int Begin => Index * SourceDimension;
        private int End => (Index + 1) * SourceDimension;
        internal int First => Begin / TargetDimension;
        internal int Last => (End - 1) / TargetDimension;
        internal int Coverage(int texel) => Math.Min(End, (texel + 1) * TargetDimension) - Math.Max(Begin, texel * TargetDimension);
    }
}
