using System.Runtime.CompilerServices;
using BladeEditor.Projects;
using BladeEditor.EditorUI;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private IDisposable? _builtInObjectCommands;
    private string _hierarchyFilter = "";
    private bool _hierarchyExpanded = true;
    private readonly ConditionalWeakTable<GameObject, object> _collapsedHierarchy = new();
    private const string HierarchyMenuRoot = "HierarchyContext";
    private bool CanEditHierarchy => _document.Workspace.Project != null &&
        !_document.Workspace.IsPlaying && !_document.Workspace.IsCompilingScripts;

    private void DrawHierarchy(DockRect content, float x, float y, float width, int offset)
    {
        const float rowHeight = 24;
        if (!_document.Workspace.IsPlaying)
        {
            var create = new DockRect(x, y, Math.Min(84, width * 0.45f), 26);
            Button(create.X, create.Y, create.W, "Create", () => ShowHierarchyMenu(create, _document.Selection, includeObjectActions: false));
            if (create.W >= 55) DrawDisclosureTriangle(new(create.Right - 20, y, 18, 26), down: true, Ink);
            float filterX = x + Math.Min(90, width * 0.5f);
            Button(filterX, y, width - (filterX - x), _hierarchyFilter.Length == 0 ? "Search…" : _hierarchyFilter, () =>
                EditText("Search hierarchy", _hierarchyFilter, value =>
                {
                    _hierarchyFilter = value;
                    _hierarchyExpanded = true;
                    _panelScroll.Remove("hierarchy");
                }));
            y += 28;
        }
        _hierarchyContent = content with { Y = y, H = Math.Max(0, content.Bottom - y) };

        if (ClipRow(x, y, ref width, rowHeight))
        {
            DrawDisclosureTriangle(new(x, y, 17, rowHeight), _hierarchyExpanded, Ink);
            bool stage = _document.Workspace.EditingPrefab;
            Text(x + 21, y, width - 21, rowHeight, stage ? "Prefab   " + _document.Scene.Name : _document.Scene.Name,
                stage ? PrefabBlue : Ink, Theme.Font);
            _hit.Add((x, y, width, rowHeight, () =>
            {
                _hierarchyExpanded = !_hierarchyExpanded;
                _panelScroll.Remove("hierarchy");
            }));
        }
        if (!_hierarchyExpanded) return;
        y += rowHeight;
        int rows = Math.Max(0, (int)((content.Bottom - y) / rowHeight));
        foreach (var (item, depth) in Hierarchy(_document.Scene.RootObjects, 0)
            .Where(entry => entry.Item.Name.Contains(_hierarchyFilter, StringComparison.OrdinalIgnoreCase)).Skip(offset).Take(rows))
        {
            float indent = Math.Min(20 + 14 * depth, Math.Max(0, width - 72));
            uint background = item == _document.Selection ? Accent : Panel;
            float rowWidth = width;
            if (!ClipRow(x, y, ref rowWidth, rowHeight)) break;
            Fill(x, y, rowWidth, rowHeight, background);
            uint color = item.ActiveSelf ? Ink : Secondary;
            var root = SceneTransfer.PrefabRoot(item);
            Guid prefab = root == null ? Guid.Empty : SceneTransfer.PrefabAsset(root);
            bool missing = root != null && !_document.Workspace.IsPrefab(prefab);
            if ((root != null && SceneTransfer.PrefabLocalId(item) != Guid.Empty) || item == _document.Editor.PrefabStageRoot)
                color = missing ? Theme.Error : item == _document.Selection ? 0xffc3e5ff : item.ActiveSelf ? PrefabBlue : 0xff6086ac;
            DockRect foldout = default;
            if (item.Children.Any(VisibleInHierarchy))
            {
                var glyph = new DockRect(x + indent - 3, y, 17, rowHeight);
                DrawDisclosureTriangle(glyph, HierarchyExpanded(item), color);
                if (_hierarchyFilter.Length == 0)
                {
                    foldout = glyph;
                    _hit.Add((glyph.X, glyph.Y, glyph.W, glyph.H, () =>
                    {
                        if (!_collapsedHierarchy.Remove(item)) _collapsedHierarchy.Add(item, new object());
                    }));
                }
            }
            float end = rowWidth;
            if (item == root && !missing && CanEditHierarchy)
            {
                end -= 24;
                var open = new DockRect(x + end, y, 24, rowHeight);
                DrawDisclosureTriangle(open, down: false, color);
                _buttonCursorBounds.Add(open);
                _hit.Add((open.X, open.Y, open.W, open.H, () => OpenPrefab(prefab, item)));
            }
            Text(x + indent + 17, y, end - indent - 20, rowHeight, item.Name, color, Theme.Font);
            _hierarchyRows.Add((new DockRect(x, y, rowWidth, rowHeight), item, foldout));
            y += rowHeight;
        }
    }

    private static bool VisibleInHierarchy(GameObject owner) => !owner.hideFlags.HasFlag(HideFlags.HideInHierarchy);
    private bool HierarchyExpanded(GameObject owner) => _hierarchyFilter.Length != 0 || !_collapsedHierarchy.TryGetValue(owner, out _);

    private IEnumerable<(GameObject Item, int Depth)> Hierarchy(IEnumerable<GameObject> roots, int depth)
    {
        foreach (var root in roots.Where(VisibleInHierarchy))
        {
            yield return (root, depth);
            if (HierarchyExpanded(root))
                foreach (var child in Hierarchy(root.Children, depth + 1)) yield return child;
        }
    }

    private bool HandleHierarchyInput(EditorWindow.Input input)
    {
        if (input.Kind is EditorWindow.InputKind.PointerCancel or EditorWindow.InputKind.FocusLost)
        {
            _hierarchyDrag = null;
            return false;
        }
        if (_edit != null || _bounds.Scale <= 0)
            return false;
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        if (input.Kind is not (EditorWindow.InputKind.PointerDown or EditorWindow.InputKind.PointerUp)) return false;
        var target = _hierarchyRows.Find(item => item.Bounds.Contains(x, y));
        bool hierarchyOnTop = _hierarchyContent.Contains(x, y) && IsPanelAt("hierarchy", x, y);
        if (input.Button == 1 && hierarchyOnTop && !_menuPopups.Any(popup => popup.Bounds.Contains(x, y)))
        {
            _document.Editor.Select(target.Owner);
            if (input.Kind == EditorWindow.InputKind.PointerUp)
                ShowHierarchyMenu(new(x, y, 0, 0), target.Owner, includeObjectActions: true);
            return true;
        }
        if (MenuOpen || input.Button != 0) return false;
        if (input.Kind == EditorWindow.InputKind.PointerDown)
        {
            bool open = target.Owner != null && x >= target.Bounds.Right - 24 && CanEditHierarchy &&
                _document.Workspace.IsPrefab(SceneTransfer.PrefabAsset(target.Owner));
            _hierarchyDrag = hierarchyOnTop && target.Owner != null && !open && !target.Foldout.Contains(x, y) ? (target.Owner, x, y) : null;
            return _hierarchyDrag.HasValue;
        }
        if (_hierarchyDrag is not { } drag) return false;
        _hierarchyDrag = null;
        if (!hierarchyOnTop || !_hierarchyContent.Contains(x, y)) return true;
        var editor = _document.Editor;
        if (Math.Abs(x - drag.X) < 5 && Math.Abs(y - drag.Y) < 5)
            editor.Select(drag.Owner);
        else if (!_document.Workspace.IsPlaying)
        {
            var position = target.Owner == null ? HierarchyDropPosition.Into :
                y < target.Bounds.Y + 6 ? HierarchyDropPosition.Before :
                y >= target.Bounds.Bottom - 6 ? HierarchyDropPosition.After : HierarchyDropPosition.Into;
            if (editor.CanMoveObject(drag.Owner, target.Owner, position))
            {
                using var scope = _document.EnterScope();
                editor.MoveObject(drag.Owner, target.Owner, position);
                editor.Select(drag.Owner);
            }
        }
        return true;
    }

    private void ShowHierarchyMenu(DockRect anchor, GameObject? target, bool includeObjectActions)
    {
        var editor = _document.Editor;
        var menu = new EditorMenuRegistry();
        string prefix = GameObjectCreationMenu.RootPath + "/";
        foreach (var entry in _editorMenus.Entries.Where(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal)))
            menu.Register(HierarchyMenuRoot + "/" + entry.Path[prefix.Length..], () => entry.TryExecute(), entry.Priority,
                canExecute: () => CanEditHierarchy && entry.CanExecute, isChecked: entry.IsCheckable ? () => entry.IsChecked : null);

        if (includeObjectActions)
        {
            if (target != null && SceneTransfer.PrefabRoot(target) is { } root)
            {
                Guid id = SceneTransfer.PrefabAsset(root);
                AddAction("Prefab/Open", () => OpenPrefab(id, target), () => CanChangeTarget() && _document.Workspace.IsPrefab(id));
                AddAction("Prefab/Select Asset", () => SelectPrefabAsset(id), () => _document.Workspace.IsPrefab(id));
                AddAction("Prefab/Unpack", () => _document.Workspace.UnpackPrefab(root), CanChangeTarget);
            }
            AddAction("Move to Scene Root", () => editor.MoveObject(target!, null, HierarchyDropPosition.Into),
                () => CanChangeTarget() && target!.Parent != null && editor.CanMoveObject(target, null, HierarchyDropPosition.Into));
            AddAction("Delete", () => editor.Delete(target!), () => CanChangeTarget() && target != editor.PrefabStageRoot);
        }
        OpenContextMenu(HierarchyMenuRoot, anchor, menu);

        bool CanChangeTarget() => CanEditHierarchy && target is { IsDestroyed: false } && target.Scene == editor.Scene;
        void AddAction(string title, Action action, Func<bool> canExecute)
        {
            string path = HierarchyMenuRoot + "/" + title;
            if (menu.Entries.Any(entry => entry.Path == path || entry.Path.StartsWith(path + "/", StringComparison.Ordinal)))
                path += " Object";
            menu.Register(path, action, int.MaxValue, canExecute);
        }
    }

    private void DrawObjectCreation(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        string prefix = GameObjectCreationMenu.RootPath + "/";
        foreach (var entry in _editorMenus.Entries.Where(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal) && entry.CanExecute))
        {
            string name = entry.Path[prefix.Length..];
            fields.Button(name, name, () => entry.TryExecute());
        }
        DrawFieldRows(fields, x, y, width, offset);
    }

    private void DrawAssetCreation(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        var workspace = _document.Workspace;
        if (workspace.Project is not { } project || _packages || workspace.IsPlaying)
        {
            fields.Message("Choose a writable project folder in Edit mode.");
            DrawFieldRows(fields, x, y, width, offset);
            return;
        }

        fields.ReadOnlyText("Folder", Path.GetRelativePath(project.RootDirectory, project.Assets.FolderPath(_assetFolder)));
        string prefix = AssetCreationMenu.RootPath + "/";
        foreach (var entry in _editorMenus.Entries.Where(entry => entry.Path.StartsWith(prefix, StringComparison.Ordinal) && entry.CanExecute))
        {
            string label = entry.Path[prefix.Length..];
            fields.Button(label, label, () => entry.TryExecute());
        }
        DrawFieldRows(fields, x, y, width, offset);
    }

    private void RegisterAssetCreationMenus(EditorMenuScope menus, Func<bool> canEdit)
    {
        var workspace = _document.Workspace;
        Add("Folder…", "New Folder", (catalog, folder, name) => catalog.CreateFolder(folder, name));
        Add("Rendering/Material…", "New Material", (catalog, folder, name) => catalog.CreateMaterial(folder, name));
        Add("Page…", "New Page", (catalog, folder, name) => catalog.CreatePage(folder, name));
        Add("C#/Assembly Definition…", "Game.Scripts", (catalog, folder, name) => catalog.CreateAssemblyDefinition(folder, name));
        Add("Scene…", "New Scene", (catalog, folder, name) =>
        {
            ProjectFiles.ValidateName(name);
            using var world = new World();
            var scene = EditorScene.CreateDefaultScene(name, workspace.Project!.Settings.NewScenePrecision);
            world.AddScene(scene);
            return catalog.SaveScene(Path.Combine(catalog.FolderPath(folder), name + AssetCatalog.SceneExtension), scene, overwrite: false);
        });
        foreach (var (label, starter, template) in new[]
        {
            ("Component", "MyComponent", "Component.cs.txt"), ("Behaviour", "MyBehaviour", "Behaviour.cs.txt"),
            ("Camera", "MyCamera", "Camera.cs.txt")
        }) Add($"C#/{label}…", starter, (catalog, folder, name) => catalog.CreateBehaviour(folder, name, AssetTemplates.Require(template)));

        foreach (var (label, template) in new[]
        {
            ("PBR (Default Lit)", "StandardPBR.shader"), ("Unlit", "UnlitTint.shader"),
            ("Sky", "ProceduralSky.shader")
        }) Add($"Rendering/Shader/{label}…", "New " + label + " Shader", (catalog, folder, name) =>
        {
            string relative = $"Packages/dev.blade.core/Shaders/{template}";
            var shader = workspace.Packages.Items.FirstOrDefault(item => ProjectFiles.PathComparer.Equals(item.RelativePath, relative))
                ?? throw new FileNotFoundException($"Shader template '{relative}' could not be found.");
            return catalog.CreateShader(folder, name, workspace.Packages.LoadShader(shader.Id));
        });
        Add("Rendering/Shader/Compute Shader…", "New Compute Shader", (catalog, folder, name) =>
        {
            ProjectFiles.ValidateName(name);
            return catalog.WriteComputeShader(Path.Combine(catalog.FolderPath(folder), name + ".compute"));
        });
        void Add(string path, string defaultName, Func<AssetCatalog, Guid, string, Guid> create)
        {
            string label = path[(path.LastIndexOf('/') + 1)..].TrimEnd('…');
            AssetCreationMenu.Register(menus, path, () =>
            {
                if (workspace.Project?.Assets is not { } catalog) return;
                Guid folder = !_packages && catalog.Find(_assetFolder) is { IsFolder: true } ? _assetFolder : Guid.Empty;
                EditText(label + " name", defaultName, value =>
                {
                    if (!canEdit() || !ReferenceEquals(workspace.Project?.Assets, catalog)) return;
                    Guid id = create(catalog, folder, value);
                    workspace.RefreshAssets();
                    if (_packages) SetAssetRoot(false);
                    workspace.Select(id);
                    OpenDockPanel("project");
                    OpenDockPanel("inspector");
                });
            }, canCreate: canEdit);
        }
    }
}
