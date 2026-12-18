using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using BladeEditor.Host;
using BladeEditor.Projects;
using BladeEngine;
using BladeEngine.Rendering;

namespace BladeEditor;

internal sealed partial class Program
{
    private const float MenuHeight = 27;
    private const uint Ink = EditorUI.Theme.Ink, Secondary = EditorUI.Theme.Secondary,
        Panel = EditorUI.Theme.Surface, Accent = EditorUI.Theme.Selected;
    private readonly ConcurrentQueue<Action> _posted = new();
    private readonly SceneDocument _document = new();
    private CancellationTokenSource? _build;
    private Task? _buildTask;
    private string? _buildOutput, _buildConfiguration;
    private bool _webTarget;
    private BuildSelection? _buildSelection;
    private string? _webPackage;
    private readonly List<string> _buildLog = [];
    private EditorWebOverlayHost _webOverlays = null!;
    private bool _webOverlayHasFocus;
    private EditorNativeServices _native = null!;
    private RenderingSession _renderer = null!;
    private EditorRenderPublisher _publisher = null!;
    private bool _dirty = true, _publish = true, _exit;
    private string _status = "";
    private readonly List<double> _submitted = [];
    private readonly List<double> _intervals = [];
    private string? _package;
    private string? _captureViews;
    private bool _prefabSmoke;
    private bool _assemblySmoke;
    private bool _firstPlayFrame;
    private long _firstPlayPending;

