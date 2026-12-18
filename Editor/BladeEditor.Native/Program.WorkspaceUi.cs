using BladeEditor.EditorUI;
using BladeEditor.Projects;
using BladeEngine;
using System.Diagnostics;

namespace BladeEditor;

internal sealed partial class Program
{
    private Stack? _playToolbar;
    private Button _playButton = null!, _pauseButton = null!, _stopButton = null!, _stepButton = null!;

    private void DrawWorkspaceToolbar(float width)
    {
        _playToolbarBounds = default;
        if (_document.Manifest == null || width < 180) return;
        if (_playToolbar == null)
        {
            _playToolbar = new Stack(Direction.Horizontal) { Gap = 2 };
            _playToolbar.Add(_playButton = CreateButton("Play", ButtonIcon.Play, StartPlay));
            _playToolbar.Add(_pauseButton = CreateButton("Pause", ButtonIcon.Pause, () => _ = _play.TogglePauseAsync()));
            _playToolbar.Add(_stopButton = CreateButton("Stop", ButtonIcon.Stop, () => _ = _play.StopAsync()));
            _playToolbar.Add(new Stack { Width = 4 });
            _playToolbar.Add(_stepButton = CreateButton("Step one frame", ButtonIcon.Step, () => { _ = _play.StepAsync(); _publish = true; }));
        }
        bool paused = _play.State == EditorPlayState.Paused;
        bool startsPage = _document.Workspace.Project is { } project && project.StartupPage != Guid.Empty;
        _playButton.Enabled = _play.State == EditorPlayState.Stopped && !_document.Workspace.EditingPrefab &&
            (startsPage || !_document.Workspace.IsCompilingScripts);
        _playButton.Tooltip = startsPage ? "Run Startup Page" : "Play";
        _stopButton.Enabled = _play.State is EditorPlayState.Starting or EditorPlayState.Playing or EditorPlayState.Paused;
        _pauseButton.Enabled = _pagePlay == null && (_play.State == EditorPlayState.Playing || paused);
        _pauseButton.Icon = paused ? ButtonIcon.Play : ButtonIcon.Pause;
        _pauseButton.Tooltip = paused ? "Resume" : "Pause";
        _stepButton.Enabled = paused;
        _playToolbarBounds = new(MathF.Round((width - 94) / 2), _menuBarHeight + 2, 140, 26);
        DrawEditorUI("play-toolbar", _playToolbar, _playToolbarBounds);

        static Button CreateButton(string title, ButtonIcon icon, Action action) =>
            new(title, action) { Width = 30, Height = 26, Icon = icon, Tooltip = title };
    }

    private AssetCatalog? ActiveCatalog => _packages ? _document.Workspace.Packages : _document.Workspace.Project?.Assets;
    private string _assetSearch = "";
    private const float ProjectSplitterWidth = 5, ProjectMinFolders = 80, ProjectMinAssets = 125;
    private float _projectFolderWidth = 132;
    private readonly record struct ProjectHit(DockRect Bounds, Guid Id, bool Breadcrumb, bool Tree = false, bool Packages = false);
    private readonly record struct ProjectPress(ProjectHit Hit, int X, int Y, bool DoubleClick);

