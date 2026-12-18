using System.Buffers.Binary;
using BladeEngine;
using BladeEngine.UI;

namespace BladeEditor;

internal sealed class EditorRenderPublisher
{
    private const int CameraPayloadSize = 96;
    private const int EditorFrameHeaderSize = sizeof(uint) + CameraPayloadSize + 3 * sizeof(uint);
    private const int SnapshotBaseHeaderSize = 3 * sizeof(uint);
    private const int DrawPayloadSize = RenderDataSerializer.PreciseDrawMeshPayloadSize;
    private const int TemporalIdentitySize = sizeof(ulong) + 2 * sizeof(uint);
    private const int MaxDrawCount = (RenderingSession.MaxRenderPayloadSize - EditorFrameHeaderSize - SnapshotBaseHeaderSize) / DrawPayloadSize;
    private const uint CameraValid = 1;
    private const uint CameraOrthographic = 2;
    private const uint CameraSceneOnly = 4;
    private const uint DrawSceneToolOnly = 2;

    private readonly Func<Scene> _scene;
    private readonly Camera _sceneCamera;
    private readonly Func<uint> _visibleLayers;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly Dictionary<Mesh, (int Id, uint Revision)> _meshes = new();
    private readonly HashSet<Mesh> _usedMeshes = new();
    private readonly SceneRenderData _sceneData = new();
    private readonly SceneCameraRenderData _cameraData = new();
    private readonly SceneCameraTemporalIdentities _cameraIdentities = new();
    private readonly ShaderRegistrations _shaders = new();
    private readonly PbrMaterialRenderData _pbrMaterials = new();
    private readonly List<SceneDraw> _sceneDraws = new();
    private readonly List<Draw> _draws = new();
    private RenderingSession? _renderer;
    private Dirty _dirty;
    private readonly UiSystem _ui = new();
    private readonly UiSystem _sceneUi = new();
    private (int Width, int Height) _sceneViewport;
    private bool _sceneUiVisible = true;
    private UiFrame? _sceneUiSnapshot;
    private bool _sentSceneUi;
    internal Func<Guid, int, UiTexture?>? ResolveSceneSprite { get; init; }
    internal event Action<UiFrame?, int, int>? SceneUiFrameChanged;
    private (int Width, int Height, float Dpi) _gameViewport = (1920, 1080, 96);
    private int _gameDisplay;
    private int _nextMeshId;
    private bool _hasOverlay;
    private byte[] _sceneSnapshot = [];
    private byte[] _uiSnapshot = new byte[sizeof(uint)];
    private byte[] _cameraSnapshot = [];
    private byte[] _lightingSnapshot = [];
    private byte[] _temporalSnapshot = [];
    private Scene? _temporalScene;
    private ulong _temporalGeneration;
    private bool _publishTemporalIdentities;
    private bool _resourcesChanged;
    private IReadOnlyList<SceneToolMesh> _sceneTools = [];
    private readonly List<Mesh> _toolMeshes = [];
    private readonly ToolRenderable _toolRenderable = new();

    [Flags]
    private enum Dirty { Scene = 1, Camera = 2, Ui = 4 }

    internal event Action<bool>? GameCameraAvailabilityChanged;

    internal void SetSceneTools(IReadOnlyList<SceneToolMesh> geometry) => _sceneTools = geometry;

    internal void SetTemporalIdentities(bool enabled)
    {
        if (_publishTemporalIdentities == enabled) return;
        _publishTemporalIdentities = enabled;
        _temporalScene = null;
        Invalidate(Dirty.Scene);
    }

    internal EditorRenderPublisher(Func<Scene> scene, Camera sceneCamera, Func<uint> visibleLayers)
    {
        _scene = scene;
        _sceneCamera = sceneCamera;
        _visibleLayers = visibleLayers;
    }

    internal void InvalidateContent() => Invalidate(Dirty.Scene | Dirty.Ui);
    internal void InvalidateCamera() => Invalidate(Dirty.Camera);
    internal void InvalidateTransform(bool affectsUi) => Invalidate(affectsUi ? Dirty.Scene | Dirty.Ui : Dirty.Scene);

    internal void Connect(RenderingSession renderer)
    {
        if (ReferenceEquals(_renderer, renderer))
            return;

        Disconnect();
        _renderer = renderer;
        renderer.SendGameDisplay(_gameDisplay);
        Invalidate(Dirty.Scene | Dirty.Camera | Dirty.Ui);
    }

