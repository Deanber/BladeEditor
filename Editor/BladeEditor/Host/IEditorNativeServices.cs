using System;

namespace BladeEditor.Extensibility;

/// <summary>Opaque native-module access without a managed scene or runtime model.</summary>
public interface IEditorNativeServices
{
    bool ConfigureSceneNavigation(ulong binding, nint input, ReadOnlySpan<byte> configuration) => false;
    bool TryGetSceneNavigation(ulong binding, Span<byte> snapshot) => false;
    bool IsAvailable { get; }
    string? GraphicsApi => null;
    bool IsDispatching => false;
    string? LastError { get; }
    event Action<uint, ReadOnlyMemory<byte>>? EventReceived;
    bool Submit(uint message, ReadOnlySpan<byte> payload, bool runtime = false);
    /// <summary>Begin/end one presentation batch on the Editor's UI thread.</summary>
    bool BeginRenderFrame() => true;
    bool EndRenderFrame() => true;
    bool Publish(uint channel);
    bool SubmitFrame(uint channel, IntPtr frame);
    bool AttachViewport(ulong binding, IntPtr window);
    bool ResizeViewport(ulong binding);
    bool RedrawViewport(ulong binding);
    bool CloseViewport(ulong binding);
    bool SetViewportVisible(ulong binding, bool visible);
}