    private void DrawAssets(DockRect content, int offset)
    {
        _projectContent = content;
        const float rowHeight = ProjectListRowHeight, statusHeight = 20;
        float x = content.X + 4, width = content.W - 8;
        if (width <= 0) return;
        var workspace = _document.Workspace;
        var catalog = ActiveCatalog;
        if (_assetFolder != Guid.Empty && catalog?.Find(_assetFolder) is not { IsFolder: true })
            _assetFolder = Guid.Empty;
        float y = DrawProjectAssetToolbar(content, catalog);
        float bottom = content.Bottom - statusHeight;
        if (bottom <= y) return;
        x = content.X + 4;
        float side = content.W >= ProjectMinFolders + ProjectMinAssets + ProjectSplitterWidth
            ? ClampProjectFolderWidth(_projectFolderWidth) : 0;
        if (side > 0)
        {
            Fill(content.X, y, side, bottom - y, Theme.Input);
            _projectSplitter = new(content.X + side, y, ProjectSplitterWidth, bottom - y);
            Fill(_projectSplitter.X, _projectSplitter.Y, _projectSplitter.W, _projectSplitter.H,
                _projectSplitGrab != null ? Theme.Focus : Theme.Divider);
            float treeY = y;
            DrawRoot(workspace.Project?.Assets, false, "Assets");
            DrawRoot(workspace.Packages, true, "Packages");
            x += side + ProjectSplitterWidth;

            void DrawRoot(AssetCatalog? tree, bool packages, string caption)
            {
                if (treeY + rowHeight > bottom) return;
                bool active = _packages == packages && tree != null;
                var root = new DockRect(x, treeY, side - 8, rowHeight);
                DrawProjectRow(root, caption, active,
                    tree == null ? null : new ProjectHit(root, Guid.Empty, false, true, packages), expanded: active);
                treeY += rowHeight;
                if (!active || tree == null) return;
                foreach (var folder in tree.Children(Guid.Empty).Where(asset => asset.IsFolder))
                {
                    if (treeY + rowHeight > bottom - rowHeight) break;
                    DockRect row = new(x + 12, treeY, side - 20, rowHeight);
                    DrawProjectRow(row, folder.Name, folder.Id == _assetFolder, new ProjectHit(row, folder.Id, false, true, packages));
                    treeY += rowHeight;
                }
            }
        }
        else if (y + 29 <= bottom)
        {
            Button(x, y + 1, Math.Min(72, width / 2), "Assets", () => SetAssetRoot(false), !_packages);
            float tab = Math.Min(76, width / 2 + 3);
            Button(x + tab, y + 1, Math.Min(84, width - tab), "Packages", () => SetAssetRoot(true), _packages);
            y += 29;
        }
        if (catalog == null) return;
        float resultsWidth = content.Right - x - 4;
        if (y + rowHeight <= bottom)
        {
            DrawProjectBreadcrumbs(catalog, new(x, y, resultsWidth, rowHeight));
            y += rowHeight;
        }
        IEnumerable<ProjectAsset> matching = _assetSearch.Length == 0 ? catalog.Children(_assetFolder) :
            catalog.Items.Where(asset => asset.RelativePath.Contains(_assetSearch, StringComparison.OrdinalIgnoreCase))
                .OrderBy(asset => asset.RelativePath, ProjectFiles.PathComparer);
        var results = matching.ToArray();
        DrawProjectAssetView(results, new(x, y, resultsWidth, bottom - y), offset);
        Fill(content.X, bottom, content.W, statusHeight, Theme.Menu);
        string status = workspace.Selection is { } selection ? $"{selection.RelativePath}   |   {selection.Kind}" : $"{results.Length} assets";
        Text(content.X + 5, bottom, content.W - 10, statusHeight, status, Secondary, Theme.Font);

    }

    private bool IsProjectPanelAt(float x, float y) => _projectContent.Contains(x, y) && IsPanelAt("project", x, y);

    private bool IsProjectSplitterAt(float x, float y) => _projectSplitter.Contains(x, y) && IsProjectPanelAt(x, y);

    private float ClampProjectFolderWidth(float width) => Math.Clamp(width, ProjectMinFolders,
        Math.Max(ProjectMinFolders, _projectContent.W - ProjectMinAssets - ProjectSplitterWidth));

    private void DrawProjectBreadcrumbs(AssetCatalog catalog, DockRect bounds)
    {
        if (bounds.IsEmpty) return;
        var ancestors = new Stack<(Guid? Id, string Name)>();
        if (_assetSearch.Length != 0) ancestors.Push((null, "Search results"));
        for (var folder = catalog.Find(_assetFolder); folder != null; folder = catalog.Find(folder.ParentId))
            ancestors.Push((folder.Id, folder.Name));
        ancestors.Push((Guid.Empty, catalog.RootName));

        var segments = ancestors.Select(part => (part.Id, part.Name,
            Width: MathF.Ceiling(_window.MeasureTextWidth(part.Name, Theme.Font)) + 10)).ToArray();
        float separatorWidth = Math.Min(19, bounds.W / (2 * segments.Length));
        float usable = bounds.W - separatorWidth * (segments.Length - 1);
        float scale = Math.Min(1, usable / segments.Sum(part => part.Width));
        float x = bounds.X;
        foreach (var part in segments)
        {
            if (x > bounds.X)
            {
                DrawChevron(new(x, bounds.Y, separatorWidth, bounds.H), down: false, Secondary);
                x += separatorWidth;
            }
            float width = part.Width * scale;
            uint color = part.Id == _assetFolder && _assetSearch.Length == 0 ? Ink : Secondary;
            Text(x + 4, bounds.Y, width - 8, bounds.H, part.Name, color, Theme.Font);
            if (part.Id is { } id)
                _projectHits.Add(new(new(x, bounds.Y, width, bounds.H), id, Breadcrumb: true, Packages: _packages));
            x += width;
        }
    }

