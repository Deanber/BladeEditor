using System.Collections.Concurrent;
using BladeEditor.Diagnostics;
using BladeEditor.Host;
using BladeEditor.Projects;
using BladeEngine;
using BladeEngine.Rendering;

namespace BladeEditor;

internal sealed partial class Program
{
    private readonly EditorPlaySession _play = new();
    private EditorRuntimeSession? _livePlay;
    private RenderPipelineAsset? _pipeline;
    private bool _advancePlay;
    private Task? _compileTask;
    private CancellationTokenSource? _scriptCancellation;
    private ProjectAssetMonitor? _assetWatch;
    private Guid _assetFolder;
    private bool _packages;

    private void ConnectWorkspace()
    {
        var scene = _document.Editor;
        var workspace = _document.Workspace;
        workspace.RegisterEditorMenus = RegisterProjectEditorExtensions;
        var objectCommands = BuiltInObjectCreationMenus.Register(_editorMenus, scene, workspace,
            () => workspace.Project != null && !workspace.IsPlaying);
        _builtInObjectCommands = objectCommands;
        _editorMenus.Changed += (_, _) => _dirty = true;
        scene.RenderChanged += () => { _publisher.InvalidateContent(); _gizmoDirty = _publish = true; };
        scene.SceneCameraChanged += () => { _publisher.InvalidateCamera(); _gizmoDirty = _publish = true; };
        scene.TransformPreviewChanged += affectsUi => { _publisher.InvalidateTransform(affectsUi); _publish = _dirty = true; };
        scene.ContentChanged += () => { _checkedPrefab = null; _dirty = true; };
        scene.SelectionChanged += () =>
        {
            _checkedPrefab = null;
            CancelObjectGesture();
            CancelSculptStroke();
            if (scene.Selection is not { } owner || _activeSculptTool?.CanUse(owner) == false) _activeSculptTool = null;
            if (scene.Selection is { } selection)
            {
                _hierarchyExpanded = true;
                for (var parent = selection.Parent; parent != null; parent = parent.Parent)
                    _collapsedHierarchy.Remove(parent);
            }
            InvalidateObjectInspector();
            _panelScroll.Remove("inspector");
            _gizmoDirty = _dirty = true;
        };
        scene.HierarchyChanged += InvalidateObjectInspector;
        scene.InspectorChanged += InvalidateObjectInspector;
        workspace.SceneChanged += () => { _dirty = _publish = true; };
        workspace.AssetsChanged += () => { InvalidateProjectThumbnails(); _importerView = null; _assemblyView = null; _materialCache = null; InvalidateObjectInspector(); };
        workspace.SettingsChanged += InvalidateObjectInspector;
        workspace.SelectionChanged += () => { _panelScroll.Remove("inspector"); _dirty = true; };
        _play.StateChanged += () =>
        {
            if (_play.State is EditorPlayState.Starting or EditorPlayState.Stopping or EditorPlayState.Stopped)
            {
                _firstPlayFrame = _play.State == EditorPlayState.Starting;
                _firstPlayPending = 0;
                ResetRenderingStats();
            }
            _native.SetLegacyInputActive(_livePlay != null && (_play.State is EditorPlayState.Playing or EditorPlayState.Paused));
            _dirty = _publish = _advancePlay = true;
        };
        _play.Failed += Log;
    }

    private void WatchAssets()
    {
        _assetWatch?.Dispose();
        if (EditorPrefs.GetBool(EditorUserPreferences.AutoRefresh, true) && _document.Workspace.Project is { } project)
            _assetWatch = new ProjectAssetMonitor(project.Assets.AssetsDirectory, action => _posted.Enqueue(action),
                _document.Workspace.RefreshAssets, Log);
    }

