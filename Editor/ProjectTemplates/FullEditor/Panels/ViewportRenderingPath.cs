using System.Buffers.Binary;
using BladeEngine.Rendering;

namespace BladeEditor;

internal readonly record struct ViewportRenderingPath(string Text, string Description)
{
    internal const uint Message = 228;

    internal static ViewportRenderingPath? Read(ulong binding, ReadOnlySpan<byte> data)
    {
        if (binding == 0 || data.Length != 24 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 1 ||
            BinaryPrimitives.ReadUInt64LittleEndian(data[8..]) != binding) return null;
        uint path = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var requested = (RenderPipelineDiagnostic)BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        var active = (RenderPipelineDiagnostic)BinaryPrimitives.ReadUInt32LittleEndian(data[20..]);
        return path switch
        {
            0 => new("Compatibility", "High-quality rendering is disabled in Project Graphics settings."),
            1 when active != RenderPipelineDiagnostic.None && Enum.IsDefined(active) =>
                new($"High quality · {active}", $"High-quality rendering is showing the {active} diagnostic."),
            1 when requested != RenderPipelineDiagnostic.None && Enum.IsDefined(requested) =>
                new("High quality", $"The {requested} diagnostic is unavailable for the current view."),
            1 => new("High quality", "The selected pipeline is rendering this viewport in high quality."),
            2 => new("Compatibility · pipeline", "The selected pipeline does not provide high quality for this view."),
            3 => new("Compatibility · backend", "The active backend does not support the required high-quality resources."),
            4 => new("Compatibility · camera", "The current viewport or camera configuration requires the compatibility path."),
            5 => new("Compatibility · HDR off", "The selected pipeline requires HDR for high quality. Enable HDR in Project Graphics settings."),
            _ => null
        };
    }
}