    private bool HandleProjectPointer(EditorWindow.Input input, bool doubleClick)
    {
        // Win32 releases capture after a normal button up as well as when a press is interrupted.
        if (input.Kind == EditorWindow.InputKind.FocusLost ||
            input.Kind == EditorWindow.InputKind.PointerCancel && (_projectPress != null || _projectDropActive))
        {
            _projectPress = null;
            _assetClick = null;
            ClearProjectDrag();
        }
        if (input.Kind is EditorWindow.InputKind.PointerCancel or EditorWindow.InputKind.FocusLost)
            _projectSplitGrab = null;
        if (_bounds.Scale <= 0) return false;

        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        if (HandleProjectDrag(input, x, y)) return true;
        if (input.Button == 1 && input.Kind == EditorWindow.InputKind.PointerUp && _edit == null)
            return HandleProjectContext(x, y);
        if (input.Button != 0) return false;
        if (_projectSplitGrab is { } grab)
        {
            if (input.Kind == EditorWindow.InputKind.PointerMove)
            {
                _projectFolderWidth = ClampProjectFolderWidth(x - _projectContent.X - grab);
                _dirty = true;
                return true;
            }
            if (input.Kind == EditorWindow.InputKind.PointerUp)
            {
                _projectSplitGrab = null;
                _dirty = true;
                return true;
            }
        }
        if (input.Kind is not (EditorWindow.InputKind.PointerDown or EditorWindow.InputKind.PointerUp)) return false;
        ProjectHit hit = default;
        if (!MenuOpen && _edit == null && IsProjectPanelAt(x, y))
        {
            if (input.Kind == EditorWindow.InputKind.PointerDown && IsProjectSplitterAt(x, y))
            {
                _projectPress = null;
                _assetClick = null;
                _projectSplitGrab = x - _projectSplitter.X;
                _dirty = true;
                return true;
            }
            hit = _projectHits.FindLast(item => item.Bounds.Contains(x, y));
        }
        if (input.Kind == EditorWindow.InputKind.PointerDown)
        {
            _projectPress = hit.Bounds.IsEmpty ? null : new(hit, input.X, input.Y, doubleClick);
            if (hit.Bounds.IsEmpty || hit.Breadcrumb || hit.Tree || _assetClick is not { } prior ||
                prior.Id != hit.Id || prior.Packages != hit.Packages) _assetClick = null;
            return _projectPress != null;
        }

        var pressed = _projectPress;
        _projectPress = null;
        if (pressed is not { } press || hit.Bounds.IsEmpty || press.Hit.Id != hit.Id ||
            press.Hit.Breadcrumb != hit.Breadcrumb || press.Hit.Tree != hit.Tree || press.Hit.Packages != hit.Packages)
        {
            _assetClick = null;
            return pressed != null;
        }

        try
        {
            using var scope = _document.EnterScope();
            if (hit.Breadcrumb || hit.Tree)
                NavigateProjectFolder(hit.Id, hit.Packages, selectFolder: hit.Tree && hit.Id != Guid.Empty);
            else if (ProjectAssetAt(hit) is { } asset)
            {
                _document.Workspace.SelectResource(asset.Id, asset.IsBuiltIn);
                long timestamp = Stopwatch.GetTimestamp();
                if (_assetClick is { } click && (press.DoubleClick ||
                    MouseCursor.IsDoubleClick(_window.Handle, input.X - click.X, input.Y - click.Y,
                        Stopwatch.GetElapsedTime(click.Timestamp, timestamp))))
                {
                    _assetClick = null;
                    OpenListedProjectAsset(asset);
                }
                else _assetClick = (asset.Id, asset.IsBuiltIn, input.X, input.Y, timestamp);
            }
        }
        catch (Exception error) { _status = error.Message; _assetClick = null; }
        _dirty = true;
        return true;
    }

