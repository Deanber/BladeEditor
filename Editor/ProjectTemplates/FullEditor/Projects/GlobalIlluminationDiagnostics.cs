using System.Buffers.Binary;

namespace BladeEditor.Projects;

internal enum GlobalIlluminationPath : uint { Disabled, WorldCache, Hybrid }

internal enum GlobalIlluminationPathReason : uint
{
    None, ProjectDisabled, UnsupportedBackend, MissingInputs, ResourceFailure, Warming, MissingMotion
}

[Flags]
internal enum GlobalIlluminationHistoryReset : uint
{
    None = 0, Configuration = 1, Origin = 2, Scene = 4, View = 8, MissingMotion = 16
}

internal readonly record struct GlobalIlluminationDiagnostics(
    ViewportKind Viewport, GlobalIlluminationPath Path, GlobalIlluminationPathReason Reason,
    ulong ViewportId, ulong CameraId, ulong ViewGeneration, ulong CacheGeneration,
    uint Triangles, uint BvhNodes, uint ActiveProbes, uint ValidProbes, uint DirtyProbes, uint UpdatedProbes,
    uint Rays, uint ScreenSteps, GlobalIlluminationHistoryReset HistoryReset, uint Bounces, uint RaysPerProbe, double UpdateMilliseconds)
{
    internal const uint Message = 220;
    internal const int PayloadSize = 104;

    internal static bool TryRead(ReadOnlySpan<byte> bytes, out GlobalIlluminationDiagnostics diagnostics)
    {
        diagnostics = default;
        if (bytes.Length != PayloadSize || UInt(bytes, 0) != 1 || UInt(bytes, 92) != 0) return false;
        var viewport = (ViewportKind)UInt(bytes, 12);
        var path = (GlobalIlluminationPath)UInt(bytes, 4);
        var reason = (GlobalIlluminationPathReason)UInt(bytes, 8);
        double milliseconds = BinaryPrimitives.ReadDoubleLittleEndian(bytes[96..]);
        if (!Enum.IsDefined(viewport) || !Enum.IsDefined(path) || !Enum.IsDefined(reason) || !double.IsFinite(milliseconds) || milliseconds < 0)
            return false;
        diagnostics = new(viewport, path, reason,
            ULong(bytes, 16), ULong(bytes, 24), ULong(bytes, 32), ULong(bytes, 40),
            UInt(bytes, 48), UInt(bytes, 52), UInt(bytes, 56), UInt(bytes, 60), UInt(bytes, 64), UInt(bytes, 68),
            UInt(bytes, 72), UInt(bytes, 76), (GlobalIlluminationHistoryReset)UInt(bytes, 80), UInt(bytes, 84), UInt(bytes, 88), milliseconds);
        return true;
    }

    private static uint UInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static ulong ULong(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[offset..]);
}
