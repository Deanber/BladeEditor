using System.Diagnostics;
using BladeEditor.EditorUI;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private const float DockSplitterWidth = 1;
    private const float DockSplitterHitPadding = 3;
    private const float DockTabHeight = 29;
    private readonly Dictionary<string, string> _dockPanels = new(StringComparer.Ordinal)
    {
        ["scene"] = "Scene", ["game"] = "Game", ["hierarchy"] = "Hierarchy",
        ["inspector"] = "Inspector", ["project"] = "Project", ["console"] = "Console",
        ["layers"] = "Layers", ["build"] = "Build", ["stats"] = "Rendering Stats",
        ["settings"] = "Project Settings", ["preferences"] = "Preferences",
        ["terrain-tools"] = "Terrain Tools", ["extensions"] = "Project Commands",
        ["compute-preview"] = "Compute Preview",
        ["create-objects"] = "Create Object", ["create-assets"] = "Create Asset", ["view-settings"] = "Viewport Settings",
        ["mesh-sculpt"] = "Mesh Sculpt", ["virtual-texture"] = "Virtual Texture"
    };

    private DockLayout _dockLayout = null!;
    private DockLayoutState _dockState = null!;
    private DockLayoutStore _dockStore = null!;
    private bool _persistDock;
    private readonly Dictionary<string, int> _panelScroll = new(StringComparer.Ordinal);

    private readonly record struct DockRect(float X, float Y, float W, float H)
    {
        public float Right => X + W;
        public float Bottom => Y + H;
        public bool Contains(float x, float y) => x >= X && x < Right && y >= Y && y < Bottom;
        public bool IsEmpty => W <= 0 || H <= 0;
    }

    private sealed record DockArea(DockTree Tree, DockGroup Group, DockRect Bounds);
    private sealed record DockTab(DockArea Area, string Id, DockRect Bounds);

    private void InitializeDocking(bool smoke)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BladeEngine", "Editor");
        _persistDock = !smoke;
        _dockStore = new DockLayoutStore(Path.Combine(folder, "native-dock-layouts.json"));
        _dockState = smoke ? new DockLayoutState() : _dockStore.Load(_dockPanels.Keys);
        _dockLayout = _dockState.Current ?? DefaultDockLayout(smoke);
    }

    private static DockLayout DefaultDockLayout(bool smoke, bool compact = false)
    {
        var viewport = new DockGroup(["scene", "game"]);
        if (!smoke)
        {
            if (compact)
            {
                var body = new DockSplit(SplitDirection.Vertical, viewport, new DockGroup(["project", "console"]), 0.72);
                return new(new DockTree(new DockSplit(SplitDirection.Horizontal, body,
                    new DockGroup(["hierarchy", "inspector", "layers"]), 0.67)), []);
            }
            var top = new DockSplit(SplitDirection.Horizontal, new DockGroup(["hierarchy"]), viewport, 0.23);
            var workspace = new DockSplit(SplitDirection.Vertical, top, new DockGroup(["project", "console"]), 0.72);
            return new(new DockTree(new DockSplit(SplitDirection.Horizontal, workspace, new DockGroup(["inspector", "layers"]), 0.75)), []);
        }
        var details = new DockGroup(["inspector", "layers", "project", "console"]);
        return new(new DockTree(new DockSplit(SplitDirection.Horizontal,
            new DockGroup(["hierarchy"]), new DockSplit(SplitDirection.Horizontal, viewport, details, 0.76), 0.16)), []);
    }

    private IEnumerable<DockTree> DockTrees() =>
        _dockLayout.Floating.Select(item => item.Tree).Prepend(_dockLayout.Main);

    private (DockTree Tree, DockGroup Group)? FindDockPanel(string id)
    {
        foreach (var tree in DockTrees())
            foreach (var group in tree.Groups)
                if (group.IndexOf(id) >= 0) return (tree, group);
        return null;
    }

    private void OpenDockPanel(string id)
    {
        if (FindDockPanel(id) is { } found)
        {
            SelectDockPanel(found.Group, id);
            if (found.Tree != _dockLayout.Main) SurfaceFor(found.Tree)?.Window.Activate();
            return;
        }
        var group = _dockLayout.Main.Groups.FirstOrDefault(node => node.IndexOf("inspector") >= 0)
            ?? _dockLayout.Main.Groups.First();
        group.Insert(group.Tabs.Count, id);
        SelectDockPanel(group, id);
    }

    private void SelectDockPanel(DockGroup group, string id)
    {
        group.Select(id);
        var tree = DockTrees().FirstOrDefault(candidate => candidate.Contains(group));
        var surface = tree == null ? null : SurfaceFor(tree);
        if (surface != null)
        {
            if (surface.Maximized != null && surface.Maximized != group) surface.Maximized = null;
            if (id is "scene" or "game") surface.PreferredViewport = id;
        }
        SaveDockLayout();
    }

    private void SaveDockLayout()
    {
        _dockState.Current = _dockLayout;
        if (_persistDock && !_dockStore.TrySave(_dockState)) _status = "Could not save the window layout.";
        _dirty = true;
    }

    private void RemoveDockPanel(DockTree tree, DockGroup group, string id)
    {
        tree.Remove(group, id);
        if (SurfaceFor(tree) is { } surface && surface.Maximized == group && !tree.Contains(group))
            surface.Maximized = null;
        if (tree != _dockLayout.Main && tree.Root is DockGroup { Tabs.Count: 0 })
            _dockLayout = _dockLayout with { Floating = _dockLayout.Floating.Where(item => item.Tree != tree).ToArray() };
    }

    private void ApplyDockLayout(DockLayout layout)
    {
        CancelDockDrag();
        _dockHome.Clear();
        foreach (var surface in Surfaces()) surface.Maximized = null;
        _dockLayout = layout;
        SaveDockLayout();
    }

    private void DrawDockWorkspace(float width, float height)
    {
        _dockAreas.Clear();
        _dockTabs.Clear();
        _hierarchyRows.Clear();
        _hierarchyContent = default;
        _splitters.Clear();
        _dockViewport = default;
        _surface.DockWorkspace = default;
        _game = false;
        _centerWidth = 0;
        _centerHeight = 0;
        float top = _surface.IsMain ? _menuBarHeight + 29 : 0;
        var bounds = new DockRect(0, top, width, height - top - 22);
        if (bounds.W < 80 || bounds.H < 55) return;
        _surface.DockWorkspace = bounds;
        var tree = SurfaceTree;
        if (!_surface.IsMain)
        {
            string caption = FloatingCaption(tree);
            if (_surface.Caption != caption) _window.SetTitle(_surface.Caption = caption);
        }
        DrawDockNode(tree, _maximized is { } group && tree.Contains(group) ? group : tree.Root, bounds);
    }

    private void DrawDockNode(DockTree tree, DockNode node, DockRect rect)
    {
        const float gap = DockSplitterWidth, stripHeight = DockTabHeight;
        if (node is DockSplit split)
        {
            bool horizontal = split.Direction == SplitDirection.Horizontal;
            float available = Math.Max(0, (horizontal ? rect.W : rect.H) - gap);
            float min = Math.Min(horizontal ? 96 : 62, available * 0.5f);
            float first = Math.Clamp((float)split.Ratio * available, min, available - min);
            var grip = horizontal ? new DockRect(rect.X + first, rect.Y, gap, rect.H)
                : new DockRect(rect.X, rect.Y + first, rect.W, gap);
            _splitters.Add((split, rect, grip));
            DrawDockNode(tree, split.First, horizontal ? rect with { W = first } : rect with { H = first });
            DrawDockNode(tree, split.Second, horizontal
                ? rect with { X = grip.Right, W = available - first }
                : rect with { Y = grip.Bottom, H = available - first });
            Fill(grip.X, grip.Y, grip.W, grip.H, Theme.Splitter);
            return;
        }

        var group = (DockGroup)node;
        var area = new DockArea(tree, group, rect);
        _dockAreas.Add(area);
        Fill(rect.X, rect.Y, rect.W, rect.H, Panel);
        Fill(rect.X, rect.Y, rect.W, stripHeight, Theme.TabStrip);
        if (group.SelectedTab is not { } selected)
        {
            Text(rect.X + 8, rect.Y, rect.W - 16, 29, "Open a panel from Window", Secondary);
            return;
        }
        var tabs = group.Tabs;
        bool showPin = !_surface.IsMain && !group.IsLocked(selected) && rect.W >= 148;
        float toolsWidth = showPin ? 82 : 55;
        if (tabs.Count > 1 && rect.W < 55 * tabs.Count + toolsWidth)
            tabs = [selected];
        float x = rect.X + 3;
        float tabWidth = Math.Max(0, Math.Min(150, (rect.W - toolsWidth - 3) / tabs.Count));
        foreach (string tab in tabs)
        {
            var bounds = new DockRect(x, rect.Y, tabWidth, stripHeight);
            if (tab == selected)
            {
                Fill(bounds.X, bounds.Y, bounds.W, bounds.H, Theme.TabSelected);
                Fill(bounds.X, bounds.Y, bounds.W, 2, Theme.TabAccent);
            }
            bool locked = group.IsLocked(tab);
            Text(bounds.X + 9, bounds.Y, bounds.W - (locked ? 29 : 14), bounds.H, _dockPanels[tab],
                tab == selected ? Ink : Secondary, Theme.Font);
            if (locked && bounds.W >= 22) DrawDockLock(bounds.Right - 17, bounds.Y + 8);
            _dockTabs.Add(new(area, tab, bounds));
            x += tabWidth;
        }
        if (showPin)
            Button(rect.Right - 81, rect.Y + 3, 26, "↩", () => PinDockTab(new(area, selected, default)));
        if (tabs.Count < group.Tabs.Count)
        {
            Button(rect.Right - 54, rect.Y + 3, 26, "", () =>
                SelectDockPanel(group, group.Tabs[(group.IndexOf(selected) + 1) % group.Tabs.Count]));
            DrawChevron(new(rect.Right - 54, rect.Y + 3, 26, 26), down: false, Ink);
        }
        else
            Button(rect.Right - 54, rect.Y + 3, 26, "□", () => _maximized = _maximized == group ? null : group);
        Button(rect.Right - 27, rect.Y + 3, 24, "×", () => { RemoveDockPanel(tree, group, selected); SaveDockLayout(); });

        var content = new DockRect(rect.X, rect.Y + stripHeight, rect.W, Math.Max(0, rect.H - stripHeight));
        _panelClip = content;
        try { DrawDockPanel(selected, content); }
        finally { _panelClip = null; }
    }

    private void DrawDockLock(float x, float y)
    {
        Fill(x + 2, y, 6, 1, Secondary);
        Fill(x + 1, y + 1, 1, 4, Secondary);
        Fill(x + 8, y + 1, 1, 4, Secondary);
        Fill(x, y + 5, 10, 7, Secondary);
        Fill(x + 4, y + 7, 2, 3, Theme.TabSelected);
    }

    private void DrawDockPanel(string id, DockRect content)
    {
        float x = content.X + 8, y = content.Y + 4, width = content.W - 16;
        int rows = Math.Max(0, (int)((content.H - 4) / 27));
        int offset = _panelScroll.GetValueOrDefault(id);
        switch (id)
        {
            case "scene":
            case "game":
                bool preferredVisible = FindDockPanel(_preferredViewport) is { } selected && selected.Tree == SurfaceTree &&
                    selected.Group.SelectedTab == _preferredViewport && (_maximized == null || selected.Group == _maximized);
                if (preferredVisible && id != _preferredViewport)
                {
                    Button(x, y, width, $"Activate {_dockPanels[id]}", () => { _preferredViewport = id; _dirty = true; });
                    break;
                }
                _game = id == "game";
                if (_document.Manifest != null)
                {
                    y = _game ? DrawGameTools(x, y, width, content.Bottom) : DrawSceneTools(x, y, width, content.Bottom);
                    _dockViewport = new(x, y, Math.Max(0, width), Math.Max(0, content.Bottom - y - 6));
                    _centerWidth = _dockViewport.W;
                    _centerHeight = _dockViewport.H;
                    if (!_game) DrawScenePalette(_dockViewport);
                }
                break;
            case "hierarchy":
                DrawHierarchy(content, x, y, width, offset);
                break;
            case "project": DrawAssets(content, offset); break;
            case "console": DrawConsole(content); break;
            case "layers": DrawLayers(content); break;
            case "inspector":
                if (_document.Workspace.Selection is { } resource) DrawAssetActions(resource, x, y, width, offset);
                else if (_document.Selection is { } owner)
                    DrawObjectInspector(owner, x, y, width, offset);
                else Text(x, y, width, 28, "Select an object or asset.", Secondary, Theme.Font);
                break;
            case "build": DrawBuildPanel(x, y, width, offset); break;
            case "stats": DrawStats(x, y, width, offset); break;
            case "settings": DrawSettingsPanel(_projectSettings, content); break;
            case "preferences": DrawSettingsPanel(_preferences, content); break;
            case "terrain-tools": DrawTerrainPanel(x, y, width, offset); break;
            case "compute-preview": DrawComputePreview(x, y, width, offset); break;
            case "create-objects": DrawObjectCreation(x, y, width, offset); break;
            case "create-assets": DrawAssetCreation(x, y, width, offset); break;
            case "view-settings": DrawViewportSettings(x, y, width, offset); break;
            case "mesh-sculpt": DrawMeshSculpt(x, y, width, offset); break;
            case "virtual-texture": DrawVirtualTexture(x, y, width, offset); break;
            default:
                if (_editorUIPanels.TryGetValue(id, out var panel)) DrawEditorUI(id, panel.Root, content, panel.Host);
                else DrawExtensionPanel(id, x, y, width, offset);
                break;
        }
    }

    private bool ClipRow(float x, float y, ref float width, float height)
    {
        if (_panelClip is { } clip)
        {
            if (x < clip.X || y < clip.Y || y + height > clip.Bottom) return false;
            width = Math.Min(width, clip.Right - x);
        }
        return width > 0 && height > 0;
    }

    private bool HandleDockInput(EditorWindow.Input input)
    {
        if (_bounds.Scale <= 0 || _edit != null) return false;
        if (MenuOpen) return false;

        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        var area = _dockAreas.FindLast(item => item.Bounds.Contains(x, y));
        if (input.Kind == EditorWindow.InputKind.PointerUp && input.Button == 1 &&
            _dockTabs.FindLast(tab => tab.Bounds.Contains(x, y)) is { } contextTab)
        {
            ShowDockTabMenu(contextTab, x, y);
            return true;
        }
        if (input.Kind == EditorWindow.InputKind.Wheel && area?.Group.SelectedTab is { } id && id is not ("scene" or "game"))
        {
            if (_controlScrollLimits.TryGetValue(id, out float limit))
            {
                _controlScroll[id] = Math.Clamp(_controlScroll.GetValueOrDefault(id) - Math.Sign(input.Wheel) * 72, 0, limit);
                _dirty = true;
                return true;
            }
            int step = id == "project" && _projectGrid ? 48 : 3;
            int next = Math.Max(0, _panelScroll.GetValueOrDefault(id) - Math.Sign(input.Wheel) * step);
            if (id == "inspector" && _surface.InspectorMaxScroll is { } max) next = Math.Min(next, max);
            _panelScroll[id] = next;
            _dirty = true;
            return true;
        }
        if (input.Button != 0 || input.Kind != EditorWindow.InputKind.PointerDown) return false;
        if (_dockTabs.FindLast(tab => tab.Bounds.Contains(x, y)) is { } tab)
        {
            _controlFocus = _controlPressed = null;
            _dockDrag = new(_surface, tab, _window.ToScreen(input.X, input.Y));
            return true;
        }
        return false;
    }

    private bool BeginDockSplitterDrag(EditorWindow.Input input)
    {
        if (input.Kind != EditorWindow.InputKind.PointerDown || input.Button != 0 ||
            _bounds.Scale <= 0 || _edit != null || MenuOpen) return false;

        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        var splitter = _splitters.Find(item => IsDockSplitterAt(item.Split, item.Grip, x, y));
        if (splitter.Split == null) return false;
        _dragSplitter = splitter;
        _surface.SplitterGrabOffset = splitter.Split.Direction == SplitDirection.Horizontal
            ? x - splitter.Grip.X : y - splitter.Grip.Y;
        return true;
    }

    private static bool IsDockSplitterAt(DockSplit split, DockRect grip, float x, float y)
    {
        var hit = split.Direction == SplitDirection.Horizontal
            ? grip with { X = grip.X - DockSplitterHitPadding, W = grip.W + 2 * DockSplitterHitPadding }
            : grip with { Y = grip.Y - DockSplitterHitPadding, H = grip.H + 2 * DockSplitterHitPadding };
        return hit.Contains(x, y);
    }

    private void DrawBuildPanel(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        if (_document.Workspace.Project is not { } project)
        {
            fields.Message("Open a project to build a Player.");
        }
        else if (_build == null)
        {
            const string web = "Web (HTML5)";
            fields.Choice("Platform", new[] { "Windows x64", web }, () => _webTarget ? web : "Windows x64",
                value => { _webTarget = value == web; _buildLog.Clear(); });
            string[] configurations = _webTarget ? [] : PlayerBuild.Configurations();
            if (!_webTarget && configurations.Length == 0) fields.Message("The Windows x64 Player SDK is unavailable.");
            else
            {
                if (!_webTarget)
                {
                    fields.Choice("Windows x64 Configuration", configurations,
                        () => _buildConfiguration ?? configurations[0], value => _buildConfiguration = value);
                    fields.ReadOnlyText("Protection", project.Settings.PlayerKeyId == null ? "Automatic" : "Automatic + External Key");
                }
                fields.Text("Package Folder", () => _buildOutput ?? Path.Combine(project.RootDirectory, "Build", "Packages"), value =>
                {
                    if (!Path.IsPathFullyQualified(value)) return false;
                    _buildOutput = Path.GetFullPath(value);
                    return true;
                }, "Absolute folder to store packages");
                if (DrawBuildSelection(fields, project))
                {
                    fields.Button("Build", "Build", () => StartBuild(false));
                    fields.Button("Run", "Build and Run", () => StartBuild(true));
                }
            }
            if ((_webTarget ? _webPackage : _package) is { } package)
            {
                fields.Button("Package", "Open Package", () =>
                    Process.Start(new ProcessStartInfo(package) { UseShellExecute = true })?.Dispose());
                if (!_webTarget && project.Settings.PlayerKeyId != null)
                    fields.Button("Unlock Key", "Export Build Unlock…", () => ExportPlayerUnlock(project, package));
            }
        }
        else if (!_build.IsCancellationRequested)
            fields.Button("Cancel", "Cancel Build", () => _build.Cancel());
        foreach (string line in _buildLog.AsEnumerable().Reverse()) fields.Message(line);
        DrawFieldRows(fields, x, y, width, offset, "build");
    }

    private bool DrawBuildSelection(InspectorFields fields, EditorProject project)
    {
        fields.Message(_webTarget ? "Web C# subset, animation and Jolt physics." : "Only selected Scenes and Pages are included.");
        BuildSelection selection;
        try
        {
            if (_buildSelection == null && BuildSelection.IsConfigured(project))
                _buildSelection = BuildSelection.Load(project);
            selection = _buildSelection ?? BuildSelection.Default(project);
        }
        catch (Exception error) when (ProjectFiles.IsOperationError(error))
        {
            fields.Message(error.Message);
            fields.Button("Build", "Reset Selection", () => Save(BuildSelection.Default(project)));
            return false;
        }
        var assets = project.Assets.Items.Where(BuildSelection.CanInclude)
            .OrderBy(item => item.RelativePath, ProjectFiles.PathComparer).ToArray();
        if (_webTarget)
        {
            fields.Toggle("Encrypt Scene & Script Data", () => selection.EncryptWebData, value => Save(selection with { EncryptWebData = value }));
            fields.Message(selection.EncryptWebData
                ? "Use HTTPS or localhost. Browsers receive the decryption key."
                : "Scene and script data will be readable in HTML.", multiline: true);
            fields.Toggle("Limit to 5 MB", () => selection.LimitWebSize, value => Save(selection with { LimitWebSize = value }));
        }
        else if (project.ManagedPlayer == null && project.Assets.Find(selection.Startup)?.Kind == AssetKind.Scene)
        {
            fields.Choice("Scene Host", new[] { "Scene Viewer", "Project C++ Player" },
                () => selection.UseProjectPlayer ? "Project C++ Player" : "Scene Viewer",
                value => Save(selection with { UseProjectPlayer = value == "Project C++ Player" }));
            fields.Message(selection.UseProjectPlayer ? "Your host reads PlayerBuild.json." : "Viewer loads visuals only. No scripts or physics.");
        }
        var included = selection.Entries.ToHashSet();
        var selected = assets.Where(asset => included.Contains(asset.Id)).ToArray();
        if (selected.Length > 0)
            fields.Choice("Open First", selected.Select(BuildSelection.DisplayPath).ToArray(),
                () => selected.FirstOrDefault(a => a.Id == selection.Startup) is { } first
                    ? BuildSelection.DisplayPath(first) : "Choose a startup asset",
                path => Save(selection with { Startup = selected.Single(a => BuildSelection.DisplayPath(a) == path).Id }));
        foreach (var kind in new[] { AssetKind.Scene, AssetKind.Page })
        {
            fields.Header(kind == AssetKind.Scene ? "Scenes in Build" : "Pages in Build");
            foreach (var asset in assets.Where(a => a.Kind == kind))
                fields.CheckItem(BuildSelection.DisplayPath(asset), included.Contains(asset.Id),
                    () => Save(selection.Toggle(asset.Id, !included.Contains(asset.Id))));
        }
        foreach (var missing in included.Except(selected.Select(a => a.Id)))
            fields.Button("Missing", $"Remove {missing:N}", () => Save(selection.Toggle(missing, false)));
        if (selected.Length == 0) fields.Message("Include a saved Scene or Page.");
        return included.Count == selected.Length && selected.Any(asset => asset.Id == selection.Startup);

        void Save(BuildSelection value)
        {
            value.Save(project);
            _buildSelection = value;
        }
    }

}