    private void OpenListedProjectAsset(ProjectAsset asset)
    {
        var workspace = _document.Workspace;
        switch (asset.Kind)
        {
            case AssetKind.Folder:
                NavigateProjectFolder(asset.Id, asset.IsBuiltIn);
                break;
            case AssetKind.Scene when !asset.IsBuiltIn:
                OpenProjectScene(asset.Id);
                break;
            case AssetKind.Page when !asset.IsBuiltIn:
                PreviewPage(asset);
                break;
            case AssetKind.Prefab when !asset.IsBuiltIn && !workspace.IsPlaying:
                OpenPrefab(asset.Id);
                break;
            case AssetKind.Script when !asset.IsBuiltIn && ScriptIdeWorkspace.IsAuthoredSource(asset.RelativePath):
                _ = workspace.OpenScriptInEditorAsync(asset);
                break;
            case AssetKind.Shader when ShaderIdeWorkspace.IsShaderSource(asset.RelativePath):
                _ = workspace.OpenShaderInEditorAsync(asset);
                break;
        }
    }

    private void ImportProjectAsset()
    {
        if (!CanEditProjectAssets || _packages ||
            WindowsDialogs.ImportAsset(_window.Handle) is not { } file) return;
        ImportProjectPaths(_assetFolder, [file]);
    }

    private void DrawProjectRow(DockRect bounds, string label, bool selected, ProjectHit? hit, bool? expanded = null)
    {
        if (selected) Fill(bounds.X, bounds.Y, bounds.W, bounds.H, Theme.Selected);
        if (expanded is { } open) DrawDisclosureTriangle(new(bounds.X + 2, bounds.Y, 16, bounds.H), open, Ink);
        float indent = expanded.HasValue ? 21 : 4;
        Text(bounds.X + indent, bounds.Y, bounds.W - indent - 4, bounds.H, label, Ink, Theme.Font);
        if (hit is { } row) _projectHits.Add(row);
    }

    private void SetAssetRoot(bool packages) => NavigateProjectFolder(Guid.Empty, packages);

    private void NavigateProjectFolder(Guid id, bool packages, bool selectFolder = false)
    {
        _packages = packages;
        _assetFolder = id;
        _assetSearch = "";
        _assetClick = null;
        _projectPress = null;
        _panelScroll.Remove("project");
        _projectScrollIntoView = null;
        _document.Workspace.SelectResource(selectFolder ? id : null, selectFolder && packages);
    }

    private void OpenProjectScene(Guid id)
    {
        var workspace = _document.Workspace;
        if (workspace.EditingPrefab) LeavePrefab();
        if (workspace.ActiveScene?.Id != id)
        {
            if (!CanChangeDocument()) return;
            workspace.OpenScene(id);
        }
        OpenDockPanel("scene");
        SceneChanged();
    }

