using System.IO;
using BladeEditor.Extensibility;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    private readonly EditorScene _scene;
    private SceneEditHistory _sceneHistory = new();
    private bool _applyingSceneHistory;
    private bool _refreshAssetsAfterPlay;
    private Guid? _sceneId;
    private Guid? _selectedId;
    private bool _selectedBuiltIn;

    internal EditorProject? Project { get; private set; }
    internal AssetImporterRegistry? AssetImporters { get; }
    internal IReadOnlyList<string> LayerNames => Project?.Settings.LayerNames ?? ProjectSettings.DefaultLayerNames;
    internal ProjectAsset? ActiveScene => _sceneId is { } id ? Project?.Assets.Find(id) : null;
    internal AssetCatalog Packages { get; private set; } = new(Path.Combine(AppContext.BaseDirectory, "Packages"), builtIn: true);
    internal ProjectAsset? Selection => _selectedId is { } id
        ? (_selectedBuiltIn ? Packages : Project?.Assets)?.Find(id) : null;
    internal bool HasUnsavedChanges { get; private set; }
    internal bool CanUndoSceneEdit => _sceneHistory.CanUndo;
    internal bool CanRedoSceneEdit => _sceneHistory.CanRedo;
    internal event Action? ProjectChanged;
    internal event Action? SettingsChanged;
    internal event Action? AssetsChanged;
    internal event Action? SceneChanged;
    internal event Action? SelectionChanged;

    internal ProjectWorkspace(EditorScene scene, AssetImporterRegistry? importers = null)
    {
        _scene = scene;
        AssetImporters = importers;
        Packages.SetImporters(importers);
        Packages.Refresh();
        scene.ContentChanged += RecordSceneEdit;
        scene.SelectionChanged += () =>
        {
            if (scene.Selection != null)
                Select(null);
        };
        ResetSceneHistory();
    }

    internal void SetProject(EditorProject project, AssetCatalog packages, AssetCatalog.PreparedScene? startup)
    {
        RequireMainStage();
        var world = _scene.Scene.World!;
        var previousAssetFiles = world.AssetFiles;
        world.AssetFiles = project.CreateAssetFiles();
        using var assetScope = world.EnterScope();
        _scripts?.Assembly.Unregister();
        Guid? pendingStartup = null;
        try
        {
            Scene scene;
            try
            {
                scene = startup == null ? CreateUntitledScene(project) : startup.Load();
            }
            catch (SceneComponentNotRegisteredException error) when (error.ComponentId.StartsWith("script:", StringComparison.Ordinal))
            {
                pendingStartup = startup!.Id;
                scene = CreateUntitledScene(project);
            }
            _scene.ReplaceScene(scene);
        }
        catch
        {
            world.AssetFiles = previousAssetFiles;
            _scripts?.Assembly.Register();
            throw;
        }
        DisposeScripts();
        Project = project;
        project.Assets.SetImporters(AssetImporters);
        packages.SetImporters(AssetImporters);
        Packages = packages;
        RefreshMaterialBindings();
        _pendingScriptScene = pendingStartup;
        _sceneId = pendingStartup.HasValue ? null : startup?.Id;
        _selectedId = null;
        HasUnsavedChanges = false;
        ResetSceneHistory();
        _scene.SetLayerNames(LayerNames);
        _scene.SetAllLayersVisible(true);
        ProjectChanged?.Invoke();
        SceneChanged?.Invoke();
        SelectionChanged?.Invoke();
    }

    internal void OpenScene(Guid id)
    {
        RequireMainStage();
        using var assetScope = _scene.Scene.World!.EnterScope();
        var scene = RequireProject().Assets.LoadScene(id);
        _scene.ReplaceScene(scene);
        RefreshMaterialBindings();
        _pendingScriptScene = null;
        _sceneId = id;
        HasUnsavedChanges = false;
        ResetSceneHistory();
        SceneChanged?.Invoke();
    }

    internal void NewScene()
    {
        RequireMainStage();
        _scene.ReplaceScene(CreateUntitledScene(Project));
        _pendingScriptScene = null;
        _sceneId = null;
        HasUnsavedChanges = true;
        ResetSceneHistory();
        SceneChanged?.Invoke();
    }

    internal void SaveCurrentScene()
    {
        if (EditingPrefab) { SavePrefab(); return; }
        var assets = RequireProject().Assets;
        if (_sceneId is { } id && assets.FindExistingScenePath(id) is { } current)
        {
            try { SaveScene(current, overwrite: true); return; }
            catch (IOException) when (!File.Exists(current)) { }
        }

        string name = _scene.Scene.Name.Trim();
        if (name.Length == 0) name = "Untitled";
        string file = name + AssetCatalog.SceneExtension;
        try { ProjectFiles.ValidateName(file); }
        catch (ArgumentException) { file = "Untitled" + AssetCatalog.SceneExtension; }
        SaveScene(Path.Combine(assets.AssetsDirectory, file), overwrite: false);
    }

    internal void SaveScene(string path, bool overwrite)
    {
        RequireMainStage();
        if (IsPlaying) throw new InvalidOperationException("Stop Play before saving scene changes.");
        _sceneId = RequireProject().Assets.SaveScene(path, _scene.Scene, overwrite);
        _pendingScriptScene = null;
        HasUnsavedChanges = false;
        _sceneHistory.MarkSaved(_scene.Scene, _scene.Selection);
        RefreshAssets();
    }

    internal void ApplySceneHistory(bool redo)
    {
        if (IsPlaying) return;
        using var assetScope = _scene.Scene.World!.EnterScope();
        _applyingSceneHistory = true;
        try
        {
            bool restoredScene = false;
            if (!_sceneHistory.Apply(redo, _scene.Scene.Name, (scene, selection) =>
            {
                _scene.ReplaceScene(scene, selection);
                restoredScene = true;
            }, out bool dirty))
                return;

            HasUnsavedChanges = dirty;
            if (restoredScene)
            {
                if (!EditingPrefab) RefreshPrefabInstances();
                RefreshMaterialBindings();
            }
            _scene.NotifyComponentChanged();
            SceneChanged?.Invoke();
        }
        finally
        {
            _applyingSceneHistory = false;
        }
    }

    internal void RecordSceneAssetEdit(Action<bool> apply)
    {
        if (IsPlaying || _applyingSceneHistory)
            throw new InvalidOperationException("Asset edits require the authored scene.");
        _sceneHistory.RecordAssetEdit(apply);
        _scene.InvalidateRender();
        SceneChanged?.Invoke();
    }

    internal void SaveProjectSettings(ProjectSettings settings)
    {
        if (IsPlaying) throw new InvalidOperationException("Stop Play before changing project settings.");
        var project = RequireProject();
        project.SaveSettings(settings);
        _scene.Scene.World!.AssetFiles = project.CreateAssetFiles();
        _scene.SetLayerNames(settings.LayerNames);
        SettingsChanged?.Invoke();
        SceneChanged?.Invoke();
    }

    internal void SaveLayerNames(IReadOnlyList<string> names)
    {
        var current = RequireProject().Settings;
        var updated = current with { LayerNames = names };
        if (!current.LayerNames.SequenceEqual(updated.LayerNames))
            SaveProjectSettings(updated);
    }

    internal void SetLayerName(int index, string name)
    {
        if ((uint)index >= ProjectSettings.LayerCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        var names = LayerNames.ToArray();
        names[index] = name;
        SaveLayerNames(names);
    }

    internal GameObject? ResolveObjectDrag(string? token) => _scene.ResolveObjectDrag(token);

    internal Guid CreatePrefab(Guid folder, GameObject source)
    {
        if (IsPlaying) throw new InvalidOperationException("Stop Play before creating a prefab asset.");
        if (source.Scene != _scene.Scene || source.IsDestroyed)
            throw new InvalidOperationException("Drag an object from the current scene.");
        RequireMainStage();
        var assets = RequireProject().Assets;
        Guid id = assets.CreatePrefab(folder, source);
        using var stream = assets.OpenPrefab(id);
        SceneTransfer.LinkPrefab(source, id, stream);
        _scene.NotifyComponentChanged();
        return id;
    }

    internal bool IsPrefab(Guid id) => Project?.Assets.Find(id)?.Kind == AssetKind.Prefab;

    internal GameObject InstantiatePrefab(Guid id, GameObject? parent = null)
    {
        RequireMainStage();
        if (IsPlaying) throw new InvalidOperationException("Stop Play before instantiating a prefab.");
        using var stream = RequireProject().Assets.OpenPrefab(id);
        var instance = _scene.InstantiatePrefab(stream, parent, id);
        RefreshMaterialBindings(subtree: instance);
        return instance;
    }

    private static Scene CreateUntitledScene(EditorProject? project) =>
        EditorScene.CreateDefaultScene("Untitled", project?.Settings.NewScenePrecision ?? TransformPrecision.Double);

    internal void RefreshAssets()
    {
        if (IsPlaying)
        {
            _refreshAssetsAfterPlay = true;
            return;
        }
        Project?.Assets.Refresh();
        Packages.Refresh();
        if (Project != null) RefreshScriptWorkspace(Project);
        if (EditorApplication.IsReloadAssembliesLocked && NeedsScriptCompilation) ReloadPending = true;
        if (!EditingPrefab) RefreshPrefabInstances();
        RefreshMaterialBindings();
        bool notifySelection = _selectedId.HasValue;
        if (Selection == null)
            _selectedId = null;
        AssetsChanged?.Invoke();
        if (notifySelection)
            SelectionChanged?.Invoke();
        SceneChanged?.Invoke();
    }

    internal void Select(Guid? id) => SelectResource(id, builtIn: false);

    internal void SelectResource(Guid? id, bool builtIn)
    {
        if (_selectedId == id && _selectedBuiltIn == builtIn)
            return;
        _selectedId = id;
        _selectedBuiltIn = builtIn;
        if (id != null)
            _scene.Select(null);
        SelectionChanged?.Invoke();
    }

    internal void Trash(ProjectAsset asset)
    {
        if (asset.IsBuiltIn)
            throw new InvalidOperationException("Built-in packages are read-only.");
        if (ActiveScene is { } scene && ProjectFiles.Contains(asset.FullPath, scene.FullPath))
            throw new InvalidOperationException("Open another scene before removing the current scene or its folder.");
        if (ActivePrefab is { } prefab && ProjectFiles.Contains(asset.FullPath, prefab.FullPath))
            throw new InvalidOperationException("Close the prefab before removing it or its folder.");
        RequireProject().Assets.Trash(asset.Id);
        RefreshAssets();
    }

    private EditorProject RequireProject() => Project ?? throw new InvalidOperationException("Open or create a project first.");

    private void ResetSceneHistory() => _sceneHistory.Reset(_scene.Scene, _scene.Selection, !HasUnsavedChanges);

    private void RecordSceneEdit()
    {
        if (EditingPrefab) SceneTransfer.EnsurePrefabIds(_scene.Scene);
        if (IsPlaying || _applyingSceneHistory || !_sceneHistory.Record(_scene.Scene, _scene.Selection))
            return;
        HasUnsavedChanges = true;
        SceneChanged?.Invoke();
    }
}
