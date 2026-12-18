using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BladeEngine;
using BladeEditor.Extensibility;

namespace BladeEditor;

internal readonly record struct EditorFrameMetrics(double FrameIntervalMilliseconds, double DispatchLatencyMilliseconds,
    double LifecycleMilliseconds, double ToolsMilliseconds, double PublishMilliseconds, double CpuMilliseconds, long AllocatedBytes);

/// <summary>Composes independent Runtime and Rendering DLLs for the Editor host.</summary>
public sealed class RenderingSession : IRenderTransport, IRenderFrameSynchronization, IRuntimeInputSource, IDisposable
{
    internal const int MaxRenderPayloadSize = 16 * 1024 * 1024;
    private const uint MsgEmbed = 1;
    private const uint MsgResize = 2;
    private const uint MsgCloseRender = 6;
    private const uint MsgUpsertMesh = 7;
    private const uint MsgRemoveMesh = 8;
    private const uint MsgSceneCamera = 10;
    private const uint MsgViewportVisibility = 11;
    private const uint MsgUpsertShader = 12;
    private const uint MsgRemoveShader = 13;
    private const uint MsgSceneSnapshot = 14;
    private const uint MsgGameDisplay = 16;
    private const uint MsgEditorFrame = 21;

    private readonly object _gate = new();
    private readonly object _runtimeGate = new();
    private readonly IEditorNativeServices _host;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly List<RuntimeSubmission> _runtimePending = [];
    private readonly Queue<RuntimeSubmission> _viewportInputPending = new();
    private List<RuntimeSubmission>? _runtimeRecording;
    private readonly ManualResetEventSlim _runtimeConsumed = new(true, 0);
    private long _runtimeSubmittedFrame;
    private long _runtimeConsumedFrame;
    private RuntimeFrameMetrics? _latestRuntimeFrameMetrics;
    private int _disposed;
    private int _failed;
    private long _nextViewportBinding;
    private nint _inputContext;
    private ulong _inputBinding;
    internal ulong GameInputBinding => _inputBinding;
    private sealed record GameInputViewport(int Width, int Height, float Dpi, int ClientWidth, int ClientHeight);
    private sealed record ComposedInputViewport(RuntimeInputViewport Value);
    private ComposedInputViewport? _composedInput;
    private GameInputViewport _gameInputViewport = new(0, 0, 0, 0, 0);