    private void DrawAssetActions(ProjectAsset asset, float x, float y, float width, int offset)
    {
        var workspace = _document.Workspace;
        if (asset.Kind == AssetKind.AssemblyDefinition && !asset.IsBuiltIn)
        {
            DrawAssemblyInspector(asset, x, y, width, offset);
            return;
        }
        y -= offset * 24;
        var summary = new InspectorFields(this);
        summary.Header(asset.Name);
        summary.ReadOnlyText("Type", asset.Kind.ToString());
        summary.ReadOnlyText("Path", asset.RelativePath);
        if (asset.IsBuiltIn) summary.ReadOnlyText("Source", "Built-in package · Read-only");
        if (!asset.IsFolder) summary.ReadOnlyText("Size", $"{asset.Size:N0} bytes");
        summary.ReadOnlyText("Asset ID", asset.Id.ToString("D"));
        y = DrawFieldRows(summary, x, y, width, 0) + 4;
        y = DrawScriptSummary(asset, x, y, width);
        if (workspace.IsPlaying || asset.IsBuiltIn || workspace.Project is not { } project) return;
        switch (asset.Kind)
        {
            case AssetKind.Scene:
                Button(x, y, width, "Open Scene", () => OpenProjectScene(asset.Id));
                y += 31;
                if (project.StartupScene != asset.Id || project.StartupPage != Guid.Empty)
                {
                    Button(x, y, width, "Set as Startup Scene", () =>
                    {
                        if (_play.State != EditorPlayState.Stopped) return;
                        project.SetStartupScene(asset.Id);
                        _dirty = true;
                    });
                    y += 31;
                }
                break;
            case AssetKind.Prefab:
                Button(x, y, width, "Open Prefab", () => OpenPrefab(asset.Id));
                y += 31;
                if (workspace.EditingPrefab) break;
                Button(x, y, width, "Instantiate Prefab", () => workspace.InstantiatePrefab(asset.Id));
                y += 31;
                break;
            case AssetKind.Model when workspace.CanInstantiateModel(asset.Id):
                Button(x, y, width, "Instantiate Model", () => workspace.InstantiateModel(asset.Id, null));
                y += 31;
                break;
            case AssetKind.Shader:
                Button(x, y, width, "Open Shader", () => _ = workspace.OpenShaderInEditorAsync(asset));
                y += 31;
                break;
            case AssetKind.Script:
                Button(x, y, width, "Open C# Script", () => _ = workspace.OpenScriptInEditorAsync(asset));
                y += 31;
                break;
            case AssetKind.Other when Path.GetExtension(asset.FullPath).Equals(".compute", StringComparison.OrdinalIgnoreCase):
                Button(x, y, width, "Compute Preview", () => OpenComputeShader(asset.FullPath));
                y += 31;
                break;
            case AssetKind.Other when Path.GetExtension(asset.FullPath).Equals(VirtualTextureImporter.Extension, StringComparison.OrdinalIgnoreCase):
                Button(x, y, width, "Reimport Virtual Texture…", () =>
                {
                    _vtDestination = asset.FullPath;
                    OpenDockPanel("virtual-texture");
                });
                y += 31;
                break;
        }
        Button(x, y, width, "Rename…", () => RenameProjectAsset(asset));
        Button(x, y + 31, width, "Reimport", () =>
        {
            project.Assets.ImportAsset(asset.Id);
            workspace.RefreshAssets();
        });
        if (_assetFolder != asset.ParentId && _assetFolder != asset.Id && !_packages)
        {
            Button(x, y + 62, width, "Move to Current Folder", () =>
            {
                project.Assets.Move(asset.Id, _assetFolder);
                workspace.RefreshAssets();
            });
            y += 31;
        }
        Button(x, y + 62, width, "Move to Trash…", () => DeleteProjectAsset(asset));
        if (asset.Kind == AssetKind.Material) DrawMaterialAsset(asset, project.Assets, x, y + 98, width);
        else if (asset.Kind == AssetKind.Page) DrawPageAsset(asset, project.Assets, x, y + 98, width);
        else DrawImporter(asset, project.Assets, x, y + 98, width);
    }

    private void EditText(string title, string value, Action<string> accept, bool preserveWhitespace = false, bool selectAll = false)
    {
        var context = EditorContext.CurrentHost;
        _surface.InlineInspectorEdit = null;
        _surface.MultilineEdit = false;
        _pendingText = value;
        _pendingTextSelected = selectAll;
        _edit = (title, context == null ? accept : text =>
        {
            using var lease = EditorContext.Use(context);
            accept(text);
        }, preserveWhitespace);
        _dirty = true;
    }

