using System.Globalization;
using BladeEditor.EditorUI;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private static readonly string[] MainMenuOrder = ["File", "Edit", "GameObject", "Assets", "Project", "Scene", "Window", "Layout"];
    private const float MenuRowHeight = 25;
    private const float MenuHeadingPadding = 9;
    private EditorMenuScope? _savedLayoutsMenu;
    private bool MenuOpen => _openMenuPath != null;

    private IDisposable RegisterNativeMenus()
    {
        var menus = _editorMenus.CreateScope();
        try
        {
            var workspace = _document.Workspace;
            var scene = _document.Editor;
            bool HasProject() => workspace.Project != null;
            bool CanEdit() => HasProject() && !workspace.IsPlaying && !workspace.IsCompilingScripts;
            bool HasSelection() => CanEdit() && scene.Selection != null && scene.Selection != scene.PrefabStageRoot;

            menus.Register("File/Project Manager…", ShowProjectManager, 100);
            menus.Register("File/New Scene", () => { if (CanChangeDocument()) workspace.NewScene(); }, 110, CanEdit);
            menus.Register("File/Open Scene…", OpenSceneFromFile, 110, CanEdit);
            menus.Register("File/Save Scene", () => SaveScene(false), 120, () => CanEdit() && !workspace.EditingPrefab);
            menus.Register("File/Save Scene As…", () => SaveScene(true), 120, () => CanEdit() && !workspace.EditingPrefab);
            menus.Register("File/Save Prefab", () => SaveScene(false), 120, () => CanEdit() && workspace.EditingPrefab);
            menus.Register("File/Back to Scene", () => LeavePrefab(), 120, () => CanEdit() && workspace.EditingPrefab);
            menus.Register("File/Build…", () => OpenDockPanel("build"), 130, HasProject);
            menus.Register("File/Exit", RequestExit, 190);

            menus.Register("Edit/Undo Scene Edit", () => workspace.ApplySceneHistory(false), 200, () => CanEdit() && workspace.CanUndoSceneEdit);
            menus.Register("Edit/Redo Scene Edit", () => workspace.ApplySceneHistory(true), 200, () => CanEdit() && workspace.CanRedoSceneEdit);
            menus.Register("Edit/Duplicate GameObject", () => { if (scene.Selection is { } selected) scene.Duplicate(selected); }, 210, HasSelection);
            menus.Register("Edit/Delete GameObject", () => { if (scene.Selection is { } selected) scene.Delete(selected); }, 210, HasSelection);
            menus.Register("Edit/Project Settings…", () => _editorSettings.OpenProjectSettings("Project/Player"), 220, HasProject);
            menus.Register("Edit/Preferences…", () => _editorSettings.OpenUserPreferences("Preferences/General"), 220);

            RegisterAssetCreationMenus(menus, CanEdit);
            menus.Register("Assets/Import…", ImportProjectAsset, 410, () => CanEdit() && !_packages);
            menus.Register("Assets/Refresh", workspace.RefreshAssets, 420);
            menus.Register("Assets/Open C# Solution…", workspace.OpenScriptWorkspace, 430, HasProject);
            menus.Register("Assets/Open Shader Workspace…", workspace.OpenShaderWorkspace, 430, HasProject);
            menus.Register("Assets/Compile C# Scripts", CompileScripts, 440, () => CanEdit() && !workspace.EditingPrefab);
            menus.Register("Assets/Lock Assembly Reload", () =>
            {
                EditorApplication.ManualReloadLock = !EditorApplication.ManualReloadLock;
                Log(EditorApplication.IsReloadAssembliesLocked ? "Assembly reload locked." : "Assembly reload unlocked.");
            }, 441, HasProject, () => EditorApplication.ManualReloadLock);
            menus.Register("Assets/Validate Shaders", ValidateProjectShaders, 440, HasProject);
            menus.Register("Assets/Convert Legacy Shaders to ShaderLab…", () => workspace.ConvertLegacyShadersToShaderLab(Log), 440, CanEdit);
            menus.Register("Assets/Compute Preview", () => OpenDockPanel("compute-preview"), 450, HasProject);
            menus.Register("Assets/Virtual Texture", () => OpenDockPanel("virtual-texture"), 450, HasProject);

            menus.Register("GameObject/Terrain/Edit Terrain", () => OpenDockPanel("terrain-tools"), 300, HasProject);
            menus.Register("Scene/Transform Precision/Double", () => scene.SetTransformPrecision(TransformPrecision.Double),
                600, CanEdit, () => scene.Scene.TransformPrecision == TransformPrecision.Double);
            menus.Register("Scene/Transform Precision/Single", () =>
            {
                if (scene.Scene.TransformPrecision != TransformPrecision.Single &&
                    WindowsDialogs.Confirm(_window.Handle, "Convert transforms to single precision? Coordinates will be rounded."))
                    scene.SetTransformPrecision(TransformPrecision.Single);
            }, 600, CanEdit, () => scene.Scene.TransformPrecision == TransformPrecision.Single);
            menus.Register("Scene/Viewport Settings", () => OpenDockPanel("view-settings"), 610);
            menus.Register("Scene/Mesh Sculpt", () => OpenDockPanel("mesh-sculpt"), 610, HasProject);

            int priority = 800;
            foreach (string id in new[] { "scene", "game", "hierarchy", "inspector", "project", "console", "layers" })
                RegisterPanelMenu(menus, id, "Window", _dockPanels[id], priority++);
            RegisterPanelMenu(menus, "stats", "Window/Analysis", "Rendering Stats", 850);
#if BLADE_WEBVIEW_WINDOWS
            menus.Register("Window/Web Preview", ToggleWebPreview, 870, isChecked: () => _webOverlays.IsPreviewOpen);
#endif

            menus.Register("Layout/Save Layout…", () => EditText("Layout name", "", name =>
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                _dockState.Named[name] = _dockLayout.Copy();
                RefreshSavedLayoutMenus(menus);
                SaveDockLayout();
            }), 950);
            menus.Register("Layout/Reset to Default", () => ApplyDockLayout(DefaultDockLayout(false)), 980);
            menus.Register("Layout/Compact Workspace", () => ApplyDockLayout(DefaultDockLayout(false, compact: true)), 990);
            RefreshSavedLayoutMenus(menus);
            return menus;
        }
        catch { menus.Dispose(); throw; }
    }

    private void RefreshSavedLayoutMenus(EditorMenuScope owner)
    {
        _savedLayoutsMenu?.Dispose();
        var menus = _savedLayoutsMenu = owner.CreateScope();
        foreach (string name in _dockState.Named.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            menus.Register(AvailableMenuPath("Layout/Load Layout", name),
                () => ApplyDockLayout(_dockState.Named[name].Copy()), 900);
            menus.Register(AvailableMenuPath("Layout/Delete Layout", name), () =>
            {
                _dockState.Named.Remove(name);
                RefreshSavedLayoutMenus(owner);
                SaveDockLayout();
            }, 970);
        }
    }

    private IDisposable RegisterPanelMenu(IEditorMenuRegistry menus, string id, string group, string title, int priority = 840) =>
        menus.Register(AvailableMenuPath(group, title), () => OpenDockPanel(id), priority,
            isChecked: () => FindDockPanel(id) is { } panel && panel.Group.SelectedTab == id &&
                (_maximized == null || panel.Group == _maximized || panel.Tree != _dockLayout.Main));

    private string AvailableMenuPath(string group, string label)
    {
        string path = $"{group}/{label.Replace('/', '\u2215').Replace('\\', '\u2216').Trim()}";
        var entries = _editorMenus.Entries;
        string candidate = path;
        for (int suffix = 2; entries.Any(entry => string.Equals(entry.Path, candidate, StringComparison.OrdinalIgnoreCase) ||
            entry.Path.StartsWith(candidate + "/", StringComparison.OrdinalIgnoreCase)); ++suffix)
            candidate = $"{path} ({suffix})";
        return candidate;
    }

    private void OpenSceneFromFile()
    {
        var workspace = _document.Workspace;
        if (workspace.Project is not { } project ||
            WindowsDialogs.Pick(_window.Handle, "Blade Scene (*.bladescene)\0*.bladescene\0\0", project.Assets.AssetsDirectory) is not { } file)
            return;
        workspace.RefreshAssets();
        var asset = project.Assets.Items.FirstOrDefault(item =>
            item.Kind == AssetKind.Scene && ProjectFiles.PathComparer.Equals(item.FullPath, file))
            ?? throw new InvalidOperationException("Select a scene inside the project Assets directory.");
        OpenProjectScene(asset.Id);
    }

    private async void ValidateProjectShaders()
    {
        try { await _document.Workspace.ValidateShadersAsync(Log, CancellationToken.None); }
        catch (Exception error) { Log(error.Message); }
    }

    private readonly record struct MenuItem(string Path, string Label, EditorMenuEntry? Command);
    private readonly record struct MenuHit(string Path, DockRect Bounds, Action? Activate, int Depth = 0, string? OpenOnHover = null)
    {
        public bool IsSubmenuItem => OpenOnHover != null;
    }
    private readonly record struct MenuHeading(MenuItem Item, DockRect Bounds, string[] Lines);
    private sealed record MenuBar(IReadOnlyList<EditorMenuEntry> Entries, List<MenuHeading> Headings, DockRect ProjectTitle, float Height);

    private static IEnumerable<MenuItem> MenuItems(IReadOnlyList<EditorMenuEntry> entries, string group)
    {
        string prefix = group.Length == 0 ? "" : group + "/";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!entry.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string suffix = entry.Path[prefix.Length..];
            int separator = suffix.IndexOf('/');
            string label = separator < 0 ? suffix : suffix[..separator];
            if (seen.Add(label)) yield return new(prefix + label, label, separator < 0 ? entry : null);
        }
    }

    private MenuBar LayoutMenuBar(float width)
    {
        var entries = _editorMenus.Entries;
        var headings = MenuItems(entries, "").OrderBy(item =>
        {
            int index = Array.IndexOf(MainMenuOrder, item.Label);
            return index < 0 ? MainMenuOrder.Length : index;
        });
        var layout = new List<MenuHeading>();
        float x = 3, y = 0, rowHeight = MenuHeight;
        float fullRight = width - 3;
        float right = fullRight - (_window.IsBorderless ? 59 : 0);
        foreach (var item in headings)
        {
            float span = Math.Max(40, MathF.Ceiling(MeasureMenuText(item.Label) + MenuHeadingPadding * 2));
            if (x + span > right && (x > 3 || right < fullRight))
            {
                y += rowHeight;
                x = 3;
                right = fullRight;
                rowHeight = MenuHeight;
            }
            string[] lines = [item.Label];
            if (x + span > right)
            {
                span = Math.Max(0, right - x);
                lines = WrapMenuHeading(item.Label, span - MenuHeadingPadding * 2);
                rowHeight = lines.Length * MenuHeight;
            }
            layout.Add(new(item, new(x, y, span, rowHeight), lines));
            x += span;
        }
        return new(entries, layout, new(x + 8, y, Math.Max(0, right - x - 8), MenuHeight), y + rowHeight);
    }

    private float MeasureMenuText(string label) => _window.MeasureTextWidth(label, Theme.Font);

    private string[] WrapMenuHeading(string label, float width)
    {
        var lines = new List<string>();
        int start = 0;
        foreach (int next in StringInfo.ParseCombiningCharacters(label))
        {
            if (next == 0) continue;
            int end = StringInfo.GetNextTextElementLength(label, next) + next;
            if (MeasureMenuText(label[start..end]) <= width) continue;
            lines.Add(label[start..next]);
            start = next;
        }
        lines.Add(label[start..]);
        return lines.ToArray();
    }

    private void DrawMenuBar(float width, MenuBar menuBar)
    {
        _menuHits.Clear();
        _menuPopups.Clear();
        foreach (var heading in menuBar.Headings) DrawHeading(heading);
        var title = menuBar.ProjectTitle;
        Text(title.X, title.Y, title.W, title.H,
            _document.ProjectName + (_document.Workspace.HasUnsavedChanges ? " *" : ""), Secondary, Theme.Font);

        if (_openMenuPath is not { } open || _edit != null) return;
        bool context = _contextMenu != null;
        var entries = _contextMenu?.Entries ?? menuBar.Entries;
        if (MenuItems(entries, open).Any())
        {
            // A submenu is placed alongside the row that opened it. Draw ancestors first.
            _window.BeginOverlay();
            var groups = open.Split('/');
            int heading = _menuHits.FindIndex(item => item.Path == groups[0]);
            if (heading < 0 && !context) { CloseMenus(); return; }
            DockRect anchor = context ? _contextMenuAnchor : _menuHits[heading].Bounds;
            string group = "";
            for (int level = 0; level < groups.Length; ++level)
            {
                group = level == 0 ? groups[level] : group + "/" + groups[level];
                string? searchRoot = SearchableContextMenu(group);
                var visibleEntries = context && searchRoot != null && _projectCreateSearch.Length != 0
                    ? entries.Where(entry => entry.Path.StartsWith(searchRoot + "/", StringComparison.Ordinal) &&
                        _projectCreateSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
                            entry.Path[(searchRoot.Length + 1)..].Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray()
                    : entries;
                var items = MenuItems(visibleEntries, group).ToArray();
                if (items.Length == 0 && context && group == searchRoot)
                    items = [new(group + "/Empty", group == InspectorAddComponentMenu ? "No matching components" : "No matching creation commands", null)];
                if (items.Length == 0) break;
                string? child = level + 1 < groups.Length ? group + "/" + groups[level + 1] : null;
                if (DrawMenuLevel(group, items, anchor, width, level == 0, child, context) is not { } next) break;
                anchor = next;
            }
        }
        else CloseMenus();
        UpdateMenuHover();

        void DrawHeading(MenuHeading heading)
        {
            var item = heading.Item;
            var bounds = heading.Bounds;
            if (_openMenuPath == item.Path || _openMenuPath?.StartsWith(item.Path + "/", StringComparison.Ordinal) == true)
                DrawBox(bounds, Theme.Hover, Theme.Divider);
            for (int line = 0; line < heading.Lines.Length; ++line)
                Text(bounds.X + MenuHeadingPadding, bounds.Y + line * MenuHeight,
                    bounds.W - MenuHeadingPadding * 2, MenuHeight, heading.Lines[line], Ink, Theme.Font);
            _menuHits.Add(new(item.Path, bounds, item.Command is { } command ? () => ExecuteMenuCommand(command) : () =>
            {
                if (_openMenuPath == item.Path || _openMenuPath?.StartsWith(item.Path + "/", StringComparison.Ordinal) == true)
                    CloseMenus();
                else OpenMenu(item.Path);
            }));
        }
    }

    private DockRect? DrawMenuLevel(string group, MenuItem[] items, DockRect anchor, float width,
        bool first, string? openChild, bool context)
    {
        float windowHeight = _bounds.Height / _bounds.Scale;
        bool search = context && SearchableContextMenu(group) == group;
        int searchRows = search ? 1 : 0;
        float popupWidth = Math.Min(width, Math.Max(170, MathF.Ceiling(items.Max(item => MeasureMenuText(item.Label)) + 46)));
        int visible = Math.Clamp((int)((windowHeight - _menuBarHeight - 8) / MenuRowHeight) - searchRows, 0, items.Length);
        if (visible == 0) return null;
        int maxScroll = items.Length - visible;
        int offset = _menuScroll[group] = Math.Clamp(_menuScroll.GetValueOrDefault(group), 0, maxScroll);
        float height = (visible + searchRows) * MenuRowHeight + 8;
        float x = first ? Math.Min(anchor.X, width - popupWidth)
            : anchor.Right + popupWidth <= width ? anchor.Right : Math.Max(0, anchor.X - popupWidth);
        float top = first ? (context ? anchor.Bottom : _menuBarHeight) : anchor.Y - 4;
        float y = Math.Clamp(top, _menuBarHeight, Math.Max(_menuBarHeight, windowHeight - height));
        var popup = new DockRect(x, y, popupWidth, height);
        Fill(popup.X, popup.Y, popup.W, popup.H, Theme.Menu);
        _menuPopups.Add((group, popup, maxScroll));
        int depth = _menuPopups.Count;
        _menuHits.Add(new(group, popup, null, depth));
        if (search)
        {
            var field = new DockRect(x + 4, y + 4, popupWidth - 8, MenuRowHeight);
            DrawBox(field, Theme.Input, Theme.Divider);
            Text(field.X + 7, field.Y, field.W - 14, field.H, _projectCreateSearch.Length == 0
                ? group == InspectorAddComponentMenu ? "Search components" : "Search Create"
                : _projectCreateSearch, _projectCreateSearch.Length == 0 ? Secondary : Ink, Theme.Font);
            y += MenuRowHeight;
        }
        DockRect? active = null;
        foreach (var item in items.Skip(offset).Take(visible))
        {
            var row = new DockRect(x + 4, y + 4, popupWidth - 8, MenuRowHeight);
            var command = item.Command;
            bool enabled = !search || item.Path != group + "/Empty", selected = false;
            if (command != null)
            {
                try { enabled = command.CanExecute; selected = command.IsCheckable && command.IsChecked; }
                catch (Exception error) { enabled = false; _status = error.Message; }
            }
            bool branchOpen = item.Path == openChild;
            if (branchOpen) active = row;
            if (branchOpen || selected || enabled && item.Path == _hoveredSubmenuPath)
                DrawBox(row, Theme.Hover, Theme.Divider);
            if (selected) Text(row.X + 3, row.Y, 15, row.H, "✓", Ink, Theme.Font);
            Text(row.X + 21, row.Y, row.W - 38, row.H, item.Label, enabled ? Ink : Theme.Disabled, Theme.Font);
            if (command == null && enabled) DrawChevron(new(row.Right - 17, row.Y, 15, row.H), down: false, Secondary);
            _menuHits.Add(new(item.Path, row, !enabled ? null : command != null
                ? () => ExecuteMenuCommand(command)
                : () => { _openMenuPath = item.Path; _dirty = true; }, depth, command == null && enabled ? item.Path : group));
            y += MenuRowHeight;
        }
        return active;
    }

    private void OpenMenu(string path)
    {
        _contextMenu?.Dispose();
        _contextMenu = null;
        _projectCreateSearch = "";
        _openMenuPath = path;
        _menuScroll.Clear();
        _dirty = true;
    }

    private void OpenContextMenu(string path, DockRect anchor, EditorMenuRegistry menu)
    {
        OpenMenu(path);
        _contextMenu = menu;
        _contextMenuAnchor = anchor;
    }

    private void CloseMenus()
    {
        _openMenuPath = null;
        _contextMenu?.Dispose();
        _contextMenu = null;
        _projectCreateSearch = "";
        _menuPointer = null;
        _hoveredSubmenuPath = null;
        _menuScroll.Clear();
        _menuHits.RemoveAll(item => item.Bounds.Y >= _menuBarHeight);
        _menuPopups.Clear();
        _dirty = true;
    }

    private void ExecuteMenuCommand(EditorMenuEntry command)
    {
        using var context = _contextMenu;
        _contextMenu = null;
        CloseMenus();
        try { using var scope = _document.EnterScope(); command.TryExecute(); }
        catch (Exception error) { Log(error.Message); }
    }

    private bool HandleMenuInput(EditorWindow.Input input)
    {
        if (_edit != null || _bounds.Scale <= 0) return false;
        if (_contextMenu != null && _openMenuPath is { } open && SearchableContextMenu(open) is { } searchRoot)
        {
            string previous = _projectCreateSearch;
            if (input.Kind == EditorWindow.InputKind.Text && input.Character is >= 32 and <= char.MaxValue && previous.Length < 100)
                _projectCreateSearch += (char)input.Character;
            else if (input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Backspace && previous.Length != 0)
                _projectCreateSearch = previous[..StringInfo.ParseCombiningCharacters(previous)[^1]];
            if (_projectCreateSearch != previous)
            {
                _openMenuPath = searchRoot;
                _menuScroll.Clear();
                _dirty = true;
                return true;
            }
        }
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        if (MenuOpen && input.Kind == EditorWindow.InputKind.PointerMove)
        {
            _menuPointer = (x, y);
            UpdateMenuHover(pointerMoved: true);
        }
        if (input.Kind is EditorWindow.InputKind.PointerLeave or EditorWindow.InputKind.PointerCancel or EditorWindow.InputKind.FocusLost)
        {
            _menuPointer = null;
            UpdateMenuHover();
        }
        if (MenuOpen && input.Kind == EditorWindow.InputKind.Wheel)
        {
            _menuPointer = (x, y);
            int index = _menuPopups.FindLastIndex(item => item.Bounds.Contains(x, y));
            if (index >= 0)
            {
                var popup = _menuPopups[index];
                _menuScroll[popup.Path] = Math.Clamp(_menuScroll.GetValueOrDefault(popup.Path) - Math.Sign(input.Wheel) * 3, 0, popup.MaxScroll);
                if (index + 1 < _menuPopups.Count) _openMenuPath = popup.Path;
                _dirty = true;
            }
            return true;
        }
        if (input.Kind != EditorWindow.InputKind.PointerUp || input.Button != 0) return false;
        int hit = _menuHits.FindLastIndex(item => item.Bounds.Contains(x, y));
        if (hit >= 0) { _menuHits[hit].Activate?.Invoke(); return true; }
        if (!MenuOpen) return false;
        CloseMenus();
        return true;
    }

    private static string? SearchableContextMenu(string path)
    {
        if (path == ProjectCreatePath || path.StartsWith(ProjectCreatePath + "/", StringComparison.Ordinal)) return ProjectCreatePath;
        if (path == InspectorAddComponentMenu || path.StartsWith(InspectorAddComponentMenu + "/", StringComparison.Ordinal)) return InspectorAddComponentMenu;
        return null;
    }

    private void UpdateMenuHover(bool pointerMoved = false)
    {
        string? hovered = null;
        if (_menuPointer is { } point)
        {
            var hit = _menuHits.FindLast(item => item.Bounds.Contains(point.X, point.Y));
            if (hit.IsSubmenuItem) hovered = hit.Path;
            if (pointerMoved && _contextMenu != null && hit.OpenOnHover is { } path &&
                _openMenuPath != path && _openMenuPath?.StartsWith(hit.Path + "/", StringComparison.Ordinal) != true)
            {
                // A branch opens its children. A command (even disabled) keeps only its own level.
                _openMenuPath = path;
                // Queued input may arrive before the next paint. Retire the old branch's hit targets now.
                if (_menuPopups.Count > hit.Depth)
                {
                    _menuPopups.RemoveRange(hit.Depth, _menuPopups.Count - hit.Depth);
                    _menuHits.RemoveAll(item => item.Depth > hit.Depth);
                }
                _dirty = true;
            }
        }
        if (_hoveredSubmenuPath == hovered) return;
        _hoveredSubmenuPath = hovered;
        _dirty = true;
    }
}
