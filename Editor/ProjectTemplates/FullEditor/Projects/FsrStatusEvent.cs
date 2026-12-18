using System.Buffers.Binary;
using System.Text;
using BladeEngine.Rendering;

namespace BladeEditor.Projects;

internal readonly record struct FsrViewportStatus(RenderPipelineFsrMode RequestedQuality, string Backend, string ResolvePath,
    string? ProviderVersion, (uint Width, uint Height) RenderSize, (uint Width, uint Height) OutputSize, string? Detail);

internal readonly record struct FsrStatusEvent(uint? SupportedModes, FsrViewportStatus Viewport)
{
    internal const uint Message = 229;
    private const int PayloadSize = 152;

    internal static bool TryRead(ReadOnlySpan<byte> bytes, ulong binding, out FsrStatusEvent result)
    {
        result = default;
        if (bytes.Length != PayloadSize || UInt(bytes, 0) != 1 || binding == 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]) != binding)
            return false;

        string? backend = UInt(bytes, 4) switch
        {
            0 => "Direct3D 11",
            1 => "Direct3D 12",
            2 => "Vulkan",
            _ => null
        };
        uint path = UInt(bytes, 20);
        string? resolve = path switch
        {
            0 => "Compatibility",
            1 => "FSR",
            2 => "Native TAA",
            3 => "Spatial upscale",
            4 => "Temporal resolve off",
            _ => null
        };
        var mode = (RenderPipelineFsrMode)UInt(bytes, 16);
        if (backend == null || resolve == null || !Enum.IsDefined(mode)) return false;

        uint status = UInt(bytes, 24);
        uint modes = UInt(bytes, 28);
        string? provider = path == 1 ? Utf8Name(bytes[56..]) : null;
        if (path == 1 && (status != 0 || string.IsNullOrWhiteSpace(provider))) return false;

        var viewport = new FsrViewportStatus(mode, backend, resolve, provider,
            (UInt(bytes, 32), UInt(bytes, 36)), (UInt(bytes, 40), UInt(bytes, 44)),
            DescribeReason(status, mode, UInt(bytes, 48), UInt(bytes, 52)));
        result = new(modes == uint.MaxValue ? null : modes, viewport);
        return true;
    }

    private static string? DescribeReason(uint status, RenderPipelineFsrMode mode, uint sdk, uint native)
    {
        string? reason = status switch
        {
            0 => null,
            1 when mode == RenderPipelineFsrMode.Off => null,
            1 => "FSR is disabled for this rendering path.",
            2 => "The renderer backend does not support FSR.",
            3 => "The AMD FSR SDK files are missing.",
            4 => "The AMD FSR SDK files could not be loaded or have an incompatible version.",
            5 => "The FSR parameters or input resources are invalid for this view.",
            6 => "The AMD FSR SDK found no provider on this device.",
            7 => "The AMD FSR provider does not support the selected mode.",
            8 => "The FSR context could not be created for this view.",
            9 => "FSR dispatch failed for this view.",
            10 => "FSR is waiting for GPU work to complete.",
            11 => "The BladeFSR plugin is missing.",
            12 => "The BladeFSR plugin could not be loaded or has an incompatible version or architecture.",
            13 => "The AMD FSR SDK does not support this device.",
            14 => "This camera or viewport configuration does not support FSR.",
            15 => "The renderer could not prepare the resources required by FSR.",
            _ => $"FSR returned status {status}."
        };
        if (sdk != 0) reason += $" (SDK code {sdk})";
        if (native != 0) reason += $" (Native code {native})";
        return reason;
    }

    private static string Utf8Name(ReadOnlySpan<byte> bytes)
    {
        int end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end >= 0 ? bytes[..end] : bytes);
    }

    private static uint UInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
}