    [System.Runtime.InteropServices.DllImport("BladeEditor.RenderCore.dll")]
    private static extern int BladeKernelLicense_Check(out nint error, out nint details);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint flags);

    // Only the kernel evaluates a seat. A rebuilt Editor may use the same kernel.
    private static int ShowKernelLicense(bool interactive)
    {
        try
        {
            int code = BladeKernelLicense_Check(out nint error, out nint details);
            if (interactive)
            {
                string? message = code == 0 ? System.Runtime.InteropServices.Marshal.PtrToStringUni(details)
                    : System.Runtime.InteropServices.Marshal.PtrToStringUTF8(error);
                MessageBoxW(0, message ?? "Kernel license unavailable.", "Blade Engine", code == 0 ? 0x40u : 0x10u);
            }
            return code;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            if (interactive) WindowsDialogs.ShowError("No commercial kernel license service in this installation.");
            return 25;
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--seal-player", ..])
        {
            try
            {
                if (args.Length is not (4 or 5) || args.Length == 5 && args[4] != "--stream-assets")
                    throw new ArgumentException("Usage: --seal-player <project.bladeproject> <published.exe> <new-folder> [--stream-assets]");
                PlayerPackage.SealPublished(args[1], args[2], args[3], new PackageLog(), args.Length == 5);
                Console.WriteLine(Path.GetFullPath(args[3]));
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
        }
        bool workspaceSmoke = args.Contains("--workspace-smoke");
        bool prefabSmoke = args.Contains("--prefab-smoke");
        bool assemblySmoke = args.Contains("--assembly-smoke");
        bool smoke = args.Contains("--smoke") || workspaceSmoke || prefabSmoke || assemblySmoke;
        string? result = null;
        string? captureViews = null;
        string? project = null;
        string? backend = null;
        bool borderless = false, blocking = false;
        if (args is ["--check-license"] or ["--license-info"])
            return ShowKernelLicense(args[0] == "--license-info");
        try
        {
            if (args is ["--register-project-files"])
            {
                ProjectFileAssociation.Register();
                return 0;
            }
            for (int i = 0; i < args.Length; ++i)
                switch (args[i])
                {
                    case "--project" when i + 1 < args.Length: project = args[++i]; break;
                    case "--backend" when i + 1 < args.Length: backend = args[++i]; break;
                    case "--result" when i + 1 < args.Length: result = Path.GetFullPath(args[++i]); break;
                    case "--capture-views" when smoke && i + 1 < args.Length: captureViews = Path.GetFullPath(args[++i]); break;
                    case "--borderless": borderless = true; break;
                    case "--blocking-present": blocking = true; break;
                    case "--smoke": break;
                    case "--workspace-smoke": break;
                    case "--prefab-smoke": break;
                    case "--assembly-smoke": break;
                    case var path when EditorProjectCatalog.IsManifestPath(path): project = path; break;
                    default: throw new ArgumentException($"Unknown argument '{args[i]}'.");
                }
            if (backend != null && !ProjectGraphicsApis.Available.Contains(backend))
                throw new ArgumentException($"Unknown backend '{backend}'.");
            if ((workspaceSmoke || prefabSmoke || assemblySmoke) && project != null)
                throw new ArgumentException("Workspace smoke creates its own temporary project.");
            if (project == null && !smoke)
            {
                project = RunStartupProjectManager(backend);
                if (project == null) return 0;
            }
            string root = project == null ? "" : EditorProjectCatalog.IsManifestPath(project)
                ? Path.GetDirectoryName(Path.GetFullPath(project))! : Path.GetFullPath(project);
            var backends = root.Length == 0 && backend == null ? ProjectGraphicsApis.Available : ProjectGraphicsApis.ForEditor(root, backend);
            return new Program { _captureViews = captureViews, _prefabSmoke = prefabSmoke, _assemblySmoke = assemblySmoke }.Run(project, backends, borderless, !blocking,
                smoke, workspaceSmoke, result);
        }
        catch (Exception failure)
        {
            if (result != null) File.WriteAllText(result, JsonSerializer.Serialize(new { error = failure.ToString() }));
            if (!smoke) WindowsDialogs.ShowError(failure.Message);
            return 1;
        }
        finally { EditorChromium.Shutdown(); }
    }

    private sealed class PackageLog : IProgress<string>
    {
        public void Report(string message) => Console.WriteLine(message);
    }

    private int Run(string? project, IEnumerable<string> backends, bool borderless, bool allowNonBlocking, bool smoke, bool workspaceSmoke, string? result)
    {
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new EditorSynchronizationContext(_posted));
        using var menus = _editorMenus;
        using var settings = _editorSettings;
        using var document = _document;
        using var computeLifetime = _computeLifetime;
        _surface = _mainSurface;
        using var window = _window = new EditorWindow(borderless, smoke ? 1437u : 1360u, smoke ? 693u : 850u);
        using var webOverlays = _webOverlays = new EditorWebOverlayHost(() => window.Handle);
        if (smoke && !borderless && window.Update(out var initial, out _))
            window.Resize(905 + (uint)Math.Ceiling(532 * initial.Scale), 540 + (uint)Math.Ceiling(153 * initial.Scale));
        using var nativeInput = new NativeViewportInput(window.Handle);
        using var projectFileDrop = new WindowsFileDrop(window.Handle);
        using var native = _native = CreateNativeServices(backends, smoke ? 0u : 60u, _posted.Enqueue);
        string backend = native.GraphicsApi;
        bool nonBlocking = allowNonBlocking && backend == "dx12";
        _nonBlockingWindows = nonBlocking;
        native.EventHandlerFailed = error => { _status = error.Message; _dirty = true; };
        native.EventReceived += ObserveTiming;
        using var renderer = _renderer = new RenderingSession(native);
        native.EnableWindows();
        _mainSurface.RenderingService = native.RenderingService;
        _viewport = renderer.SendEmbed(window.Handle, ViewportKind.Scene, visible: true, nonBlocking: nonBlocking);
        if (_viewport == 0) throw new InvalidOperationException(renderer.LastError ?? "Cannot attach the Editor surface.");
        _input = nativeInput.Handle;
        _publisher = new EditorRenderPublisher(() => document.Scene, document.Camera, () => document.Editor.VisibleLayers)
        {
            ResolveSceneSprite = new SceneUiSpriteCache(document.Workspace).Resolve
        };
        _publisher.Connect(renderer);
        _sceneComponentGizmos.DrawFailed += error => Log(error.Message);
        _publisher.SceneUiFrameChanged += (frame, width, height) =>
        {
            _sceneUiFrame = frame;
            _sceneUiFrameSize = (width, height);
        };
        _publisher.GameCameraAvailabilityChanged += available =>
        {
            if (_gameCameraAvailable == available) return;
            _gameCameraAvailable = available;
            _dirty = true;
        };
        _terrain = new TerrainSceneSculptTool(_document.Workspace);
        _meshSculpt = new MeshSculptSceneTool(_document.Workspace, error => Log(error.Message));
        InitializeDocking(smoke);
        ConnectWorkspace();
        InitializeSettings();
        using var nativeMenus = RegisterNativeMenus();
        window.SetInteractiveResize(bounds => PaintInteractiveResize(_mainSurface, bounds));
        var timeout = Stopwatch.StartNew();
        int phase = 0;
        int lastSmokeCount = -1;
        var lastSmokeProgress = TimeSpan.Zero;
        var smokeViews = new List<object>();
        void RecordSmokeView(string name)
        {
            if (_captureViews != null)
            {
                Directory.CreateDirectory(_captureViews);
                var pixels = EditorNativeServices.ReadViewport(_mainSurface.RenderingService, _mainSurface.Viewport,
                    _mainSurface.RenderWidth, _mainSurface.RenderHeight);
                File.WriteAllBytes(Path.Combine(_captureViews, name + ".rgba"), pixels);
            }
            smokeViews.Add(new { name, frames = _submitted.Count, width = _mainSurface.RenderWidth,
                height = _mainSurface.RenderHeight, quality = _mainSurface.ViewportRenderingPath?.Text,
                elapsedSeconds = timeout.Elapsed.TotalSeconds });
        }
        bool editorUiVerified = false;
        try
        {
            if (project != null) OpenProject(project);
            if (_assemblySmoke)
            {
                VerifyAssemblyUi(result);
                if (result != null) File.WriteAllText(result, JsonSerializer.Serialize(new { status = "passed", backend, assemblyUiVerified = true }));
                return 0;
            }
            if (_prefabSmoke)
            {
                VerifyPrefabUi(result);
                if (result != null) File.WriteAllText(result, JsonSerializer.Serialize(new
                {
                    status = "passed", backend, prefabUiVerified = true, icons = _arrows.Count
                }));
                if (!workspaceSmoke) return 0;
            }
            if (workspaceSmoke)
            {
                VerifyWorkspace(result);
                OpenDockPanel("layers");
                timeout.Restart();
            }
            while (!_exit)
            {
                if (!window.Update(out var bounds, out bool expose))
                {
                    RequestExit();
                    if (!_exit) window.CancelClose();
                    continue;
                }
                native.DrainWindowEvents();
                while (_posted.TryDequeue(out var action)) action();
                window.UiScale = smoke ? 1 : ReadUiScale() * 0.01f;
                UpdateSurfaceBounds(bounds, expose);
                while (window.Read(out var input)) HandleInput(input);
                while (projectFileDrop.TryRead(out var drop)) HandleExternalProjectDrop(drop.Position, drop.Paths);
                TickSceneFly();
                PollFloatingWindows(window.UiScale);
                PollProjectManager();
                if (_openingProject is { } opening)
                {
                    if (opening.Task.IsCompleted)
                    {
                        FinishOpeningProject(opening);
                        _submitted.Clear();
                        _intervals.Clear();
                        timeout.Restart();
                    }
                    else
                    {
                        if (_dirty) Render();
                        window.Wait(16);
                    }
                    continue;
                }
                PollConsole();
                ResumePendingReload();
                bool webOverlayHasFocus = webOverlays.HasFocus;
                _dirty |= webOverlayHasFocus != _webOverlayHasFocus;
                _webOverlayHasFocus = webOverlayHasFocus;
                bool warmingGame = WaitForGamePresentation();
                if (!warmingGame && _livePlay != null && (_play.State == EditorPlayState.Playing || _advancePlay))
                {
                    _advancePlay = false;
                    _livePlay.AdvanceFrame();
                    _publish = true;
                }
                TickRenderingStats();
                TickGlobalIllumination();
                if (bounds.Width == 0 || bounds.Height == 0) webOverlays.Refresh(occluded: true);
                if ((_dirty || _publish) && Surfaces().Any(surface => surface.Bounds.Width != 0 && surface.Bounds.Height != 0))
                    Render();
                UpdateGameWindowInput();
                if (workspaceSmoke && !editorUiVerified && _controlScrollLimits.ContainsKey("layers"))
                {
                    VerifyEditorUI();
                    VerifyNativeMenus();
                    VerifySettingsBrowser();
                    VerifyRuntimeCursor();
                    VerifyProjectBrowsing();
                    VerifyViewportTools();
                    VerifyMultipleDockWindows();
                    VerifyNativeInspectors();
                    VerifyHierarchyMenu();
                    VerifyDirectSceneSave();
                    VerifyConsolePanel();
                    editorUiVerified = true;
                    timeout.Restart();
                    OpenDockPanel("inspector");
                    OpenMenu("File");
                }
                if (smoke)
                {
                    if (_compileTask is { IsCompleted: false })
                    {
                        if (timeout.Elapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException("Script compilation timed out.");
                        window.Wait();
                        continue;
                    }
                    if (_document.Workspace.StartupSceneNeedsCompilation)
                        throw new InvalidOperationException("Startup scripts did not compile. " + _status);
                    // A cold project can compile scripts and material shaders
                    // before both views are ready. Keep the throughput sample
                    // count fixed and detect stalls independently per view.
                    if (_submitted.Count != lastSmokeCount)
                    {
                        lastSmokeCount = _submitted.Count;
                        lastSmokeProgress = timeout.Elapsed;
                    }
                    if (phase == 0 && _submitted.Count >= 5)
                    {
                        RecordSmokeView("Scene");
                        phase++;
                        CloseMenus();
                        OpenDockPanel("game");
                        _submitted.Clear();
                        _intervals.Clear();
                        lastSmokeCount = -1;
                        lastSmokeProgress = TimeSpan.Zero;
                        timeout.Restart();
                    }
                    if (phase == 1 && _submitted.Count >= 80)
                    {
                        RecordSmokeView("Game");
                        break;
                    }
                    if (timeout.Elapsed > TimeSpan.FromSeconds(120) ||
                        (_submitted.Count > 0 && timeout.Elapsed - lastSmokeProgress > TimeSpan.FromSeconds(20)))
                        throw new InvalidOperationException($"Editor smoke timed out. Phase={phase}, timings={_submitted.Count}. {_status}");
                    renderer.SendRedraw(_viewport);
                }
                if (warmingGame) window.Wait(4);
                else if (smoke || (_livePlay != null && _play.State == EditorPlayState.Playing)) Thread.Yield();
                else window.Wait(Surfaces().Any(surface => surface.SceneFlyAnchor != null) ? 16u : 50u);
            }
            if (smoke && (phase != 1 || _submitted.Count < 80))
                throw new InvalidOperationException("The Editor closed before rendering both Scene and Game.");
            if (workspaceSmoke && (!editorUiVerified || _renderWidth != 640 || _renderHeight != 360 || !_game))
                throw new InvalidOperationException("The Layers panel or fixed Game output did not pass verification.");
            double[] submissions = _submitted.Skip(10).Order().ToArray();
            double[] intervals = _intervals.Skip(10).Order().ToArray();
            if (result != null) File.WriteAllText(result, JsonSerializer.Serialize(new
            {
                status = "passed", backend, borderless, nonBlocking, viewports = native.AttachedViewports,
                smokeViews,
                frames = _submitted.Count, published = native.PublishedFrames, scene = document.Scene.Name,
                workspaceVerified = workspaceSmoke,
                editorUiVerified,
                objects = document.Scene.Objects.Count, width = _bounds.Width, height = _bounds.Height,
                viewportWidth = _viewportWidth, viewportHeight = _viewportHeight,
                renderWidth = _renderWidth, renderHeight = _renderHeight,
                medianSubmitMilliseconds = submissions.ElementAtOrDefault(submissions.Length / 2),
                medianFrameMilliseconds = intervals.ElementAtOrDefault(intervals.Length / 2),
                wpfLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
                    assembly.GetName().Name is "PresentationFramework" or "PresentationCore")
            }));
            return 0;
        }
        finally
        {
            if (_openingProject is { } opening)
            {
                opening.Cancellation.Cancel();
                try { opening.Task.GetAwaiter().GetResult(); }
                catch (Exception error) { Debug.WriteLine(error); }
                opening.Cancellation.Dispose();
            }
            ReleaseSettingsPages();
            CloseProjectManager();
            ClosePagePreviews();
            StopSceneFly();
            _builtInObjectCommands?.Dispose();
            _computeLifetime.Cancel();
            _vtImport?.Cancel();
            FinishOnUi(_vtTask);
            _build?.Cancel();
            _buildTask?.GetAwaiter().GetResult();
            _build?.Dispose();
            _scriptCancellation?.Cancel();
            FinishOnUi(_compileTask);
            _scriptCancellation?.Dispose();
            FinishOnUi(_play.StopAsync());
            _assetWatch?.Dispose();
            _editorLayers.Dispose();
            _publisher.Disconnect();
            foreach (var surface in _floatingSurfaces.Values.ToArray()) CloseFloatingWindow(surface);
            _floatingSurfaces.Clear();
            renderer.SendCloseRender(_viewport);
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private async void ToggleWebPreview()
    {
        try { await _webOverlays.TogglePreviewAsync(WebPreviewInsets()); }
        catch (Exception failure) { Log(failure.Message); }
    }

    private Extensibility.EditorWebOverlayInsets WebPreviewInsets() =>
        new(8, (int)Math.Ceiling(_menuBarHeight * _window.UiScale) + 8, 8, 30);

    private static EditorNativeServices CreateNativeServices(IEnumerable<string> backends, uint idleFrameRate, Action<Action> post)
    {
        var failures = new List<Exception>();
        foreach (string backend in backends)
        {
            try { return new EditorNativeServices(backend, post, idleFrameRateLimit: idleFrameRate); }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            { failures.Add(new IOException($"{backend}: {error.Message}", error)); }
        }
        throw new AggregateException("Could not initialize any configured graphics API.", failures);
    }

    private void ObserveTiming(uint kind, ReadOnlyMemory<byte> payload)
    {
        if (kind == 0x100da && payload.Length == sizeof(ulong) + RenderFrameTiming.PayloadSize)
        {
            ulong binding = BinaryPrimitives.ReadUInt64LittleEndian(payload.Span);
            var window = _floatingSurfaces.Values.FirstOrDefault(surface => surface.Viewport == binding);
            if (window != null)
            {
                var windowTiming = RenderFrameTiming.Parse(payload.Span[sizeof(ulong)..]);
                window.LastTiming = windowTiming;
                if (window.Game && window.ViewportWidth > 0) ObserveStatsWindow(binding, windowTiming);
            }
            return;
        }
        if (kind == ViewportRenderingPath.Message)
        {
            foreach (var surface in Surfaces())
                if (ViewportRenderingPath.Read(surface.Viewport, payload.Span) is { } path && surface.ViewportRenderingPath != path)
                {
                    surface.ViewportRenderingPath = path;
                    _dirty = true;
                    break;
                }
        }
        if (kind == VirtualTextureDiagnostics.Event)
        {
            _vtDiagnostics = VirtualTextureDiagnostics.Parse(payload.Span);
            _vtStatus = _vtDiagnostics?.Reason ?? "The renderer returned invalid residency data.";
            _dirty = true;
        }
        if (kind == GlobalIlluminationDiagnostics.Message && GlobalIlluminationDiagnostics.TryRead(payload.Span, out var gi))
            ObserveGlobalIllumination(gi);
        if (kind == FsrStatusEvent.Message) ObserveFsrStatus(payload.Span);
        bool floatingGame = _floatingSurfaces.Values.Any(surface => surface.Game && surface.ViewportWidth > 0 &&
            surface.Bounds.Width > 0 && surface.Bounds.Height > 0);
        if (!floatingGame && kind == RenderCommands.MsgFrameResult && payload.Length == 12 && _statsTiming == null)
        {
            var result = RenderDataSerializer.ParseFrameResult(payload.Span);
            _statsHistory.Add(result.FrameTimeMs, result.DrawCallCount);
            _statsReceivedAt = Stopwatch.GetTimestamp();
        }
        if (kind != RenderCommands.MsgFrameTiming || payload.Length != RenderFrameTiming.PayloadSize) return;
        var timing = RenderFrameTiming.Parse(payload.Span);
        if (!floatingGame) ObserveStatsWindow(_mainSurface.Viewport, timing);
        _intervals.Add(timing.FrameIntervalMs);
        _submitted.Add(timing.CpuSubmitWaitMs);
        if (_intervals.Count > 200) { _intervals.RemoveAt(0); _submitted.RemoveAt(0); }
    }

    private sealed record OpeningProject(string Name, CancellationTokenSource Cancellation, Task<SceneDocument.PreparedProject> Task);
    private OpeningProject? _openingProject;

    private void OpenProject(string path)
    {
        var launch = EditorProjectCatalog.IsManifestPath(path) ? EditorProjectCatalog.OpenManifest(path)
            : EditorProjectCatalog.OpenFolder(path);
        var manifest = launch.ManifestPath ?? throw new InvalidDataException("A project manifest is required.");
        // Creating a default scene requires access to the editor thread's world.
        if (launch.IsNew)
        {
            ActivateProject(SceneDocument.PrepareProject(manifest, true, CancellationToken.None));
            return;
        }
        StopSceneFly();
        var cancellation = new CancellationTokenSource();
        _openingProject = new(Path.GetFileNameWithoutExtension(manifest), cancellation,
            Task.Run(() => SceneDocument.PrepareProject(manifest, false, cancellation.Token), cancellation.Token));
        _dirty = true;
    }

    private void FinishOpeningProject(OpeningProject opening)
    {
        _openingProject = null;
        _dirty = _publish = true;
        bool switching = _document.Manifest != null;
        try
        {
            var prepared = opening.Task.GetAwaiter().GetResult();
            if (!opening.Cancellation.IsCancellationRequested) ActivateProject(prepared);
        }
        catch (OperationCanceledException) when (opening.Cancellation.IsCancellationRequested) { }
        catch (Exception error) when (switching) { Log(error.Message); }
        finally { opening.Cancellation.Dispose(); }
    }

    private void ActivateProject(SceneDocument.PreparedProject prepared)
    {
        ClosePagePreviews();
        ResetRenderingStats();
        _giPaths.Clear();
        _fsrByView.Clear();
        _selectedSettingsTag = _selectedGraphicsApi = null;
        ReleaseSettingsPages();
        string directory = prepared.Project.RootDirectory;
        var previousDirectory = Path.GetDirectoryName(_document.Manifest);
        if (!_native.SetProjectRoot(directory))
            throw new IOException(_native.LastError ?? "Cannot load the project render pipeline.");
        try { _document.Open(prepared); }
        catch
        {
            _native.SetProjectRoot(previousDirectory ?? "");
            throw;
        }
        LoadConsolePreferences(directory);
        LoadEditorLayers(directory);
        _computePath = null;
        _computeImport = null;
        ClearComputeOutput();
        _assetFolder = Guid.Empty;
        _assetSearch = "";
        _assetClick = null;
        _projectGrid = false;
        _projectScrollIntoView = null;
        InvalidateProjectThumbnails();
        _projectPress = null;
        ClearProjectDrag();
        _package = null;
        _buildOutput = _buildConfiguration = null;
        _buildSelection = null;
        _webTarget = false;
        _webPackage = null;
        _buildLog.Clear();
        var pipeline = File.Exists(PipelinePath) ? RenderPipelineAsset.Load(PipelinePath) : new RenderPipelineAsset();
        if (!pipeline.Apply(_renderer))
            throw new IOException(_renderer.LastError ?? "Cannot apply the project rendering pipeline.");
        SetActivePipeline(pipeline);
        LoadViewportSettings(directory);
        LoadVirtualTextureSettings(directory);
        LoadGiSettings();
        if (FindDockPanel("scene") == null && FindDockPanel("game") == null) OpenDockPanel("scene");
        SceneChanged();
        WatchAssets();
        if (_document.Workspace.StartupSceneNeedsCompilation || prepared.HasScripts)
            CompileScripts(refreshAssets: false);
    }

    private void SceneChanged()
    {
        _status = "";
        _dirty = _publish = true;
        _publisher.InvalidateContent();
        _publisher.InvalidateCamera();
    }

    private void HandleInput(EditorWindow.Input input)
    {
        if (_openingProject is { } opening)
        {
            if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape)
            {
                opening.Cancellation.Cancel();
                if (_document.Manifest == null) RequestExit();
            }
            return;
        }
        bool doubleClick = input.Kind == EditorWindow.InputKind.PointerDoubleClick;
        if (doubleClick) input = input with { Kind = EditorWindow.InputKind.PointerDown };
        try { DispatchInput(input, doubleClick); }
        finally { TrackEditorCursor(input); }
    }

    private void DispatchInput(EditorWindow.Input input, bool doubleClick)
    {
        if (input.Kind == EditorWindow.InputKind.FocusLost) _sceneViewportFocused = false;
        else if (input.Kind == EditorWindow.InputKind.PointerDown)
            _sceneViewportFocused = _bounds.Scale > 0 && _edit == null && !MenuOpen &&
                IsPanelAt("scene", input.X / _bounds.Scale, input.Y / _bounds.Scale);
        if (_edit != null && HandleTextInput(input)) return;
        if (input.Kind == EditorWindow.InputKind.Text && input.Character == 19 && _edit == null && CanEditHierarchy)
        {
            try { SaveScene(false); }
            catch (Exception error) { Log(error.Message); }
            return;
        }
        if (HandleActiveDockInput(input)) return;
        if (HandleConsoleSettingsInput(input)) return;
        if (BeginDockSplitterDrag(input)) return;
        if (HandleProjectPointer(input, doubleClick) || HandleMenuInput(input) || HandleConsoleInput(input) || HandleSettingsInput(input) || HandleInspectorInput(input) ||
            HandleEditorUIInput(input) || HandleDockInput(input) ||
            HandleHierarchyInput(input) || HandleScenePaletteInput(input) || HandleSceneInput(input)) return;
        if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape)
        {
            if (MenuOpen) CloseMenus();
            else if (_document.Workspace.EditingPrefab) ExitPrefabShortcut();
            else if (_surface.IsMain && !_document.Workspace.IsPlaying) RequestExit();
        }
        ActivateEditorHit(input);
    }

    private void ActivateEditorHit(EditorWindow.Input input)
    {
        if (input.Kind != EditorWindow.InputKind.PointerUp || input.Button != 0 || _bounds.Scale <= 0) return;
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        foreach (var area in _hit.AsEnumerable().Reverse())
        {
            if (x < area.X || y < area.Y || x >= area.X + area.W || y >= area.Y + area.H) continue;
            try { using var scope = _document.EnterScope(); area.Action(); }
            catch (Exception error) { _status = error.Message; }
            _dirty = true;
            break;
        }
    }

    private void Render()
    {
        long started = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
        double interval = _lastEditorRender == 0 ? 0 : Stopwatch.GetElapsedTime(_lastEditorRender, started).TotalMilliseconds;
        _lastEditorRender = started;
        double tools = 0, publish = 0;
        bool repaint = _dirty;
        _dirty = _publish = false;
        using var scope = _document.EnterScope();
        if (repaint)
        {
            ReleaseClosedSettingsPages();
            ReconcileFloatingWindows();
        }
        var previous = _surface;
        try
        {
            _renderer.RenderEditorFrame(() =>
            {
                if (repaint)
                {
                    foreach (var surface in Surfaces())
                    {
                        _surface = surface;
                        if (surface.Bounds.Width != 0 && surface.Bounds.Height != 0) Paint();
                    }
                }
                if (_openingProject != null) return;
                var sceneWindow = VisibleSceneWindow();
                _surface = sceneWindow ?? _mainSurface;
                long beforeTools = Stopwatch.GetTimestamp();
                UpdateSceneTools();
                long beforePublish = Stopwatch.GetTimestamp();
                tools = Stopwatch.GetElapsedTime(beforeTools, beforePublish).TotalMilliseconds;
                PublishVisibleViews(sceneWindow);
                publish = Stopwatch.GetElapsedTime(beforePublish).TotalMilliseconds;
            });
        }
        finally { _surface = previous; }
        _renderer.SetEditorFrameMetrics(new(interval, double.NaN, double.NaN, tools, publish,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocated));
        if (!_renderer.IsConnected) throw new InvalidOperationException(_renderer.LastError ?? "Lost the renderer.");
        if (_firstPlayFrame && _livePlay != null && _renderer.HasRuntimeFrame && _play.State == EditorPlayState.Playing)
        {
            _firstPlayFrame = false;
            if (GameWindowVisible() && _native.GamePresentationPending)
                _firstPlayPending = Stopwatch.GetTimestamp();
        }
    }

    private bool GameWindowVisible() => Surfaces().Any(surface => surface.Game &&
        surface.ViewportWidth > 0 && surface.ViewportHeight > 0 && surface.Bounds.Width > 0 && surface.Bounds.Height > 0);

    private bool WaitForGamePresentation()
    {
        if (_firstPlayPending == 0) return false;
        // Pump input, UI, window events and Play controls during first-use
        // compilation. Never keep an invisible or failed surface on this path.
        bool playing = _livePlay != null && _play.State == EditorPlayState.Playing;
        if (playing && _renderer.IsConnected && GameWindowVisible() && _native.GamePresentationPending)
        {
            if (Stopwatch.GetElapsedTime(_firstPlayPending) < TimeSpan.FromSeconds(30)) return true;
            Log("The first Game frame has not presented in 30 seconds. Play will continue.");
        }
        _firstPlayPending = 0;
        if (playing) _livePlay!.RestartFrameClock();
        return false;
    }

    private DockSurface? VisibleSceneWindow() => Surfaces().FirstOrDefault(surface => !surface.Game &&
        surface.ViewportWidth > 0 && surface.ViewportHeight > 0 && surface.Bounds.Width > 0 && surface.Bounds.Height > 0);

    private void PublishVisibleViews(DockSurface? sceneWindow)
    {
        // Game previews before Play and after Stop use the editor snapshot.
        // A detached Scene window must continue receiving the live Play world.
        if (sceneWindow == null && _livePlay != null && _renderer.HasRuntimeFrame &&
            _play.State is EditorPlayState.Playing or EditorPlayState.Paused)
            _publisher.RefreshGameCameraAvailability();
        else
            _publisher.Flush();
    }

    private void Paint()
    {
        if (_openingProject is { } opening)
        {
            _window.Begin();
            float available = _bounds.Width / _bounds.Scale;
            float y = _bounds.Height / _bounds.Scale * .5f;
            float left = Math.Max(16, (available - 340) * .5f);
            Text(left, y - 30, available - left - 12, 28, $"Opening {opening.Name}…", Ink);
            Text(left, y, available - left - 12, 24, "Loading assets and scene    ·    Esc to cancel", Secondary, EditorUI.Theme.Font);
            _window.Commit(_surface.RenderingService, _viewport, 0, 0, 0, 0, 0, 0, false);
            return;
        }
        _gizmoDirty = true;
        _hit.Clear();
        _projectHits.Clear();
        _projectSplitter = default;
        _projectContent = _projectResults = default;
        _inspectorAssetDrops.Clear();
        _surface.InspectorSliders.Clear();
        _surface.InspectorContextHits.Clear();
        _surface.Console = null;
        _surface.InspectorMaxScroll = null;
        _inspectorScriptDrop = null;
        _buttonCursorBounds.Clear();
        _viewportButtons.Clear();
        _scenePaletteTools.Clear();
        _scenePalette = _scenePaletteGrip = default;
        _controlHits.Clear();
        _controlScrollLimits.Clear();
        _window.Begin();
        float scale = _bounds.Scale;
        float width = _bounds.Width / scale, height = _bounds.Height / scale;
        var menuBar = _surface.IsMain ? LayoutMenuBar(width) : new MenuBar([], [], default, 0);
        _menuBarHeight = menuBar.Height;
        Fill(0, 0, width, _menuBarHeight, EditorUI.Theme.Menu);
        Fill(0, _menuBarHeight - 1, width, 1, EditorUI.Theme.Divider);
        if (_window.IsBorderless) Button(width - 60, 0, 52, "Close", RequestExit);
        if (_surface.IsMain) DrawWorkspaceToolbar(width);
        DrawDockWorkspace(width, height);
        DrawGameCameraNotice();
        DrawProjectDropTarget();
        DrawDockDrop();
        string? hint = EditorUITooltip();
        Text(8, height - 22, width - 16, 22,
            !string.IsNullOrEmpty(hint) ? hint : _status.Length != 0 ? _status : _document.Scene.Name, Secondary, EditorUI.Theme.Font);
        DrawConsoleSettings(width, height);
        DrawMenuBar(width, menuBar);
        if (_surface.IsMain)
        {
            _webOverlays.Refresh(occluded: MenuOpen || _edit != null || _consoleSettings?.Surface == _surface);
            _webOverlays.SetPreviewInsets(WebPreviewInsets());
        }
        if (_edit != null)
        {
            _window.BeginOverlay();
            DrawTextInput(Math.Max(0, (width - 425) / 2));
        }
        RefreshEditorCursor();

        var view = _dockViewport;
        bool show = _document.Manifest != null;
        int xPixels = Math.Clamp((int)(view.X * scale), 0, (int)_bounds.Width);
        int yPixels = Math.Clamp((int)(view.Y * scale), 0, (int)_bounds.Height);
        int wPixels = show ? Math.Clamp((int)(view.W * scale), 0, (int)_bounds.Width - xPixels) : 0;
        int hPixels = show ? Math.Clamp((int)(view.H * scale), 0, (int)_bounds.Height - yPixels) : 0;
        float dpi = scale * 96 / _window.UiScale;
        if (wPixels == 0 || hPixels == 0) wPixels = hPixels = 0;
        int renderWidth = wPixels, renderHeight = hPixels;
        if (_game && wPixels > 0)
        {
            (_lastGameWidth, _lastGameHeight, _lastGameDpi) = (wPixels, hPixels, dpi);
            var metrics = _gameView.Resolve(wPixels, hPixels, dpi);
            xPixels += (wPixels - metrics.DisplayWidth) / 2;
            yPixels += (hPixels - metrics.DisplayHeight) / 2;
            (wPixels, hPixels) = (metrics.DisplayWidth, metrics.DisplayHeight);
            (renderWidth, renderHeight, dpi) = (metrics.Width, metrics.Height, metrics.Dpi);
        }
        _viewportWidth = wPixels;
        _viewportHeight = hPixels;
        _renderWidth = renderWidth;
        _renderHeight = renderHeight;
        _viewportX = xPixels;
        _viewportY = yPixels;
        _surface.RenderDpi = dpi;
        if (renderWidth > 0 && renderHeight > 0)
        {
            if (_game) _publisher.SetGameViewportSize(renderWidth, renderHeight, dpi);
            else _publisher.SetSceneViewportSize(renderWidth, renderHeight, dpi);
        }
        _window.Commit(_surface.RenderingService, _viewport, xPixels, yPixels, wPixels, hPixels, renderWidth, renderHeight, _game);
    }

    private void UpdateGameWindowInput()
    {
        var game = _document.Workspace.IsPlaying ? Surfaces().FirstOrDefault(surface => surface.Game &&
            surface.ViewportWidth > 0 && surface.ViewportHeight > 0 && surface.Bounds.Width != 0 && surface.Bounds.Height != 0 &&
            surface.Edit == null && surface.OpenMenuPath == null && surface.Window.IsForeground &&
            (!surface.IsMain || !_webOverlayHasFocus)) : null;
        if (game == null)
        {
            if (_renderer.GameInputBinding == 0) return;
            _renderer.RemoveGameInputContext(_renderer.GameInputBinding);
            _renderer.SetComposedInputViewport(0, 0, 0, 0, 0);
            return;
        }
        if (_renderer.GameInputBinding != game.Viewport) _renderer.SetGameInputContext(game.Viewport, game.Input);
        _renderer.SetComposedInputViewport(game.ViewportX, game.ViewportY, game.ViewportWidth, game.ViewportHeight,
            game.RenderDpi, game.RenderWidth, game.RenderHeight);
    }

    private void StartBuild(bool run)
    {
        if (_build != null || _document.Manifest is not { } manifest) return;
        var selection = _buildSelection ?? BuildSelection.Load(_document.Workspace.Project!);
        bool web = _webTarget;
        string? config = web ? null : _buildConfiguration ?? PlayerBuild.Configurations().FirstOrDefault()
            ?? throw new IOException("Player SDK is unavailable.");
        string output = _buildOutput ?? Path.Combine(Path.GetDirectoryName(manifest)!, "Build", "Packages");
        var cancellation = _build = new CancellationTokenSource();
        if (web) _webPackage = null;
        else _package = null;
        _buildLog.Clear();
        _status = web ? "Building Web Player…" : "Building Player…";
        _buildTask = Task.Run(async () =>
        {
            string? package = null;
            string status;
            try
            {
                var log = new BuildLog(line => _posted.Enqueue(() =>
                {
                    if (_buildLog.Count >= 2000) _buildLog.RemoveRange(0, 100);
                    _buildLog.Add(line);
                    _status = line;
                    _dirty = true;
                }));
                string entry = web
                    ? WebPlayerBuild.Package(manifest, output, selection, log, cancellation.Token)
                    : await PlayerBuild.PackageSelectionAsync(manifest, output, config!, log, cancellation.Token, selection);
                package = Path.GetDirectoryName(entry)!;
                if (run && web) Process.Start(new ProcessStartInfo(entry) { UseShellExecute = true })?.Dispose();
                else if (run) PlayerKeys.Run(Path.GetDirectoryName(Path.GetFullPath(manifest))!, entry);
                status = $"Package ready in {package}";
            }
            catch (OperationCanceledException) { status = "Build cancelled."; }
            catch (Exception error) { status = error.Message; }
            _posted.Enqueue(() =>
            {
                _build = null;
                _buildTask = null;
                cancellation.Dispose();
                if (web) _webPackage = package;
                else _package = package;
                _buildLog.Add(status);
                _status = status;
                _dirty = true;
            });
        });
    }

    private void Button(float x, float y, float width, string title, Action action, bool selected = false)
    {
        if (!ClipRow(x, y, ref width, 26)) return;
        DrawBox(new(x, y, width, 26), selected ? Accent : EditorUI.Theme.Control, EditorUI.Theme.Divider);
        Text(x + 8, y, width - 12, 26, title, Ink, EditorUI.Theme.Font);
        _hit.Add((x, y, width, 26, action));
        _buttonCursorBounds.Add(new(x, y, width, 26));
    }

    private void Fill(float x, float y, float w, float h, uint color)
    {
        if (w > 0 && h > 0) _window.Paint(x, y, w, h, color);
    }

    private void Text(float x, float y, float w, float h, string value, uint color, float font = EditorUI.Theme.Body)
    {
        if (value.Length != 0 && ClipRow(x, y, ref w, h)) _window.Paint(x, y, w, h, color, value, font);
    }

    private sealed class BuildLog(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
