using System;
using System.Runtime.InteropServices;

namespace BladeEditor;

/// <summary>
/// Managed binding for an Editor RenderCore session. The caller serializes
/// access, and native event callbacks enqueue work without reentering the session.
/// </summary>
internal sealed class NativeRenderHost : IDisposable
{
    internal const string Library = "BladeEditor.RenderCore.dll";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void RuntimeEventCallback(IntPtr user, uint type, IntPtr data, uint size);

    private readonly RuntimeEventCallback _callback;
    private readonly RuntimeEventCallback _rendererEvent;
    private readonly RuntimeEventCallback? _producerCallback;
    private readonly Action<uint, byte[]>? _hostEvent;
    private readonly uint _initialPublishedFrames;
    private IntPtr _session;
    private Exception? _eventFailure;

    // Borrowed handles are valid only while the session is alive and serialized.
    internal IntPtr Handle => _session == IntPtr.Zero ? IntPtr.Zero : Core.GetRenderingService(_session);
    internal IntPtr Data => _session == IntPtr.Zero ? IntPtr.Zero : Core.GetRenderData(_session);
    internal int PublishedFrames => _session == IntPtr.Zero
        ? 0
        : unchecked((int)(Core.GetPublishedFrames(_session) - _initialPublishedFrames));
    internal string? LastError { get; private set; }
    internal bool EnableWindows() => Core.EnableWindows(_session) != 0;
    internal nint CreateWindow(ulong binding, nint window, bool nonBlocking) =>
        Core.CreateWindow(_session, binding, window, nonBlocking ? 1u : 0u);
    internal bool CloseWindow(nint worker) => Core.CloseWindow(_session, worker) != 0;
    internal void Drain() => Core.Drain(_session);