    public event Action? OnDisconnected;
    public event Action<uint, ReadOnlyMemory<byte>>? MessageReceived;
    internal event Action? FrameReady;
    internal EditorFrameMetrics? LatestEditorFrameMetrics { get; private set; }
    internal bool HasRuntimeFrame { get; private set; }
    internal void SetEditorFrameMetrics(EditorFrameMetrics metrics) => LatestEditorFrameMetrics = metrics;
    internal RuntimeFrameMetrics? LatestRuntimeFrameMetrics { get { lock (_runtimeGate) return _latestRuntimeFrameMetrics; } }
    public void ReportFrameMetrics(RuntimeFrameMetrics metrics) { lock (_runtimeGate) _latestRuntimeFrameMetrics = metrics; }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _failed) == 0;
    public string? LastError { get; private set; }
    public nint InputContext => IsConnected ? Volatile.Read(ref _inputContext) : 0;
    public RuntimeInputViewport OutputViewport
    {
        get
        {
            var viewport = Volatile.Read(ref _gameInputViewport);
            return Volatile.Read(ref _composedInput)?.Value ?? new(viewport.Width, viewport.Height, viewport.Dpi);
        }
    }

    internal void SetGameInputContext(ulong binding, nint context)
    {
        VerifyOwnerThread();
        _inputBinding = binding;
        Volatile.Write(ref _gameInputViewport, new(0, 0, 0, 0, 0));
        Volatile.Write(ref _inputContext, context);
    }

    internal void RemoveGameInputContext(ulong binding)
    {
        VerifyOwnerThread();
        if (_inputBinding != binding) return;
        Volatile.Write(ref _inputContext, 0);
        _inputBinding = 0;
        Volatile.Write(ref _gameInputViewport, new(0, 0, 0, 0, 0));
    }

    internal void SetGameInputClientSize(ulong binding, int width, int height)
    {
        VerifyOwnerThread();
        if (_inputBinding != binding) return;
        var viewport = Volatile.Read(ref _gameInputViewport);
        if (viewport.ClientWidth != width || viewport.ClientHeight != height)
            Volatile.Write(ref _gameInputViewport, viewport with { ClientWidth = width, ClientHeight = height });
    }

    internal void SetComposedInputViewport(int x, int y, int width, int height, float dpi,
        int renderWidth = 0, int renderHeight = 0)
    {
        VerifyOwnerThread();
        RuntimeInputViewport? next = width > 0 && height > 0 ? new(renderWidth > 0 ? renderWidth : width, renderHeight > 0 ? renderHeight : height, dpi)
        {
            SourceX = x, SourceY = y, SourceWidth = width, SourceHeight = height
        } : null;
        if (_composedInput?.Value != next)
            Volatile.Write(ref _composedInput, next is { } value ? new(value) : null);
    }

    internal bool SendGameOutput(ulong binding, int width, int height, float dpi)
    {
        VerifyOwnerThread();
        if (binding == 0 || width < 0 || height < 0 || width > 16384 || height > 16384 ||
            (width == 0) != (height == 0) || !float.IsFinite(dpi) || dpi < 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Game output requires two positive dimensions or 0 × 0, and a finite nonnegative DPI.");
        Span<byte> payload = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, binding);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[8..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(payload[12..], width);
        BinaryPrimitives.WriteInt32LittleEndian(payload[16..], height);
        BinaryPrimitives.WriteSingleLittleEndian(payload[20..], dpi);
        if (!Submit(24, payload)) return false;
        if (_inputBinding == binding)
        {
            var viewport = Volatile.Read(ref _gameInputViewport);
            Volatile.Write(ref _gameInputViewport, viewport with { Width = width, Height = height, Dpi = dpi });
        }
        return true;
    }

    internal bool ConfigureSceneNavigation(ulong binding, nint input, ReadOnlySpan<byte> configuration)
    {
        VerifyOwnerThread();
        lock (_gate) return IsConnected && _host.ConfigureSceneNavigation(binding, input, configuration);
    }

    internal bool TryGetSceneNavigation(ulong binding, Span<byte> snapshot)
    {
        VerifyOwnerThread();
        lock (_gate) return IsConnected && _host.TryGetSceneNavigation(binding, snapshot);
    }

    public RenderingSession(IEditorNativeServices host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        if (!host.IsAvailable) throw new InvalidOperationException(host.LastError);
        host.EventReceived += ReceiveEvent;
    }

    internal ulong SendEmbed(IntPtr parentHwnd, ViewportKind kind, bool visible, bool nonBlocking = false)
    {
        ulong binding = (ulong)Interlocked.Increment(ref _nextViewportBinding);
        Span<byte> payload = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, binding);
        BinaryPrimitives.WriteUInt64LittleEndian(payload[8..], unchecked((ulong)parentHwnd.ToInt64()));
        BinaryPrimitives.WriteUInt32LittleEndian(payload[16..], (uint)kind);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[20..], (visible ? 0u : 1u) | (nonBlocking ? 2u : 0u));
        return Submit(MsgEmbed, payload) ? binding : 0;
    }

    internal void SendResize(ulong binding) => SubmitBinding(MsgResize, binding);
    internal void SendRedraw(ulong binding) => SubmitBinding(19, binding);

    // Submission completes before the managed HwndHost destroys its parent window.
    internal void SendCloseRender(ulong binding) => SubmitBinding(MsgCloseRender, binding);

    internal void SendViewportVisibility(ulong binding, bool visible)
    {
        Span<byte> payload = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, binding);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[8..], visible ? 1u : 0u);
        Submit(MsgViewportVisibility, payload);
    }

    internal bool SendMesh(int id, Mesh mesh) =>
        IsConnected && MeshRenderData.TryBuildUpload(id, mesh, out var payload) && Submit(MsgUpsertMesh, payload);

    internal bool SendMesh(int id, float[] vertices, uint[] indices) => SendMesh(id, vertices.AsSpan(), indices.AsSpan());

    private bool SendMesh(int id, ReadOnlySpan<float> vertices, ReadOnlySpan<uint> indices)
    {
        long length = 12L + (long)vertices.Length * sizeof(float) + (long)indices.Length * sizeof(uint);
        if (!IsConnected || length > MaxRenderPayloadSize)
            return false;

        var payload = new byte[(int)length];
        BinaryPrimitives.WriteInt32LittleEndian(payload, id);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)(vertices.Length / 5));
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8), (uint)indices.Length);
        var vertexBytes = MemoryMarshal.AsBytes(vertices);
        vertexBytes.CopyTo(payload.AsSpan(12));
        MemoryMarshal.AsBytes(indices).CopyTo(payload.AsSpan(12 + vertexBytes.Length));
        return Submit(MsgUpsertMesh, payload);
    }

    internal bool SendRemoveMesh(int id)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, id);
        return Submit(MsgRemoveMesh, payload);
    }

    internal bool SendSceneSnapshot(ReadOnlySpan<byte> payload) => Submit(MsgSceneSnapshot, payload);
    internal bool SendEditorFrame(ReadOnlySpan<byte> payload) => Submit(MsgEditorFrame, payload);
    internal bool SendLitEditorFrame(ReadOnlySpan<byte> payload) => Submit(SceneLightingRenderData.EditorFrameMessage, payload);
    internal bool SendPbrTextureCommand(uint message, byte[] payload) => Submit(message, payload);
    internal bool SendUiSnapshot(ReadOnlySpan<byte> payload) => Submit(UiWire.EditorFrameMessage, payload);
    internal bool SendSceneUiPreview(ReadOnlySpan<byte> payload) => Submit(25, payload);

    internal void SendGameDisplay(int display)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)display);
        Submit(MsgGameDisplay, payload);
    }

    internal bool SendShader(uint id, Shader shader) => Submit(MsgUpsertShader,
        RenderDataSerializer.BuildShaderPayload(id, shader));

    internal void SendRemoveShader(uint id)
    {
        Span<byte> payload = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, id);
        Submit(MsgRemoveShader, payload);
    }

    internal void SendSceneCamera(ReadOnlySpan<byte> payload) => Submit(MsgSceneCamera, payload);

    internal void SendViewportInput(uint command, ReadOnlySpan<byte> payload)
    {
        VerifyOwnerThread();
        if (!IsConnected || payload.Length > MaxRenderPayloadSize) return;
        // Window messages may arrive while DXGI is pumping inside Present.
        // Copy now; forwarding joins the next batch without a low-priority
        // Dispatcher hop or a reentrant native call.
        byte[] owned = payload.ToArray();
        if (command == 17) MapGameUiInput(owned);
        _viewportInputPending.Enqueue(new(command, owned));
        FrameReady?.Invoke();
    }

    private void MapGameUiInput(Span<byte> payload)
    {
        var viewport = Volatile.Read(ref _gameInputViewport);
        if (payload.Length != 24 || viewport.Width <= 0 || viewport.Height <= 0) return;
        uint kind = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (kind == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload[4..], viewport.Width);
            BinaryPrimitives.WriteInt32LittleEndian(payload[8..], viewport.Height);
            if (viewport.Dpi > 0) BinaryPrimitives.WriteSingleLittleEndian(payload[16..], viewport.Dpi);
        }
        else if (kind is >= 1 and <= 4 && viewport.ClientWidth > 0 && viewport.ClientHeight > 0)
        {
            int x = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]), y = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
            BinaryPrimitives.WriteInt32LittleEndian(payload[4..], (int)Math.Clamp(Math.Floor(x * (double)viewport.Width / viewport.ClientWidth), int.MinValue, int.MaxValue));
            double top = viewport.ClientHeight - 1.0 - y;
            BinaryPrimitives.WriteInt32LittleEndian(payload[8..], (int)Math.Clamp(viewport.Height - 1.0 - Math.Floor(top * viewport.Height / viewport.ClientHeight), int.MinValue, int.MaxValue));
        }
    }

    /// <summary>Copy producer data; the Editor frame owns native submission and presentation.</summary>
    public bool Send(uint type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxRenderPayloadSize || !IsConnected) return false;
        // UI settings retain immediate validation, while Play's configuration
        // joins its queued producer data and never calls a GPU from that thread.
        if (type == BladeEngine.Rendering.RenderPipelinePlan.ConfigureMessage &&
            Environment.CurrentManagedThreadId == _ownerThread)
            return Submit(type, payload, runtime: true);

        var submission = new RuntimeSubmission(type, payload.ToArray());
        lock (_runtimeGate)
        {
            if (!IsConnected) return false;
            if (type == 0)
            {
                _runtimePending.Clear();
                _runtimeRecording = null;
            }
            if (type == 205 && _runtimeRecording == null) _runtimeRecording = [];
            if (_runtimeRecording is { } recording)
            {
                recording.Add(submission);
                if (type != 206) return true;
                // Keep the newest complete camera/draw frame when production
                // outpaces the UI, retaining the latest resource and UI state.
                _runtimePending.RemoveAll(command => command.Type is 200 or 204 or 205 or 206 or 209 or SceneLightingRenderData.RuntimeMessage);
                _runtimePending.AddRange(recording);
                _runtimeRecording = null;
                _runtimeSubmittedFrame++;
                CompactRuntimePending();
            }
            else
            {
                _runtimePending.Add(submission);
                CompactRuntimePending();
            }
        }
        // Dispatcher-owned Play submits inside an editor frame, which will
        // consume the batch directly. Only a separate producer needs a wakeup.
        if (Environment.CurrentManagedThreadId != _ownerThread) FrameReady?.Invoke();
        return true;
    }

    public void WaitForFrameConsumption(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_runtimeGate)
            {
                if (!IsConnected) throw new IOException("The rendering consumer disconnected.");
                if (_runtimeConsumedFrame >= _runtimeSubmittedFrame) return;
                if (Environment.CurrentManagedThreadId == _ownerThread)
                    throw new InvalidOperationException("The rendering owner thread cannot wait for its own frame.");
                _runtimeConsumed.Reset();
            }
            _runtimeConsumed.Wait(cancellationToken);
        }
    }

    private void CompactRuntimePending()
    {
        var seen = new HashSet<(uint Kind, int Id)>();
        for (int i = _runtimePending.Count - 1; i >= 0; i--)
        {
            var command = _runtimePending[i];
            uint kind = command.Type switch
            {
                201 or 202 or 203 => 1,
                207 or 208 => 2,
                213 => 3,
                BladeEngine.Rendering.RenderPipelinePlan.ConfigureMessage => 4,
                _ => 0
            };
            if (kind == 0 || kind <= 2 && command.Payload.Length < sizeof(int)) continue;
            int id = kind <= 2 ? BinaryPrimitives.ReadInt32LittleEndian(command.Payload) : 0;
            if (!seen.Add((kind, id))) _runtimePending.RemoveAt(i);
        }
    }

    internal void RenderEditorFrame(Action publishScene)
    {
        VerifyOwnerThread();
        if (!IsConnected || !_host.IsAvailable) return;
        if (!_host.BeginRenderFrame()) { FailSubmission(); return; }
        long consumedFrame = 0;
        try
        {
            var input = _viewportInputPending.ToArray();
            _viewportInputPending.Clear();
            foreach (var command in input)
                if (!Submit(command.Type, command.Payload)) break;
            RuntimeSubmission[] commands;
            lock (_runtimeGate)
            {
                commands = _runtimePending.ToArray();
                _runtimePending.Clear();
                consumedFrame = _runtimeSubmittedFrame;
            }
            foreach (var command in commands)
            {
                if (!Submit(command.Type, command.Payload, runtime: true)) break;
                if (command.Type is 0 or 206) HasRuntimeFrame = command.Type == 206;
            }
            if (IsConnected) publishScene();
        }
        finally
        {
            if (!_host.EndRenderFrame()) FailSubmission();
            lock (_runtimeGate)
            {
                _runtimeConsumedFrame = Math.Max(_runtimeConsumedFrame, consumedFrame);
                _runtimeConsumed.Set();
            }
        }
    }

    private void VerifyOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("Editor rendering belongs to the Editor UI thread.");
    }

    private void FailSubmission()
    {
        LastError = _host.LastError;
        _runtimeConsumed.Set();
        if (Interlocked.Exchange(ref _failed, 1) == 0) OnDisconnected?.Invoke();
    }

    private readonly record struct RuntimeSubmission(uint Type, byte[] Payload);

    private void SubmitBinding(uint type, ulong binding)
    {
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, binding);
        Submit(type, payload);
    }

    private bool Submit(uint type, ReadOnlySpan<byte> payload, bool runtime = false)
    {
        VerifyOwnerThread();
        if (payload.Length > MaxRenderPayloadSize)
            return false;

        bool accepted;
        lock (_gate)
        {
            if (!IsConnected || !_host.IsAvailable)
                return false;

            accepted = _host.Submit(type, payload, runtime);
            if (!accepted)
            {
                LastError = _host.LastError;
                if (type != BladeEngine.Rendering.RenderPipelinePlan.ConfigureMessage)
                    Volatile.Write(ref _failed, 1);
            }
        }
        if (!accepted && type != BladeEngine.Rendering.RenderPipelinePlan.ConfigureMessage)
        {
            Debug.WriteLine($"[RenderingSession] {LastError}");
            OnDisconnected?.Invoke();
        }
        return accepted;
    }

    private void ReceiveEvent(uint type, ReadOnlyMemory<byte> payload)
    {
        if (Volatile.Read(ref _disposed) == 0)
            MessageReceived?.Invoke(type, payload);
    }

    public void Dispose()
    {
        VerifyOwnerThread();
        if (Volatile.Read(ref _disposed) != 0) return;
        // Stop sends reset from the producer thread. Complete it on the UI
        // before detaching this session from the window-owned native host.
        RenderEditorFrame(static () => { });
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Volatile.Write(ref _inputContext, 0);
        _inputBinding = 0;
        lock (_gate)
        {
            _host.EventReceived -= ReceiveEvent;
        }
        lock (_runtimeGate)
        {
            _runtimePending.Clear();
            _runtimeRecording = null;
        }
        FrameReady = null;
        _viewportInputPending.Clear();
        _runtimeConsumed.Set();
        _runtimeConsumed.Dispose();
    }
}
