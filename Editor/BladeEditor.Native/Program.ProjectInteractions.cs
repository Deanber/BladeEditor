using System.Diagnostics;
using BladeEditor.EditorUI;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private const string ProjectMenuRoot = "ProjectContext";
    private const string ProjectCreatePath = ProjectMenuRoot + "/Create";

    private bool CanEditProjectAssets => _document.Workspace.Project != null &&
        !_document.Workspace.IsPlaying && !_document.Workspace.IsCompilingScripts;

    private ProjectAsset? ProjectAssetAt(ProjectHit hit) =>
        (hit.Packages ? _document.Workspace.Packages : _document.Workspace.Project?.Assets)?.Find(hit.Id);

    private bool HandleProjectContext(float x, float y)
    {
        if (_menuPopups.Any(popup => popup.Bounds.Contains(x, y))) return true;
        if (!IsProjectPanelAt(x, y) || IsProjectSplitterAt(x, y)) return false;
        var hit = _projectHits.FindLast(item => item.Bounds.Contains(x, y));
        bool folderMenu = hit.Tree || hit.Breadcrumb;
        if (!folderMenu && !_projectResults.Contains(x, y)) return false;
        using var scope = _document.EnterScope();
        CloseMenus();
        _assetClick = null;
        _projectPress = null;
        if (folderMenu)
            NavigateProjectFolder(hit.Id, hit.Packages, selectFolder: hit.Id != Guid.Empty);
        var workspace = _document.Workspace;
        var asset = ProjectAssetAt(hit);
        var catalog = ActiveCatalog;
        if (catalog == null) return true;
        var destination = _assetFolder;
        if (!folderMenu) workspace.SelectResource(asset?.Id, asset?.IsBuiltIn == true);

        var menu = new EditorMenuRegistry();
        string creationPrefix = AssetCreationMenu.RootPath + "/";
        if (!_packages)
        {
            foreach (var entry in _editorMenus.Entries.Where(entry => entry.Path.StartsWith(creationPrefix, StringComparison.Ordinal)))
                Add("Create/" + entry.Path[creationPrefix.Length..], () => entry.TryExecute(), () => CanEditProjectAssets && entry.CanExecute);
        }
        else Add("Create", () => { }, () => false);
        if (!folderMenu)
        {
            Add("Open C# Solution…", workspace.OpenScriptWorkspace, () => workspace.Project != null);
            Add("Open Shader Workspace…", workspace.OpenShaderWorkspace, () => workspace.Project != null);
            Add("Compile C# Scripts", CompileScripts, () => CanEditProjectAssets && !workspace.EditingPrefab);
            Add(asset is { Kind: AssetKind.Prefab } ? "Open Prefab" : "Open",
                () => { if (asset != null) OpenListedProjectAsset(asset); }, () => CanOpenProjectAsset(asset));
            if (asset is { Kind: AssetKind.Prefab, IsBuiltIn: false })
                Add("Instantiate in Scene", () => workspace.InstantiatePrefab(asset.Id),
                    () => CanEditProjectAssets && !workspace.EditingPrefab);
            Add("Rename…", () => RenameProjectAsset(asset!), CanEditSelection);
            Add("Move To…", () => ChooseProjectMoveFolder(asset!), CanEditSelection);
        }
        if (asset is { IsBuiltIn: false }) Add("Delete…", () => DeleteProjectAsset(asset), CanEditSelection);
        if (!folderMenu && asset is { IsBuiltIn: true })
            Add("Copy to Assets", () => ImportProjectPaths(Guid.Empty, [asset.FullPath]), () => CanEditProjectAssets);
        Add("Show in Explorer", () =>
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            if (folderMenu || asset == null) start.ArgumentList.Add(catalog.FolderPath(destination));
            else start.Arguments = $"/select,\"{asset.FullPath}\"";
            Process.Start(start)?.Dispose();
        });
        OpenContextMenu(ProjectMenuRoot, new(x, y, 0, 0), menu);
        return true;

        bool CanEditSelection() => CanEditProjectAssets && asset is { IsBuiltIn: false };
        void Add(string label, Action command, Func<bool>? enabled = null) =>
            menu.Register(ProjectMenuRoot + "/" + label, command, canExecute: enabled);
    }

    private bool CanOpenProjectAsset(ProjectAsset? asset) => asset is { IsFolder: true } ||
        asset is { IsBuiltIn: false, Kind: AssetKind.Page } ||
        asset is { IsBuiltIn: false, Kind: AssetKind.Scene or AssetKind.Prefab } && CanEditProjectAssets ||
        asset is { IsBuiltIn: false, Kind: AssetKind.Script } && ScriptIdeWorkspace.IsAuthoredSource(asset.RelativePath) ||
        asset is { Kind: AssetKind.Shader } && ShaderIdeWorkspace.IsShaderSource(asset.RelativePath);

    private void RenameProjectAsset(ProjectAsset asset)
    {
        string extension = asset.IsFolder ? "" : Path.GetExtension(asset.Name);
        var catalog = _document.Workspace.Project?.Assets;
        EditText("Rename Asset", asset.Name[..(asset.Name.Length - extension.Length)], name =>
        {
            if (!CanEditProjectAssets || catalog == null || catalog != _document.Workspace.Project?.Assets) return;
            catalog.Rename(asset.Id, name + extension);
            RefreshProjectSelection(asset.Id);
        }, selectAll: true);
    }

    private void DeleteProjectAsset(ProjectAsset asset)
    {
        if (CanEditProjectAssets && WindowsDialogs.Confirm(_window.Handle,
                $"Move '{asset.Name}' to this project's Library/Trash folder?"))
            _document.Workspace.Trash(asset);
    }

    private void ChooseProjectMoveFolder(ProjectAsset asset)
    {
        if (_document.Workspace.Project?.Assets is not { } catalog ||
            WindowsUi.PickFolder(_window.Handle, "Choose a folder inside Assets", catalog.AssetsDirectory) is not { } folder) return;
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Guid destination = ProjectFiles.PathComparer.Equals(path, catalog.FolderPath(Guid.Empty)) ? Guid.Empty :
            catalog.Items.FirstOrDefault(item => item.IsFolder && ProjectFiles.PathComparer.Equals(item.FullPath, path))?.Id ??
            throw new IOException("Choose an indexed folder inside this project's Assets directory.");
        MoveProjectAsset(asset.Id, destination);
    }

    private void MoveProjectAsset(Guid id, Guid destination)
    {
        _document.Workspace.Project!.Assets.Move(id, destination);
        NavigateProjectFolder(destination, false);
        RefreshProjectSelection(id);
    }

    private void RefreshProjectSelection(Guid id)
    {
        _document.Workspace.RefreshAssets();
        _document.Workspace.Select(id);
        _projectScrollIntoView = id;
    }

    private void ImportProjectPaths(Guid destination, IEnumerable<string> paths)
    {
        if (!CanEditProjectAssets || _document.Workspace.Project?.Assets is not { } catalog) return;
        Guid? last = null;
        int imported = 0;
        string? failure = null;
        foreach (string path in paths)
        {
            try { last = catalog.Import(destination, path); imported++; }
            catch (Exception error) when (ProjectFiles.IsOperationError(error)) { failure ??= error.Message; }
        }
        NavigateProjectFolder(destination, false);
        if (last is { } id) RefreshProjectSelection(id);
        Log(failure == null ? $"Imported {imported} assets." : $"Imported {imported} assets. {failure}");
    }

    private void HandleExternalProjectDrop(CursorPosition position, string[] paths)
    {
        if (_openingProject != null || _bounds.Scale <= 0 || MenuOpen || _edit != null ||
            ProjectFolderAt(position.X / _bounds.Scale, position.Y / _bounds.Scale) is not { } folder) return;
        using var scope = _document.EnterScope();
        ImportProjectPaths(folder, paths);
    }

    private Guid? ProjectFolderAt(float x, float y)
    {
        if (!CanEditProjectAssets || !IsProjectPanelAt(x, y)) return null;
        var hit = _projectHits.FindLast(item => item.Bounds.Contains(x, y));
        if (!hit.Bounds.IsEmpty && (hit.Tree || hit.Breadcrumb || ProjectAssetAt(hit)?.IsFolder == true))
            return hit.Packages ? null : hit.Id;
        return !_packages && _projectResults.Contains(x, y) ? _assetFolder : null;
    }

    private bool HandleProjectDrag(EditorWindow.Input input, float x, float y)
    {
        if (input.Button == 0 && input.Kind == EditorWindow.InputKind.PointerDown) _cancelledProjectDrop = false;
        if (input.Button == 0 && input.Kind == EditorWindow.InputKind.PointerUp && _cancelledProjectDrop)
        {
            _cancelledProjectDrop = false;
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape && _projectDropActive)
        {
            _projectPress = null;
            _hierarchyDrag = null;
            ClearProjectDrag();
            _cancelledProjectDrop = true;
            return true;
        }
        if (input.Button != 0 || MenuOpen || _edit != null ||
            input.Kind is not (EditorWindow.InputKind.PointerMove or EditorWindow.InputKind.PointerUp)) return false;

        if (input.Kind == EditorWindow.InputKind.PointerMove)
        {
            if (!_projectDropActive && CanEditProjectAssets)
            {
                if (_projectPress is { Hit.Breadcrumb: false } press &&
                    ProjectAssetAt(press.Hit) is { } asset &&
                    (!asset.IsBuiltIn || asset.Kind is AssetKind.Image or AssetKind.Material or AssetKind.Mesh or AssetKind.Model or AssetKind.Shader) &&
                    WindowsUi.HasDragMovement(_window.Handle, input.X - press.X, input.Y - press.Y))
                {
                    _projectDraggedAsset = asset;
                    _projectDropActive = true;
                }
                else if (_hierarchyDrag is { } source && CanDropProjectDrag(x, y) &&
                    WindowsUi.HasDragMovement(_window.Handle, input.X - (int)(source.X * _bounds.Scale),
                        input.Y - (int)(source.Y * _bounds.Scale)))
                    _projectDropActive = true;
            }
            if (_projectDropActive) _dirty = true;
            return _projectDropActive;
        }

        if (!_projectDropActive) return false;
        var draggedAsset = _projectDraggedAsset;
        var draggedObject = _hierarchyDrag?.Owner;
        var sourceSurface = _surface;
        var target = DockPointerAt(sourceSurface, x, y);
        // Returning to the hierarchy lets its existing reorder and reparent handler finish the gesture.
        bool returnToHierarchy = draggedAsset == null && target?.Surface == sourceSurface && IsPanelAt("hierarchy", x, y);
        ClearProjectDrag();
        _projectPress = null;
        _assetClick = null;
        if (returnToHierarchy) return false;
        _hierarchyDrag = null;
        if (target is not { } drop) return true;
        _surface = drop.Surface;
        x = drop.X;
        y = drop.Y;
        try
        {
            using var scope = _document.EnterScope();
            var workspace = _document.Workspace;
            if (ProjectFolderAt(x, y) is { } folder)
            {
                if (draggedAsset is { } item && CanMoveAssetTo(item, folder))
                    MoveProjectAsset(item.Id, folder);
                else if (draggedObject != null && _document.Scene.Objects.Contains(draggedObject))
                {
                    Guid prefab = workspace.CreatePrefab(folder, draggedObject);
                    NavigateProjectFolder(folder, false);
                    RefreshProjectSelection(prefab);
                }
            }
            else if (draggedAsset is { } item && CanDropProjectInstance(item, x, y))
                DropProjectInstance(item, x, y);
            else if (draggedAsset is { } reference)
                InspectorDropAt(reference, x, y).Apply?.Invoke();
        }
        catch (Exception error) { Log(error.Message); }
        finally { _surface = sourceSurface; }
        return true;
    }

    private void ClearProjectDrag()
    {
        if (_projectDropActive) _dirty = true;
        _projectDropActive = false;
        _projectDraggedAsset = null;
    }

    private bool IsPanelAt(string panel, float x, float y) =>
        _dockAreas.FindLast(area => area.Bounds.Contains(x, y))?.Group.SelectedTab == panel;

    private bool CanMoveAssetTo(ProjectAsset asset, Guid folder) =>
        !asset.IsBuiltIn && asset.Id != folder && asset.ParentId != folder &&
        _document.Workspace.Project?.Assets is { } catalog && catalog.Find(asset.Id) != null &&
        (!asset.IsFolder || !ProjectFiles.Contains(asset.FullPath, catalog.FolderPath(folder)));

    private bool CanDropProjectInstance(ProjectAsset asset, float x, float y) =>
        CanEditProjectAssets && !asset.IsBuiltIn &&
        (asset.Kind == AssetKind.Prefab && !_document.Workspace.EditingPrefab ||
            asset.Kind == AssetKind.Model && _document.Workspace.CanInstantiateModel(asset.Id)) &&
        (IsPanelAt("hierarchy", x, y) && _hierarchyContent.Contains(x, y) ||
            IsPanelAt("scene", x, y) && !_game && _dockViewport.Contains(x, y));

    private void DropProjectInstance(ProjectAsset asset, float x, float y)
    {
        var workspace = _document.Workspace;
        var editor = _document.Editor;
        var target = IsPanelAt("hierarchy", x, y) ? _hierarchyRows.Find(row => row.Bounds.Contains(x, y)) : default;
        var position = target.Owner == null ? HierarchyDropPosition.Into :
            y < target.Bounds.Y + 6 ? HierarchyDropPosition.Before :
            y >= target.Bounds.Bottom - 6 ? HierarchyDropPosition.After : HierarchyDropPosition.Into;
        GameObject? parent = position == HierarchyDropPosition.Into ? target.Owner : target.Owner?.Parent;
        var instance = asset.Kind == AssetKind.Prefab ? workspace.InstantiatePrefab(asset.Id, parent) :
            workspace.InstantiateModel(asset.Id, parent);
        if (position != HierarchyDropPosition.Into && editor.CanMoveObject(instance, target.Owner, position))
            editor.MoveObject(instance, target.Owner, position);
        editor.Select(instance);
    }

    private bool CanDropProjectDrag(float x, float y)
    {
        var source = _surface;
        if (DockPointerAt(source, x, y) is not { } target) return false;
        _surface = target.Surface;
        try { return CanDropProjectDragHere(source.ProjectDraggedAsset, source.HierarchyDrag != null, target.X, target.Y); }
        finally { _surface = source; }
    }

    private bool CanDropProjectDragHere(ProjectAsset? asset, bool hierarchyDrag, float x, float y) =>
        ProjectFolderAt(x, y) is { } folder
            ? asset != null ? CanMoveAssetTo(asset, folder) : hierarchyDrag && !_document.Workspace.EditingPrefab
            : asset != null && (CanDropProjectInstance(asset, x, y) || InspectorDropAt(asset, x, y).Apply != null);

    private void RegisterInspectorDrop(InspectorFields.Row row, DockRect field)
    {
        float width = field.W;
        if (row.AssetDrop is not { } resolve || !ClipRow(field.X, field.Y, ref width, field.H)) return;
        var owner = _document.Selection;
        var selectedAsset = _document.Workspace.Selection?.Id;
        _inspectorAssetDrops.Add((field with { W = width }, asset =>
            owner == _document.Selection && selectedAsset == _document.Workspace.Selection?.Id ? resolve(asset) : null));
    }

    private (DockRect Bounds, Action? Apply) InspectorDropAt(ProjectAsset asset, float x, float y)
    {
        if (!CanEditProjectAssets || !IsPanelAt("inspector", x, y)) return default;
        if (asset is { Kind: AssetKind.Script, IsBuiltIn: false } && ScriptIdeWorkspace.IsAuthoredSource(asset.RelativePath) &&
            _inspectorScriptDrop is { } scripts && scripts.Bounds.Contains(x, y) &&
            scripts.Owner == _document.Selection)
            return (scripts.Bounds, () => _ = AttachDroppedScript(asset, scripts.Owner));
        var field = _inspectorAssetDrops.FindLast(field => field.Bounds.Contains(x, y));
        return (field.Bounds, field.Resolve?.Invoke(asset));
    }

    private async Task AttachDroppedScript(ProjectAsset asset, GameObject owner)
    {
        try
        {
            var editor = _document.Editor;
            var workspace = _document.Workspace;
            int selection = editor.SelectionVersion;
            if (workspace.NeedsScriptCompilation)
            {
                CompileScripts();
                if (_compileTask != null) await _compileTask;
            }
            using var scope = _document.EnterScope();
            if (!CanEditProjectAssets || owner.IsDestroyed || editor.SelectionVersion != selection ||
                owner.Scene != editor.Scene || workspace.NeedsScriptCompilation) return;
            var components = workspace.GetScriptComponents(asset.Id)
                .Where(registration => !owner.Components.Any(component => component.GetType() == registration.ComponentType)).ToArray();
            if (components.Length == 0) throw new InvalidOperationException("This script has no new component type to attach.");
            if (components.Length == 1)
            {
                editor.AddComponent(owner, components[0]);
                return;
            }
            var menu = new EditorMenuRegistry();
            foreach (var component in components)
            {
                string label = component.DisplayName;
                if (components.Count(other => other.DisplayName == label) > 1) label += $" ({component.ComponentType.FullName})";
                menu.Register(ProjectMenuRoot + "/" + label.Replace('/', '／').Replace('\\', '＼'), () =>
                {
                    if (CanEditProjectAssets && !owner.IsDestroyed && editor.SelectionVersion == selection)
                        editor.AddComponent(owner, component);
                });
            }
            var anchor = _cursorPoint is { } point ? new(point.X, point.Y, 0, 0) : _inspectorScriptDrop?.Bounds ?? default;
            OpenContextMenu(ProjectMenuRoot, anchor, menu);
        }
        catch (Exception error) { Log(error.Message); }
    }

    private void DrawProjectDropTarget()
    {
        var source = Surfaces().FirstOrDefault(surface => surface.ProjectDropActive);
        if (source?.CursorPoint is not { } pointer || DockPointerAt(source, pointer.X, pointer.Y) is not { } point ||
            point.Surface != _surface || !CanDropProjectDragHere(source.ProjectDraggedAsset, source.HierarchyDrag != null, point.X, point.Y)) return;
        var hit = _projectHits.FindLast(item => item.Bounds.Contains(point.X, point.Y));
        DockRect bounds = default;
        if (ProjectFolderAt(point.X, point.Y) is { } folder)
            bounds = !hit.Bounds.IsEmpty && hit.Id == folder ? hit.Bounds : _projectResults;
        else if (source.ProjectDraggedAsset is { } asset)
        {
            bounds = InspectorDropAt(asset, point.X, point.Y).Bounds;
            if (bounds.IsEmpty && IsPanelAt("hierarchy", point.X, point.Y))
                bounds = _hierarchyRows.Find(row => row.Bounds.Contains(point.X, point.Y)).Bounds;
        }
        if (bounds.IsEmpty) return;
        _window.BeginOverlay();
        Fill(bounds.X, bounds.Y, bounds.W, 2, Theme.Focus);
        Fill(bounds.X, bounds.Bottom - 2, bounds.W, 2, Theme.Focus);
    }
}