    internal NativeRenderHost(string backend, RuntimeEventCallback callback,
        Action<uint, byte[]>? hostEvent = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _rendererEvent = callback;
        _callback = ReceiveRendererEvent;
        _hostEvent = hostEvent;
        if (hostEvent != null)
            _producerCallback = ReceiveProducerEvent;

        _session = Core.Create(backend, _callback, _producerCallback);
        if (_session == IntPtr.Zero)
            throw new InvalidOperationException(ReadError(IntPtr.Zero));
        try
        {
            // The Editor counter starts after RenderCore publishes its initial scene.
            _initialPublishedFrames = Core.GetPublishedFrames(_session);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal unsafe bool Submit(uint type, ReadOnlySpan<byte> payload, bool runtime)
    {
        if (!HasSession()) return false;
        try
        {
            int accepted;
            fixed (byte* bytes = payload)
                accepted = Core.Submit(_session, runtime ? 1u : 0u, type, bytes, (uint)payload.Length);
            return Complete(accepted);
        }
        catch (Exception failure) { return Fail(failure); }
        finally { _eventFailure = null; }
    }

    internal bool Publish(uint channel)
    {
        if (!HasSession()) return false;
        try { return Complete(Core.Publish(_session, channel)); }
        catch (Exception failure) { return Fail(failure); }
    }

    internal unsafe bool ConfigureSceneNavigation(ulong binding, nint input, ReadOnlySpan<byte> configuration)
    {
        if (!HasSession()) return false;
        try
        {
            fixed (byte* data = configuration)
                return Complete(Core.ConfigureSceneNavigation(_session, binding, input, data, (uint)configuration.Length));
        }
        catch (Exception failure) { return Fail(failure); }
    }

    internal unsafe bool TryGetSceneNavigation(ulong binding, Span<byte> snapshot)
    {
        if (!HasSession()) return false;
        fixed (byte* data = snapshot)
            return Core.GetSceneNavigation(_session, binding, data, (uint)snapshot.Length) != 0;
    }

    internal bool BeginRenderFrame()
    {
        if (!HasSession()) return false;
        try { return Complete(Core.BeginRenderFrame(_session)); }
        catch (Exception failure) { return Fail(failure); }
    }

    internal bool EndRenderFrame()
    {
        if (!HasSession()) return false;
        try { return Complete(Core.EndRenderFrame(_session)); }
        catch (Exception failure) { return Fail(failure); }
    }

    internal bool SubmitFrame(uint channel, IntPtr frame)
    {
        if (!HasSession()) return false;
        try { return Complete(Core.SubmitFrame(_session, channel, frame)); }
        catch (Exception failure) { return Fail(failure); }
    }

    private void ReceiveRendererEvent(IntPtr user, uint type, IntPtr data, uint size)
    {
        try { _rendererEvent(user, type, data, size); }
        // The native worker queues these events; draining runs synchronously on
        // this API caller. Never let user code throw across the native C ABI.
        catch (Exception failure) { _eventFailure ??= failure; }
    }

    private void ReceiveProducerEvent(IntPtr user, uint type, IntPtr data, uint size)
    {
        try
        {
            var payload = new byte[checked((int)size)];
            if (payload.Length != 0) Marshal.Copy(data, payload, 0, payload.Length);
            _hostEvent?.Invoke(type, payload);
        }
        // Producer notifications run synchronously during Submit. Report managed
        // callback failures there without throwing across the native boundary.
        catch (Exception failure) { _eventFailure ??= failure; }
    }

    private bool HasSession()
    {
        if (_session != IntPtr.Zero) return true;
        LastError = "RenderCore session has been disposed.";
        return false;
    }

    private bool Complete(int accepted)
    {
        if (_eventFailure is { } failure) return Fail(failure);
        LastError = accepted != 0 ? null : ReadError(_session);
        return accepted != 0;
    }

    private bool Fail(Exception failure)
    {
        _eventFailure = null;
        LastError = failure.Message;
        return false;
    }

    private static string ReadError(IntPtr session) =>
        Marshal.PtrToStringUTF8(Core.GetLastError(session)) is { Length: > 0 } message
            ? message
            : "RenderCore operation failed.";

    public void Dispose()
    {
        if (_session == IntPtr.Zero) return;
        IntPtr session = _session;
        _session = IntPtr.Zero;
        try
        {
            // Editor RenderCore releases its GPU resources on this owning thread.
            Core.Destroy(session);
        }
        finally
        {
            GC.KeepAlive(_callback);
            GC.KeepAlive(_rendererEvent);
            GC.KeepAlive(_producerCallback);
        }
    }

    private static class Core
    {
        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_EnableWindows", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int EnableWindows(nint session);
        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_CreateWindow", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint CreateWindow(nint session, ulong binding, nint window, uint nonBlocking);
        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_CloseWindow", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CloseWindow(nint session, nint worker);
        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_Drain", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Drain(nint session);
        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_ConfigureSceneNavigation", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern unsafe int ConfigureSceneNavigation(nint session, ulong binding, nint input, byte* data, uint bytes);
        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_GetSceneNavigation", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern unsafe int GetSceneNavigation(nint session, ulong binding, byte* data, uint bytes);
        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_Create", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern IntPtr Create([MarshalAs(UnmanagedType.LPUTF8Str)] string backend,
            RuntimeEventCallback rendererEvent, RuntimeEventCallback? producerEvent);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_Destroy", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void Destroy(IntPtr session);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_GetRenderingService", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern IntPtr GetRenderingService(IntPtr session);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_GetRenderData", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern IntPtr GetRenderData(IntPtr session);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_Submit", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern unsafe int Submit(IntPtr session, uint runtime, uint type, byte* payload, uint bytes);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_Publish", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int Publish(IntPtr session, uint channel);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_BeginRenderFrame", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int BeginRenderFrame(IntPtr session);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_EndRenderFrame", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int EndRenderFrame(IntPtr session);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_SubmitFrame", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SubmitFrame(IntPtr session, uint channel, IntPtr frame);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_GetPublishedFrames", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern uint GetPublishedFrames(IntPtr session);

        [DllImport(Library, EntryPoint = "BladeEditorRenderCore_GetLastError", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern IntPtr GetLastError(IntPtr session);
    }
}
