using BladeEngine;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    private sealed record PrefabStage(Guid Id, Scene Scene, GameObject? Selection, Guid? AssetSelection,
        bool BuiltInSelection, SceneEditHistory History, bool Dirty, Action RestoreView);

    private PrefabStage? _prefabStage;
    internal bool EditingPrefab => _prefabStage != null;
    internal ProjectAsset? ActivePrefab => _prefabStage is { } stage ? Project?.Assets.Find(stage.Id) : null;
    internal bool HasUnsavedDocuments => HasUnsavedChanges || _prefabStage?.Dirty == true;
    internal string MainSceneName => _prefabStage?.Scene.Name ?? _scene.Scene.Name;

    private void RequireMainStage()
    {
        if (EditingPrefab) throw new InvalidOperationException("Return to the Scene before performing this action.");
    }

    internal void OpenPrefab(Guid id, GameObject? member = null)
    {
        RequireMainStage();
        if (IsPlaying || IsCompilingScripts || _pendingScriptScene.HasValue)
            throw new InvalidOperationException("Finish loading scripts and stop Play before editing a prefab.");
        var assets = RequireProject().Assets;
        using var source = assets.OpenPrefab(id);
        var world = _scene.Scene.World!;
        using var scope = world.EnterScope();
        var isolated = new Scene { Name = Path.GetFileNameWithoutExtension(assets.Find(id)!.Name) };
        world.AddScene(isolated);
        var history = new SceneEditHistory();
        GameObject selected;
        try
        {
            var root = SceneTransfer.ReadPrefab(source, isolated, Guid.Empty);
            Guid localId = member == null ? Guid.Empty : SceneTransfer.PrefabLocalId(member);
            selected = isolated.Objects.FirstOrDefault(item => SceneTransfer.PrefabLocalId(item) == localId) ?? root;
            RefreshMaterialBindings(subtree: root);
            history.Reset(isolated, selected, saved: true);
        }
        catch { world.UnloadScene(isolated); throw; }

        _prefabStage = new(id, _scene.Scene, _scene.Selection, _selectedId, _selectedBuiltIn,
            _sceneHistory, HasUnsavedChanges, _scene.SceneCameraData.CaptureView());
        _sceneHistory = history;
        HasUnsavedChanges = false;
        _scene.EditingPrefab = true;
        world.ActiveScene = isolated;
        isolated.SetTerrainPreviewCamera(_scene.SceneCamera, 0, 0);
        _scene.ShowScene(isolated, selected, null);
        SceneChanged?.Invoke();
    }

    internal void SavePrefab()
    {
        if (_prefabStage is not { } stage || _scene.Scene.RootObjects.Count != 1)
            throw new InvalidOperationException("A prefab must have exactly one root.");
        using var scope = _scene.Scene.World!.EnterScope();
        SceneTransfer.EnsurePrefabIds(_scene.Scene);
        RequireProject().Assets.SavePrefab(stage.Id, _scene.Scene.RootObjects[0], applyingInstance: false);
        _sceneHistory.MarkSaved(_scene.Scene, _scene.Selection);
        HasUnsavedChanges = false;
        RefreshAssets();
    }

    internal void ClosePrefab(bool discard = false)
    {
        if (_prefabStage is not { } stage) return;
        if (!discard && HasUnsavedChanges) SavePrefab();
        using var scope = stage.Scene.World!.EnterScope();
        _prefabStage = null;
        _scene.EditingPrefab = false;
        _sceneHistory = stage.History;
        HasUnsavedChanges = stage.Dirty;
        _selectedId = stage.AssetSelection;
        _selectedBuiltIn = stage.BuiltInSelection;
        _scene.ReplaceScene(stage.Scene, stage.Selection);
        stage.RestoreView();
        RefreshPrefabInstances();
        RefreshMaterialBindings();
        SelectionChanged?.Invoke();
        SceneChanged?.Invoke();
    }

    private Guid CheckInstance(GameObject root)
    {
        RequireMainStage();
        if (IsPlaying || IsCompilingScripts || root.IsDestroyed || root.Scene != _scene.Scene ||
            SceneTransfer.PrefabAsset(root) == Guid.Empty)
            throw new InvalidOperationException("Select a prefab instance in Edit mode.");
        return SceneTransfer.PrefabAsset(root);
    }

    internal void ApplyPrefabOverrides(GameObject root)
    {
        Guid id = CheckInstance(root);
        using var scope = _scene.Scene.World!.EnterScope();
        var assets = RequireProject().Assets;
        assets.SavePrefab(id, root, applyingInstance: true);
        // Assign the new source IDs to local additions before resolving the other instances.
        // This also preserves scene references into the newly applied hierarchy.
        using (var source = assets.OpenPrefab(id))
            SceneTransfer.LinkPrefab(root, id, source, preserveBase: true);
        RefreshAssets();
    }

    internal void RevertPrefabOverrides(GameObject root)
    {
        if (!IsPrefab(CheckInstance(root))) throw new FileNotFoundException("The source prefab is missing.");
        RefreshPrefabInstances(root);
        RefreshMaterialBindings();
    }

    internal void UnpackPrefab(GameObject root)
    {
        CheckInstance(root);
        SceneTransfer.UnpackPrefab(root);
        _scene.NotifyComponentChanged();
    }

    private void RefreshPrefabInstances(GameObject? revert = null)
    {
        if (Project is not { } project) return;
        using var scope = _scene.Scene.World!.EnterScope();
        var selected = _scene.Selection;
        var updated = SceneTransfer.RefreshPrefabs(_scene.Scene, project.Assets.PrefabReader(), ref selected, revert);
        if (updated == null) return;
        _scene.ReplaceScene(updated, selected);
        if (revert == null) _sceneHistory.RefreshCurrent(updated, selected);
        else _scene.NotifyComponentChanged();
    }
}