    private async Task CompileRuntimeAsync(CancellationToken cancellation, bool refreshAssets)
    {
        try
        {
            bool accepted = await _document.Workspace.CompileScriptsAsync(Log, cancellation, refreshAssets);
            if (accepted) _status = "Project scripts loaded.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { Log(error.ToString()); }
        finally { _dirty = _publish = true; }
    }

    private void CompileScripts() => CompileScripts(refreshAssets: true);

    private void ResumePendingReload()
    {
        if (_document.Workspace.ReloadPending && !EditorApplication.IsReloadAssembliesLocked &&
            !_document.Workspace.EditingPrefab && _play.State == EditorPlayState.Stopped)
            CompileScripts();
    }

    private void CompileScripts(bool refreshAssets)
    {
        if (_document.Manifest == null || _document.Workspace.IsPlaying || _compileTask is { IsCompleted: false }) return;
        _scriptCancellation?.Dispose();
        _scriptCancellation = new CancellationTokenSource();
        _compileTask = CompileRuntimeAsync(_scriptCancellation.Token, refreshAssets);
    }

    private async void StartPlay()
    {
        var workspace = _document.Workspace;
        if (workspace.Project is not { } project || workspace.EditingPrefab || _play.State != EditorPlayState.Stopped) return;
        try
        {
            if (project.StartupPage != Guid.Empty)
            {
                var page = project.Assets.LoadPage(project.StartupPage);
                await _play.StartAsync(() => _pagePlay = new PagePlaySession(page, PageOptionsAsync(page)));
                return;
            }
            if (workspace.NeedsScriptCompilation) CompileScripts();
            if (_compileTask != null) await _compileTask;
            if (workspace.StartupSceneNeedsCompilation || workspace.NeedsScriptCompilation)
            {
                Log(workspace.ReloadPending ? "Unlock assembly reload before starting Play." :
                    "Resolve the project script build errors before starting Play.");
                return;
            }
            OpenDockPanel("game");
            await _play.StartAsync(() => _livePlay = new EditorRuntimeSession(_document.Editor, workspace,
                new RuntimeLaunchRequest(_document.Scene, _renderer)
                {
                    ProjectDirectory = project.RootDirectory,
                    ScriptAssemblyPath = workspace.ScriptAssemblyPath,
                    TargetFrameRate = project.Settings.TargetFrameRate,
                    RenderPipeline = _pipeline,
                    SessionPolicyFactory = workspace.CreatePlayRuntimePolicy()
                }, () => new DesktopWindow(
                    (FindDockPanel("game") is { } game && SurfaceFor(game.Tree) is { } surface
                        ? surface.Window : _mainSurface.Window).Handle)));
        }
        catch (Exception error) { Log(error.ToString()); }
        finally { _livePlay = null; _pagePlay = null; _dirty = true; }
    }

    private void FinishOnUi(Task? task)
    {
        while (task is { IsCompleted: false })
        {
            while (_posted.TryDequeue(out var action)) action();
            _window.Wait();
        }
        task?.GetAwaiter().GetResult();
        while (_posted.TryDequeue(out var completion)) completion();
    }

    private void Log(string message)
    {
        EditorDebug.Log(message);
        _status = message.Split('\n', 2)[0];
        _dirty = true;
    }

    private bool CanChangeDocument()
    {
        if (_compileTask is { IsCompleted: false } || _build is not null || _vtImport != null || _play.State != EditorPlayState.Stopped)
        {
            Log("Stop the current operation before changing projects or scenes.");
            return false;
        }
        if (_document.Workspace.EditingPrefab) LeavePrefab();
        return !_document.Workspace.HasUnsavedChanges ||
            WindowsDialogs.Confirm(_window.Handle, "Discard unsaved changes to the current scene?");
    }

    private void RequestExit()
    {
        if (_document.Workspace.HasUnsavedDocuments &&
            !WindowsDialogs.Confirm(_window.Handle, "Exit and discard unsaved scene or prefab changes?")) return;
        _exit = true;
    }

    private void SaveScene(bool saveAs)
    {
        var workspace = _document.Workspace;
        if (workspace.Project is not { } project || workspace.IsPlaying) return;
        if (saveAs)
        {
            if (WindowsDialogs.SaveScene(_window.Handle, project.Assets.AssetsDirectory) is not { } path) return;
            workspace.SaveScene(path, File.Exists(path));
        }
        else workspace.SaveCurrentScene();
        Log($"Saved {workspace.ActivePrefab?.Name ?? workspace.ActiveScene?.Name ?? _document.Scene.Name}");
    }

    private sealed class EditorSynchronizationContext(ConcurrentQueue<Action> posted) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => posted.Enqueue(() => callback(state));
    }
}
