using System.IO;
using System.Runtime.InteropServices;
using BladeEditor.Extensibility;

namespace BladeEditor.Host;

internal sealed class EditorNativeServices : IEditorNativeServices, IDisposable
{
    private readonly object _gate = new();
    private readonly Action<Action> _post;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private NativeRenderHost? _host;
    private string? _lastError;
    private readonly HashSet<ulong> _attached = [];
    private int _publishedFramesAtDisposal;
    private bool _insideRenderFrame;
    private int _nativeCallDepth;
    private readonly List<(uint Type, byte[] Payload)> _frameEvents = [];
    internal int PublishedFrames { get { lock (_gate) return _host?.PublishedFrames ?? _publishedFramesAtDisposal; } }
    internal int AttachedViewports { get { lock (_gate) return _attached.Count; } }
    internal nint RenderingService { get { VerifyAccess(); return _host?.Handle ?? 0; } }
    internal Action<Exception>? EventHandlerFailed { get; set; }
    internal void EnableWindows()
    {
        VerifyAccess();
        if (_host?.EnableWindows() != true) throw new InvalidOperationException(RenderingError());
    }
    internal nint CreateWindow(ulong binding, nint window, bool nonBlocking)
    {
        VerifyAccess();
        nint worker = _host?.CreateWindow(binding, window, nonBlocking) ?? 0;
        if (worker == 0) throw new InvalidOperationException(RenderingError());
        lock (_gate) _attached.Add(binding);
        return worker;
    }
    internal void CloseWindow(ulong binding, nint worker)
    {
        VerifyAccess();
        if (_host?.CloseWindow(worker) != true) throw new InvalidOperationException(RenderingError());
        lock (_gate) _attached.Remove(binding);
    }
    internal void DrainWindowEvents() { VerifyAccess(); _host?.Drain(); }
    internal static byte[] ReadViewport(nint worker, ulong binding, int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        if (Native.ReadViewport(worker, binding, (uint)width, (uint)height, pixels, (ulong)pixels.Length) == 0)
            throw new IOException(Marshal.PtrToStringUTF8(Native.GetLastError(worker)) ?? "Unable to read viewport.");
        return pixels;
    }
    internal static ulong PresentedFrames(nint worker) => Native.PresentedFrames(worker);
    internal bool GamePresentationPending => Native.IsEditorGameStarting(RenderingService) != 0;
    internal static ulong PresentationThread(nint worker) => Native.PresentationThread(worker);
    internal static bool SetWindowWorkerVisible(nint worker, ulong binding, bool visible) =>
        Native.SetViewportVisible(worker, binding, visible ? 1u : 0u) != 0;
    private string RenderingError() =>
        Marshal.PtrToStringUTF8(Native.GetLastError(_host?.Handle ?? 0)) ?? "Editor window rendering failed.";
    public event Action<uint, ReadOnlyMemory<byte>>? EventReceived;
    public bool IsAvailable { get { lock (_gate) return _host != null && _host.Handle != IntPtr.Zero; } }
    public string GraphicsApi { get; }
    public bool IsDispatching { get { lock (_gate) return _nativeCallDepth > 0; } }
    public string? LastError => _lastError;