    internal void Disconnect()
    {
        _dirty = default;
        _hasOverlay = false;
        if (_renderer is { IsConnected: true } renderer) _pbrMaterials.ReleaseVirtualTextures(renderer.SendPbrTextureCommand);
        _renderer = null;
        _meshes.Clear();
        _usedMeshes.Clear();
        _shaders.Clear();
        _pbrMaterials.Clear();
        _sceneSnapshot = [];
        _uiSnapshot = new byte[sizeof(uint)];
        _cameraSnapshot = [];
        _lightingSnapshot = [];
        _temporalSnapshot = [];
        _temporalScene = null;
        _sceneTools = [];
        _toolMeshes.Clear();
        _sceneUiSnapshot = null;
        _sentSceneUi = false;
        SceneUiFrameChanged?.Invoke(null, 0, 0);
    }

    private void Invalidate(Dirty dirty)
    {
        if (_renderer is not { IsConnected: true }) return;
        _dirty |= dirty;
    }

    // During Play a completed Game frame already contains all runtime draws,
    // textures, lights and UI. Keep the camera notice live, but do not build a
    // second copy of that world until some window actually needs Scene again.
    internal void RefreshGameCameraAvailability()
    {
        if (Environment.CurrentManagedThreadId != _owner)
            throw new InvalidOperationException("Scene publication belongs to the Editor UI thread.");
        if (_renderer is not { IsConnected: true }) return;
        Invalidate(Dirty.Scene | Dirty.Ui);
        var scene = _scene();
        _cameraData.Collect(scene);
        GameCameraAvailabilityChanged?.Invoke(_cameraData.HasCameraForDisplay(_gameDisplay) ||
            UiSystem.HasOverlayCanvas(scene, _gameDisplay));
    }

