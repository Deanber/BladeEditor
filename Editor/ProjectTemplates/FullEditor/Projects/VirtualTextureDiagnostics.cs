using System.Buffers.Binary;
using System.IO;
using System.Text;
using BladeEditor.Extensibility;

namespace BladeEditor.Projects;

internal sealed record VirtualTextureProjectSettings
{
    internal const uint Command = 0x31535456;
    public bool Enabled { get; init; }
    public uint PhysicalExtent { get; init; } = 136;
    public uint PoolSlices { get; init; } = 256;
    public uint FeedbackInterval { get; init; } = 2;
    public uint ReadPages { get; init; } = 16;
    public uint ReadKiB { get; init; } = 8192;
    public uint UploadPages { get; init; } = 8;
    public uint UploadKiB { get; init; } = 4096;

    internal static VirtualTextureProjectSettings Load(string projectDirectory)
    {
        string file = FilePath(projectDirectory);
        if (!File.Exists(file))
            return new();
        var settings = ProjectFiles.ReadJson<VirtualTextureProjectSettings>(file) ?? new();
        settings.Validate();
        return settings;
    }

    internal void Save(string projectDirectory)
    {
        Validate();
        string file = FilePath(projectDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        ProjectFiles.WriteJson(file, this, overwrite: true);
    }

    internal bool Apply(IEditorNativeServices native)
    {
        Validate();
        Span<uint> values = [1, Enabled ? 1u : 0u, PhysicalExtent, PoolSlices, 262144, 4096,
            FeedbackInterval, ReadPages, ReadKiB * 1024, UploadPages, UploadKiB * 1024, 0];
        Span<byte> bytes = stackalloc byte[values.Length * sizeof(uint)];
        for (int field = 0; field < values.Length; ++field)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[(field * sizeof(uint))..], values[field]);
        return native.Submit(Command, bytes);
    }

    private void Validate()
    {
        if (PhysicalExtent is < 6 or > 544 || PoolSlices is < 1 or > 2048 || FeedbackInterval is < 1 or > 60 ||
            ReadPages > 2048 || UploadPages > 2048 || ReadKiB > 262144 || UploadKiB > 262144)
            throw new ArgumentException("Use an extent of 6–544 texels, 1–2048 slices, a feedback interval of 1–60 frames, "
                + "and budgets of at most 2048 pages and 262144 KiB.");
    }

    private static string FilePath(string projectDirectory) =>
        Path.Combine(projectDirectory, "ProjectSettings", "VirtualTexture.json");
}

internal enum VirtualTexturePath : uint { Disabled, NoAssets, TailOnly, Streaming, Unavailable }
internal enum VirtualPageState : uint { Missing, PendingRead, Buffered, Uploading, Resident, Retiring }

internal readonly record struct VirtualTextureAssetInfo(ulong Id, ulong Generation, uint Width, uint Height,
    uint TileSize, uint Gutter, uint MipCount, uint PageCount, uint TailFirstMip, uint Encoding, bool TailReady)
{
    public override string ToString() => $"Texture {Id} · {Width} × {Height} · generation {Generation}";

    internal (uint X, uint Y) Grid(uint mip)
    {
        uint w = Math.Max(1u, Width >> (int)mip);
        uint h = Math.Max(1u, Height >> (int)mip);
        return ((w + TileSize - 1) / TileSize, (h + TileSize - 1) / TileSize);
    }
}

internal readonly record struct VirtualPageInfo(uint Index, VirtualPageState State, uint Slice);