    static EditorNativeServices()
    {
        // Loading exact application-local paths also keeps project modules from
        // accidentally resolving an unrelated native Runtime from PATH.
        NativeLibrary.SetDllImportResolver(typeof(EditorNativeServices).Assembly,
            (name, assembly, searchPath) => name is NativeRenderHost.Library or "BladeEngine.Runtime.dll" or "BladeEngine.Rendering.dll"
                ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, name), assembly,
                    searchPath.GetValueOrDefault() | DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories)
                : IntPtr.Zero);
    }

    internal EditorNativeServices(string backend, Action<Action> post, uint idleFrameRateLimit = 60)
    {
        GraphicsApi = backend;
        _post = post;
        _host = new NativeRenderHost(backend, Receive, QueueEvent);
        try
        {
            // Editor-only opt-in. Game activation automatically bypasses the
            // native idle ceiling; direct NativeRenderHost consumers stay synchronous.
            if (!Call(handle => Native.SetIdleFrameRateLimit(handle, idleFrameRateLimit)))
                throw new InvalidOperationException(_lastError ?? "Cannot configure Editor idle presentation.");
        }
        catch
        {
            _host.Dispose();
            _host = null;
            throw;
        }
    }

    private void Receive(IntPtr user, uint type, IntPtr data, uint bytes)
    {
        try
        {
            if (bytes > 16 * 1024 * 1024 || (bytes > 0 && data == IntPtr.Zero)) return;
            var copy = new byte[checked((int)bytes)];
            if (bytes > 0) Marshal.Copy(data, copy, 0, copy.Length);
            if (type == Native.AsyncRenderingError)
            {
                string message = System.Text.Encoding.UTF8.GetString(copy);
                _post(() =>
                    {
                        lock (_gate)
                        {
                            if (_host == null) return;
                            _lastError = message;
                        }
                        EventHandlerFailed?.Invoke(new InvalidOperationException("Deferred rendering: " + message));
                    });
                return;
            }
            QueueEvent(type, copy);
        }
        catch (Exception failure) { System.Diagnostics.Debug.WriteLine(failure); }
    }

    private void QueueEvent(uint type, byte[] copy)
    {
        if (type is 211 or 218 && Environment.CurrentManagedThreadId == _owner && _insideRenderFrame)
        {
            // Deliver frame telemetry after the native batch returns, on this
            // same owner thread. Per-frame Normal-priority posts can otherwise
            // overtake input and the next rendering request indefinitely.
            _frameEvents.Add((type, copy));
            return;
        }
        // Callback delivery never reenters the active native rendering batch.
        _post(() => DeliverEvent(type, copy));
    }

    private void DeliverEvent(uint type, byte[] copy)
    {
        if (_host == null || EventReceived == null) return;
        foreach (Action<uint, ReadOnlyMemory<byte>> handler in EventReceived.GetInvocationList())
        {
            try { handler(type, copy); }
            catch (Exception failure) { EventHandlerFailed?.Invoke(failure); }
        }
    }

    private void VerifyAccess()
    {
        if (Environment.CurrentManagedThreadId != _owner)
            throw new InvalidOperationException("Editor rendering belongs to the Editor UI thread.");
    }

    public bool Submit(uint type, ReadOnlySpan<byte> payload, bool runtime = false)
    {
        VerifyAccess();
        lock (_gate)
        {
            if (_host == null) { _lastError = "Native services have been disposed."; return false; }
            ++_nativeCallDepth;
            bool accepted;
            try { accepted = _host.Submit(type, payload, runtime); }
            finally { --_nativeCallDepth; }
            _lastError = _host.LastError;
            if (accepted && !runtime && payload.Length >= 8)
            {
                ulong binding = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(payload);
                if (type == 1) _attached.Add(binding);
                else if (type == 6) _attached.Remove(binding);
            }
            return accepted;
        }
    }

    public bool ConfigureSceneNavigation(ulong binding, nint input, ReadOnlySpan<byte> configuration)
    {
        VerifyAccess();
        lock (_gate) return _host?.ConfigureSceneNavigation(binding, input, configuration) == true;
    }

    public bool TryGetSceneNavigation(ulong binding, Span<byte> snapshot)
    {
        lock (_gate) return _host?.TryGetSceneNavigation(binding, snapshot) == true;
    }

    public bool Publish(uint channel)
    {
        VerifyAccess();
        lock (_gate)
        {
            if (_host == null) { _lastError = "Native services have been disposed."; return false; }
            bool accepted = _host.Publish(channel);
            _lastError = _host.LastError;
            return accepted;
        }
    }

    private bool Call(Func<IntPtr, int> action)
    {
        VerifyAccess();
        lock (_gate)
        {
            _lastError = null;
            if (_host == null) { _lastError = "Native services have been disposed."; return false; }
            try
            {
                ++_nativeCallDepth;
                try
                {
                    if (action(_host.Handle) != 0) return true;
                }
                finally { --_nativeCallDepth; }
                _lastError = Marshal.PtrToStringUTF8(Native.GetLastError(_host.Handle)) ?? "Rendering operation failed.";
            }
            catch (Exception failure) { _lastError = failure.Message; }
            return false;
        }
    }

    public bool SubmitFrame(uint channel, IntPtr frame)
    {
        VerifyAccess();
        lock (_gate)
        {
            if (_host == null) { _lastError = "Native services have been disposed."; return false; }
            bool accepted = _host.SubmitFrame(channel, frame);
            _lastError = _host.LastError;
            return accepted;
        }
    }
    public bool BeginRenderFrame()
    {
        VerifyAccess();
        lock (_gate)
        {
            if (_host == null) { _lastError = "Native services have been disposed."; return false; }
            ++_nativeCallDepth;
            bool accepted;
            try { accepted = _host.BeginRenderFrame(); }
            finally { --_nativeCallDepth; }
            _lastError = _host.LastError;
            if (accepted) _insideRenderFrame = true;
            return accepted;
        }
    }
    public bool EndRenderFrame()
    {
        VerifyAccess();
        bool accepted;
        try
        {
            lock (_gate)
            {
                if (_host == null) { _lastError = "Native services have been disposed."; return false; }
                ++_nativeCallDepth;
                try { accepted = _host.EndRenderFrame(); }
                finally { --_nativeCallDepth; }
                _lastError = _host.LastError;
            }
        }
        finally { _insideRenderFrame = false; }
        var events = _frameEvents.ToArray();
        _frameEvents.Clear();
        foreach (var entry in events) DeliverEvent(entry.Type, entry.Payload);
        return accepted;
    }
    public bool AttachViewport(ulong binding, IntPtr window)
    {
        lock (_gate)
        {
            bool accepted = Call(handle => Native.AttachViewport(handle, binding, window));
            if (accepted) _attached.Add(binding);
            return accepted;
        }
    }
    public bool CloseViewport(ulong binding)
    {
        lock (_gate)
        {
            bool accepted = Call(handle => Native.CloseViewport(handle, binding));
            if (accepted) _attached.Remove(binding);
            return accepted;
        }
    }
    public bool ResizeViewport(ulong binding) => Call(handle => Native.ResizeViewport(handle, binding));
    public bool RedrawViewport(ulong binding) => Call(handle => Native.RedrawViewport(handle, binding));
    public bool SetViewportVisible(ulong binding, bool visible) =>
        Call(handle => Native.SetViewportVisible(handle, binding, visible ? 1u : 0u));
    internal bool SetProjectRoot(string directory) =>
        Call(handle => Native.SetProjectRoot(handle, directory));

    internal bool SetLegacyInputActive(bool active) =>
        Call(handle => Native.SetGameActive(handle, active ? 1u : 0u));

    public void Dispose()
    {
        VerifyAccess();
        lock (_gate)
        {
            var host = _host;
            if (host != null) _publishedFramesAtDisposal = host.PublishedFrames;
            _host = null;
            EventReceived = null;
            _attached.Clear();
            _frameEvents.Clear();
            host?.Dispose();
        }
    }

    private static class Native
    {
        private const string Library = "BladeEngine.Rendering.dll";
        [DllImport(Library, EntryPoint = "BladeRendering_SetProjectRoot", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SetProjectRoot(IntPtr service, [MarshalAs(UnmanagedType.LPUTF8Str)] string directory);
        [DllImport(Library, EntryPoint = "BladeRendering_SetGameActive", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SetGameActive(IntPtr service, uint active);
        internal const uint AsyncRenderingError = 215;
        [DllImport(Library, EntryPoint = "BladeRendering_SetIdleFrameRateLimit", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SetIdleFrameRateLimit(IntPtr service, uint framesPerSecond);
        [DllImport(Library, EntryPoint = "BladeRendering_AttachViewport", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int AttachViewport(IntPtr service, ulong binding, IntPtr window);
        [DllImport(Library, EntryPoint = "BladeRendering_CloseViewport", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CloseViewport(IntPtr service, ulong binding);
        [DllImport(Library, EntryPoint = "BladeRendering_ResizeViewport", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ResizeViewport(IntPtr service, ulong binding);
        [DllImport(Library, EntryPoint = "BladeRendering_RequestRedraw", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int RedrawViewport(IntPtr service, ulong binding);
        [DllImport(Library, EntryPoint = "BladeRendering_SetViewportVisible", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SetViewportVisible(IntPtr service, ulong binding, uint visible);
        [DllImport(Library, EntryPoint = "BladeRendering_ReadViewportRGBA8", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ReadViewport(nint service, ulong binding, uint width, uint height, [Out] byte[] pixels, ulong bytes);
        [DllImport(Library, EntryPoint = "BladeRendering_GetLastError", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr GetLastError(IntPtr service);
        [DllImport(Library, EntryPoint = "BladeRendering_IsEditorGameStarting", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int IsEditorGameStarting(nint primary);
        [DllImport(Library, EntryPoint = "BladeRendering_GetPresentedFrames", CallingConvention = CallingConvention.Cdecl)]
        internal static extern ulong PresentedFrames(nint service);
        [DllImport(Library, EntryPoint = "BladeRendering_GetPresentationThread", CallingConvention = CallingConvention.Cdecl)]
        internal static extern ulong PresentationThread(nint service);
    }
}