    internal void Flush()
    {
        if (Environment.CurrentManagedThreadId != _owner)
            throw new InvalidOperationException("Scene publication belongs to the Editor UI thread.");
        Dirty dirty = _dirty;
        _dirty = default;
        if (_renderer is not { IsConnected: true } renderer) return;

        // Lifecycle callbacks can write world data without an editor UI event.
        // Capture after all stages, then suppress publication of unchanged frames.
        _resourcesChanged = false;
        BuildSceneUiSnapshot(renderer);
        byte[] previousUi = _uiSnapshot;
        byte[] previousLighting = _lightingSnapshot;
        byte[] previousTemporal = _temporalSnapshot;
        BuildUiSnapshot(_scene());
        byte[] sceneSnapshot = BuildSceneSnapshot(renderer);
        var cameraSnapshot = new byte[CameraPayloadSize];
        WriteViewportCamera(cameraSnapshot, _sceneCamera);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(cameraSnapshot.AsSpan(92));
        BinaryPrimitives.WriteUInt32LittleEndian(cameraSnapshot.AsSpan(92), flags | CameraSceneOnly);
        bool contentChanged = !sceneSnapshot.AsSpan().SequenceEqual(_sceneSnapshot) ||
            !_uiSnapshot.AsSpan().SequenceEqual(previousUi) || !_lightingSnapshot.AsSpan().SequenceEqual(previousLighting) ||
            !_temporalSnapshot.AsSpan().SequenceEqual(previousTemporal);
        if (dirty == default && !_resourcesChanged && !contentChanged &&
            cameraSnapshot.AsSpan().SequenceEqual(_cameraSnapshot)) return;

        _sceneSnapshot = sceneSnapshot;
        _cameraSnapshot = cameraSnapshot;
        var frame = new byte[EditorFrameHeaderSize + _sceneSnapshot.Length + _uiSnapshot.Length + _lightingSnapshot.Length + _temporalSnapshot.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, _publishTemporalIdentities ? 2u : 1u);
        _cameraSnapshot.AsSpan().CopyTo(frame.AsSpan(sizeof(uint)));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(sizeof(uint) + CameraPayloadSize), (uint)_sceneSnapshot.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(2 * sizeof(uint) + CameraPayloadSize), (uint)_uiSnapshot.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(3 * sizeof(uint) + CameraPayloadSize), (uint)_lightingSnapshot.Length);
        _sceneSnapshot.AsSpan().CopyTo(frame.AsSpan(EditorFrameHeaderSize));
        _uiSnapshot.AsSpan().CopyTo(frame.AsSpan(EditorFrameHeaderSize + _sceneSnapshot.Length));
        _lightingSnapshot.AsSpan().CopyTo(frame.AsSpan(EditorFrameHeaderSize + _sceneSnapshot.Length + _uiSnapshot.Length));
        if (_publishTemporalIdentities) _temporalSnapshot.AsSpan().CopyTo(frame.AsSpan(frame.Length - _temporalSnapshot.Length));
        if (!renderer.SendLitEditorFrame(frame)) return;
        _pbrMaterials.EndFrame(renderer.SendPbrTextureCommand);
        if (contentChanged || (dirty & (Dirty.Scene | Dirty.Ui)) != 0)
            GameCameraAvailabilityChanged?.Invoke(_cameraData.HasCameraForDisplay(_gameDisplay) || _hasOverlay);
    }

    internal void SetGameViewportSize(int width, int height, float dpi)
    {
        var metrics = (width, height, dpi);
        if (width <= 0 || height <= 0 || metrics == _gameViewport)
            return;

        _gameViewport = metrics;
        Invalidate(Dirty.Ui);
    }

    internal void SetGameDisplay(int display)
    {
        if (_gameDisplay == display)
            return;

        _gameDisplay = display;
        _renderer?.SendGameDisplay(display);
        Invalidate(Dirty.Ui);
    }

    internal void SetSceneViewportSize(int width, int height, float dpi)
    {
        if (width <= 0 || height <= 0 || _sceneViewport == (width, height)) return;
        _sceneViewport = (width, height);
        Invalidate(Dirty.Ui);
    }

    internal void SetSceneUiPreviewVisible(bool visible)
    {
        _sceneUiVisible = visible;
        Invalidate(Dirty.Ui);
    }

    private void BuildSceneUiSnapshot(RenderingSession renderer)
    {
        var (width, height) = _sceneViewport;
        UiFrame? frame = _sceneUiVisible && width > 0 && height > 0
            ? _sceneUi.BuildPreview(_scene(), new UiPreviewViewport(_sceneCamera, width, height,
                _gameViewport.Width, _gameViewport.Height, _gameViewport.Dpi, _visibleLayers(), _gameDisplay)
                { ResolveSprite = ResolveSceneSprite }, _gameDisplay) : null;
        SceneUiFrameChanged?.Invoke(frame, width, height);
        // Textures are immutable. Skip packing their pixels on unchanged editor repaints.
        if (_sentSceneUi && SameDrawing(_sceneUiSnapshot, frame)) return;
        if (!renderer.SendSceneUiPreview(UiWire.BuildPreviewPayload(frame))) return;
        _sceneUiSnapshot = frame;
        _sentSceneUi = true;

        static bool SameDrawing(UiFrame? previous, UiFrame? current) =>
            ReferenceEquals(previous, current) || (previous != null && current != null &&
            previous.DepthVertexCount == current.DepthVertexCount &&
            previous.Textures.SequenceEqual(current.Textures) &&
            previous.Vertices.Span.SequenceEqual(current.Vertices.Span) &&
            previous.Uvs.Span.SequenceEqual(current.Uvs.Span) &&
            previous.Commands.Span.SequenceEqual(current.Commands.Span));
    }

    private void BuildUiSnapshot(Scene scene)
    {
        var (width, height, dpi) = _gameViewport;
        _uiSnapshot = UiWire.BuildPayload(_ui.Build(scene, width, height, dpi, _gameDisplay));
        _hasOverlay = UiSystem.HasOverlayCanvas(scene, _gameDisplay);
    }

    private byte[] BuildSceneSnapshot(RenderingSession renderer)
    {
        var scene = _scene();
        scene.SetTerrainPreviewCamera(_sceneCamera, _sceneViewport.Width, _sceneViewport.Height);
        _cameraData.Collect(scene);
        if (_publishTemporalIdentities) _cameraIdentities.Collect(scene);
        int cameraBytes = _cameraData.Count * SceneCameraRenderData.PayloadSize;
        int headerSize = SnapshotBaseHeaderSize + cameraBytes;
        int temporalHeaderSize = _publishTemporalIdentities ? sizeof(ulong) + _cameraData.Count * TemporalIdentitySize : 0;
        int available = RenderingSession.MaxRenderPayloadSize - EditorFrameHeaderSize - _uiSnapshot.Length - headerSize -
            SceneLightingRenderData.HeaderSize - SceneLightingRenderData.MaxLights * SceneLightingRenderData.LightSize -
            SceneLightingRenderData.MaxVolumes * SceneLightingRenderData.VolumeSize - temporalHeaderSize;
        if (available < 0) throw new InvalidOperationException("The editor camera and UI data exceed the frame payload limit.");
        int drawBytes = DrawPayloadSize + (_publishTemporalIdentities ? TemporalIdentitySize : 0);
        int drawBudget = Math.Min(MaxDrawCount, available / drawBytes);
        int contentBudget = Math.Max(0, drawBudget - _sceneTools.Count);
        _sceneData.CollectForRendering(scene, _sceneDraws);
        _shaders.BeginFrame();
        _pbrMaterials.BeginFrame();
        _lightingSnapshot = SceneLightingRenderData.BuildPayload(scene, shader => _shaders.Use(shader, UploadShader));
        _usedMeshes.Clear();
        _draws.Clear();
        foreach (var draw in _sceneDraws)
        {
            if (_draws.Count == contentBudget)
                break;

            if (draw.Geometry is { } mesh && TrySynchronizeMesh(renderer, mesh, out int meshId))
                _draws.Add(new Draw(meshId, draw, _shaders.Use(draw.Shader, UploadShader)));
        }
        _sceneDraws.Clear();

        CollectSceneTools(renderer, drawBudget);
        int count = _draws.Count;
        _temporalSnapshot = _publishTemporalIdentities ? new byte[temporalHeaderSize + count * TemporalIdentitySize] : [];
        if (_publishTemporalIdentities)
        {
            if (!ReferenceEquals(_temporalScene, scene))
            {
                _temporalScene = scene;
                ++_temporalGeneration;
            }
            BinaryPrimitives.WriteUInt64LittleEndian(_temporalSnapshot, _temporalGeneration);
        }
        var snapshot = new byte[headerSize + count * DrawPayloadSize];
        BinaryPrimitives.WriteUInt32LittleEndian(snapshot, (uint)_cameraData.Count);
        for (int i = 0; i < _cameraData.Count; i++)
        {
            var pass = snapshot.AsSpan(sizeof(uint) + i * SceneCameraRenderData.PayloadSize, SceneCameraRenderData.PayloadSize);
            _cameraData.Write(pass, i);
            if (_publishTemporalIdentities)
                BinaryPrimitives.WriteUInt64LittleEndian(_temporalSnapshot.AsSpan(sizeof(ulong) + i * TemporalIdentitySize),
                    _cameraIdentities.Find(pass));
        }
        BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(sizeof(uint) + cameraBytes), _visibleLayers());
        BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(2 * sizeof(uint) + cameraBytes), (uint)count);

        Func<uint, byte[], bool> sendTexture = SendTexture;
        for (int i = 0; i < count; i++)
        {
            var (meshId, draw, shaderId, sceneTool) = _draws[i];
            var payload = snapshot.AsSpan(headerSize + i * DrawPayloadSize, DrawPayloadSize);
            RenderDataSerializer.WritePreciseDrawMeshPayload(payload, meshId, draw, shaderId);
            _pbrMaterials.WriteDraw(payload, draw, sendTexture);
            if (sceneTool)
                BinaryPrimitives.WriteUInt32LittleEndian(payload[228..],
                    BinaryPrimitives.ReadUInt32LittleEndian(payload[228..]) | DrawSceneToolOnly);
            else if (_publishTemporalIdentities && draw.Renderable is Component component)
                BinaryPrimitives.WriteUInt64LittleEndian(_temporalSnapshot.AsSpan(temporalHeaderSize + i * TemporalIdentitySize),
                    component.gameObject.Entity.Value);
        }

        foreach (var (mesh, registration) in _meshes)
        {
            if (_usedMeshes.Contains(mesh))
                continue;
            renderer.SendRemoveMesh(registration.Id);
            _resourcesChanged = true;
            _meshes.Remove(mesh);
        }
        _shaders.EndFrame(id => { renderer.SendRemoveShader(id); _resourcesChanged = true; });
        _draws.Clear();
        return snapshot;

        bool SendTexture(uint command, byte[] payload)
        {
            if (!renderer.SendPbrTextureCommand(command, payload)) return false;
            _resourcesChanged = true;
            return true;
        }

        bool UploadShader(uint id, Shader shader)
        {
            if (!renderer.SendShader(id, shader)) return false;
            _resourcesChanged = true;
            return true;
        }
    }

    private void CollectSceneTools(RenderingSession renderer, int drawBudget)
    {
        int used = 0;
        foreach (var geometry in _sceneTools)
        {
            if (_draws.Count == drawBudget) break;
            if (geometry.Vertices.Length == 0) continue;
            if (used == _toolMeshes.Count) _toolMeshes.Add(new Mesh { Name = "Scene Tool" });
            var mesh = _toolMeshes[used++];
            if (!mesh.Vertices.Span.SequenceEqual(geometry.Vertices) || !mesh.Indices.Span.SequenceEqual(geometry.Indices))
                mesh.SetData(geometry.Vertices, geometry.Indices);
            if (!TrySynchronizeMesh(renderer, mesh, out int meshId)) continue;
            uint color = geometry.Color;
            var material = new MaterialData
            {
                R = (color & 255) / 255f, G = ((color >> 8) & 255) / 255f,
                B = ((color >> 16) & 255) / 255f, A = (color >> 24) / 255f,
                Topology = 0, CullMode = 0, DepthTest = geometry.DepthTest ? (byte)1 : (byte)0, DepthWrite = 0, BlendEnabled = 1
            };
            var draw = new SceneDraw(_toolRenderable, Matrix4x4f.Identity, material, 0, null, ReadOnlyMemory<ShaderValue>.Empty, geometry.Origin);
            _draws.Add(new Draw(meshId, draw, 0, true));
        }
        if (used < _toolMeshes.Count) _toolMeshes.RemoveRange(used, _toolMeshes.Count - used);
    }

    private bool TrySynchronizeMesh(RenderingSession renderer, Mesh mesh, out int meshId)
    {
        if (_meshes.TryGetValue(mesh, out var registration))
        {
            meshId = registration.Id;
            if (registration.Revision != mesh.Revision)
            {
                if (!SceneRenderData.CanRegisterMesh(mesh) || !renderer.SendMesh(meshId, mesh)) return false;
                _meshes[mesh] = (meshId, mesh.Revision);
                _resourcesChanged = true;
            }
            _usedMeshes.Add(mesh);
            return true;
        }

        meshId = -1;
        if (!SceneRenderData.CanRegisterMesh(mesh))
            return false;

        meshId = ++_nextMeshId;

        if (!renderer.SendMesh(meshId, mesh))
            return false;

        _meshes.Add(mesh, (meshId, mesh.Revision));
        _resourcesChanged = true;
        _usedMeshes.Add(mesh);
        return true;
    }

    private static bool WriteViewportCamera(Span<byte> payload, Camera? camera)
    {
        bool isActive = camera?.isActiveAndEnabled == true;
        var view = isActive ? camera!.ViewMatrix : Matrix4x4f.Identity;
        ReadOnlySpan<float> clearColor = camera?.ClearColor is { Length: >= 4 } color
            ? color
            : [0.1f, 0.1f, 0.15f, 1f];
        bool orthographic = camera?.IsOrthographic == true;
        float vertical = 0;
        try
        {
            // The native viewport uses the lens half-height: tan(FOV / 2) for
            // perspective, or world-space half-height for orthographic views.
            if (isActive) vertical = camera!.GetProjectionLens().Vertical;
        }
        catch (InvalidOperationException) { isActive = false; }
        float near = camera?.NearClip ?? 0;
        float far = camera?.FarClip ?? 0;

        if (!isActive || !SceneRenderData.IsFinite(view) ||
            !float.IsFinite(vertical) || vertical <= 0 ||
            !float.IsFinite(near) || !float.IsFinite(far) || near <= 0 || far <= near)
        {
            WriteCamera(payload, Matrix4x4f.Identity, clearColor, 0, 0, 0, 0);
            return false;
        }

        uint flags = CameraValid | (orthographic ? CameraOrthographic : 0);
        WriteCamera(payload, view, clearColor, vertical, near, far, flags);
        return true;
    }

    private static void WriteCamera(Span<byte> payload, Matrix4x4f view, ReadOnlySpan<float> clearColor,
        float vertical, float near, float far, uint flags)
    {
        RenderDataSerializer.WriteMatrix(payload, 0, view);
        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteSingleLittleEndian(payload[(64 + i * sizeof(float))..],
                float.IsFinite(clearColor[i]) ? Math.Clamp(clearColor[i], 0f, 1f) : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(payload[80..], vertical);
        BinaryPrimitives.WriteSingleLittleEndian(payload[84..], near);
        BinaryPrimitives.WriteSingleLittleEndian(payload[88..], far);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[92..], flags);
    }

    private readonly record struct Draw(int MeshId, SceneDraw Data, uint ShaderId, bool SceneTool = false);

    private sealed class ToolRenderable : IRenderable
    {
        public bool Enabled { get; set; } = true;
        public Material? Material { get; set; }
        public int MeshId => -1;
        public bool IsRegistered { get; set; }
        public Matrix4x4f GetWorldMatrix() => Matrix4x4f.Identity;
    }
}