    private bool HandleTextInput(EditorWindow.Input input)
    {
        if (_edit is not { } edit) return false;
        if (_surface.InlineInspectorEdit is { } focus && _bounds.Scale > 0 &&
            input.Kind is EditorWindow.InputKind.PointerDown or EditorWindow.InputKind.PointerUp &&
            focus.Contains(input.X / _bounds.Scale, input.Y / _bounds.Scale))
            return true;
        if (_surface.InlineInspectorEdit is { } inline &&
            (input.Kind is EditorWindow.InputKind.FocusLost or EditorWindow.InputKind.Wheel ||
                input.Kind == EditorWindow.InputKind.PointerDown && _bounds.Scale > 0 &&
                !inline.Contains(input.X / _bounds.Scale, input.Y / _bounds.Scale)))
        {
            CommitText(edit.Accept, edit.PreserveWhitespace);
            return _edit != null;
        }
        if (_surface.InlineInspectorEdit != null && input.Kind == EditorWindow.InputKind.PointerUp)
            return true;
        if (input.Kind == EditorWindow.InputKind.Text && input.Character == 1)
            _pendingTextSelected = true;
        else if (input.Kind == EditorWindow.InputKind.Text && input.Character == 22)
        {
            string pasted = GUIUtility.systemCopyBuffer;
            if (!_surface.MultilineEdit) pasted = pasted.ReplaceLineEndings(" ");
            if (_pendingTextSelected) _pendingText = "";
            _pendingTextSelected = false;
            _pendingText += pasted[..Math.Min(pasted.Length, Math.Max(0, 4096 - _pendingText.Length))];
        }
        else if (input.Kind == EditorWindow.InputKind.Text && input.Character is >= 32 and <= char.MaxValue)
        {
            if (_pendingTextSelected) _pendingText = "";
            _pendingTextSelected = false;
            if (_pendingText.Length < 4096)
                _pendingText += (char)input.Character;
        }
        else if (input.Kind == EditorWindow.InputKind.KeyDown)
        {
            if (input.Key == EditorWindow.Key.Escape) _edit = null;
            else if (input.Key == EditorWindow.Key.Enter)
            {
                if (_surface.MultilineEdit && WindowsUi.ShiftDown)
                {
                    if (_pendingTextSelected) _pendingText = "";
                    _pendingTextSelected = false;
                    if (_pendingText.Length < 4096) _pendingText += "\n";
                }
                else CommitText(edit.Accept, edit.PreserveWhitespace);
            }
            else if (input.Key == EditorWindow.Key.Backspace && _pendingTextSelected)
            {
                _pendingText = "";
                _pendingTextSelected = false;
            }
            else if (input.Key == EditorWindow.Key.Backspace && _pendingText.Length != 0)
                _pendingText = _pendingText[..(char.IsLowSurrogate(_pendingText[^1]) && _pendingText.Length > 1 ? ^2 : ^1)];
        }
        else return false;
        _dirty = true;
        return true;
    }

    private void DrawTextInput(float left)
    {
        if (_edit is not { } edit) return;
        if (_surface.InlineInspectorEdit is { } inline)
        {
            _editCursorBounds = inline;
            DrawBox(inline, _pendingTextSelected ? Theme.Selected : InspectorInput, Theme.Focus);
            Text(inline.X + 5, inline.Y, inline.W - 8, inline.H,
                _pendingText + (_pendingTextSelected ? "" : "│"), Ink, Theme.Font);
            return;
        }
        _hit.Clear();
        float x = left + 24;
        float width = Math.Max(160, Math.Min(400, _bounds.Width / _bounds.Scale - 70));
        bool multiline = _surface.MultilineEdit;
        float inputHeight = multiline ? 112 : 29;
        _editCursorBounds = new(x, 151, width, inputHeight);
        Fill(x - 12, 104, width + 24, 114 + inputHeight, Panel);
        Text(x, 115, width, 28, edit.Title, Ink, Theme.Title);
        Fill(x, 151, width, inputHeight, _pendingTextSelected ? Accent : InspectorInput);
        string contents = _pendingText + (_pendingTextSelected ? "" : "│");
        if (multiline)
        {
            var lines = contents.ReplaceLineEndings("\n").Split('\n').TakeLast(5).ToArray();
            for (int line = 0; line < lines.Length; line++)
                Text(x + 7, 153 + 21 * line, width - 14, 21, lines[line], Ink, 9.8f);
        }
        else Text(x + 7, 151, width - 14, 29, contents, Ink);
        Button(x, 168 + inputHeight, 76, "Apply", () => CommitText(edit.Accept, edit.PreserveWhitespace));
        Button(x + 82, 168 + inputHeight, 76, "Cancel", () => _edit = null);
    }

    private void CommitText(Action<string> accept, bool preserveWhitespace)
    {
        try
        {
            using var scope = _document.EnterScope();
            accept(preserveWhitespace ? _pendingText : _pendingText.Trim());
            _edit = null;
            _surface.InlineInspectorEdit = null;
            _surface.MultilineEdit = false;
        }
        catch (Exception error) { Log(error.Message); }
    }
}