internal sealed record VirtualTextureDiagnostics(VirtualTexturePath Path, ulong AssetId, ulong Generation,
    ulong Frame, ulong DeviceEpoch, ulong PoolBytes, ulong ResidentBytes, ulong PageTableBytes, ulong ReadBytes,
    ulong UploadBytes, ulong ReadbackBytes, ulong SkippedFeedback, ulong Evictions, ulong StaleFeedback,
    ulong StaleReads, ulong ReadFailures, ulong DroppedFeedback, uint Mip, uint PendingPages, uint ResidentPages,
    uint PinnedPages, uint RetiringSlices, uint ThrottledReads, uint ThrottledUploads, uint PoolPressure,
    uint DeferredSubmissions, VirtualTextureAssetInfo[] Assets, VirtualPageInfo[] Pages, string Reason)
{
    internal const uint QueryCommand = 0x31515456;
    internal const uint Event = 0x31445456;

    internal static bool Query(IEditorNativeServices native, ulong assetId, uint mip)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], mip);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], assetId);
        return native.Submit(QueryCommand, bytes);
    }

    internal static VirtualTextureDiagnostics? Parse(ReadOnlySpan<byte> bytes)
    {
        const int header = 184;
        const int assetBytes = 52;
        const int pageBytes = 12;
        if (bytes.Length < header || U32(bytes, 0) != 1 || U32(bytes, 4) > (uint)VirtualTexturePath.Unavailable)
            return null;
        uint assetCount = U32(bytes, 8), pageCount = U32(bytes, 12), reasonBytes = U32(bytes, 180);
        uint mip = U32(bytes, 144);
        if (assetCount > 2048 || pageCount > 8192 || reasonBytes > 2048 || mip > 15 ||
            header + (long)assetCount * assetBytes + (long)pageCount * pageBytes + reasonBytes != bytes.Length)
            return null;

        var assets = new VirtualTextureAssetInfo[assetCount];
        var pages = new VirtualPageInfo[pageCount];
        ulong id = U64(bytes, 16), generation = U64(bytes, 24);
        VirtualTextureAssetInfo selected = default;
        int pos = header;
        for (int i = 0; i < assets.Length; ++i, pos += assetBytes)
        {
            var asset = new VirtualTextureAssetInfo(U64(bytes, pos), U64(bytes, pos + 8),
                U32(bytes, pos + 16), U32(bytes, pos + 20), U32(bytes, pos + 24), U32(bytes, pos + 28),
                U32(bytes, pos + 32), U32(bytes, pos + 36), U32(bytes, pos + 40), U32(bytes, pos + 44),
                U32(bytes, pos + 48) != 0);
            if (asset.Id == 0 || asset.Generation == 0 || asset.Width is < 1 or > 32768 ||
                asset.Height is < 1 or > 32768 || asset.TileSize is < 4 or > 512 || asset.MipCount is < 1 or > 16 ||
                asset.TailFirstMip >= asset.MipCount || asset.Encoding > 2)
                return null;
            assets[i] = asset;
            if (asset.Id == id && asset.Generation == generation)
                selected = asset;
        }
        if (selected.Id == 0 && (assets.Length != 0 || pages.Length != 0 || id != 0 || generation != 0))
            return null;
        if (selected.Id != 0)
        {
            if (mip >= selected.MipCount)
                return null;
            var (x, y) = selected.Grid(mip);
            for (int i = 0; i < pages.Length; ++i, pos += pageBytes)
            {
                uint index = U32(bytes, pos), state = U32(bytes, pos + 4), slice = U32(bytes, pos + 8);
                if (index >= x * y || state is 0 or > (uint)VirtualPageState.Retiring ||
                    i != 0 && index <= pages[i - 1].Index)
                    return null;
                pages[i] = new(index, (VirtualPageState)state, slice);
            }
        }
        return new((VirtualTexturePath)U32(bytes, 4), id, generation,
            U64(bytes, 32), U64(bytes, 40), U64(bytes, 48), U64(bytes, 56), U64(bytes, 64),
            U64(bytes, 72), U64(bytes, 80), U64(bytes, 88), U64(bytes, 96), U64(bytes, 104),
            U64(bytes, 112), U64(bytes, 120), U64(bytes, 128), U64(bytes, 136), mip,
            U32(bytes, 148), U32(bytes, 152), U32(bytes, 156), U32(bytes, 160),
            U32(bytes, 164), U32(bytes, 168), U32(bytes, 172), U32(bytes, 176),
            assets, pages, Encoding.UTF8.GetString(bytes[pos..]));
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static ulong U64(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[offset..]);
}