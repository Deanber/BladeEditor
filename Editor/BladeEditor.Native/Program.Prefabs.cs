using BladeEditor.EditorUI;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private const uint PrefabBlue = 0xff72baff;
    private string _mainHierarchyFilter = "";
    private int _mainHierarchyScroll;
    private GameObject? _checkedPrefab;
    private bool _hasPrefabOverrides;

    private void SelectPrefabAsset(Guid id)
    {
        var workspace = _document.Workspace;
        if (workspace.Project?.Assets.Find(id) is not { Kind: AssetKind.Prefab } prefab) return;
        NavigateProjectFolder(prefab.ParentId, false);
        workspace.Select(id);
        _projectScrollIntoView = id;
        OpenDockPanel("inspector");
        OpenDockPanel("project");
    }

    private void OpenPrefab(Guid id, GameObject? member = null)
    {
        if (!CanEditHierarchy) return;
        var workspace = _document.Workspace;
        if (workspace.EditingPrefab && workspace.ActivePrefab?.Id != id) LeavePrefab();
        if (!workspace.EditingPrefab)
        {
            CancelObjectGesture();
            CancelSculptStroke();
            _mainHierarchyFilter = _hierarchyFilter;
            _mainHierarchyScroll = _panelScroll.GetValueOrDefault("hierarchy");
            workspace.OpenPrefab(id, member);
        }
        else _document.Selection = _document.Editor.PrefabStageRoot;
        _hierarchyFilter = "";
        _hierarchyExpanded = true;
        _panelScroll.Remove("hierarchy");
        OpenDockPanel("hierarchy");
        OpenDockPanel("inspector");
        OpenDockPanel("scene");
        FrameSceneSelection();
        SceneChanged();
    }

    private void LeavePrefab(bool discard = false)
    {
        if (!_document.Workspace.EditingPrefab) return;
        if (discard && _document.Workspace.HasUnsavedChanges &&
            !WindowsDialogs.Confirm(_window.Handle, "Discard unsaved changes to this prefab?")) return;
        CancelObjectGesture();
        CancelSculptStroke();
        _document.Workspace.ClosePrefab(discard);
        _hierarchyFilter = _mainHierarchyFilter;
        _panelScroll["hierarchy"] = _mainHierarchyScroll;
        SceneChanged();
    }

    private void ExitPrefabShortcut()
    {
        try { LeavePrefab(); }
        catch (Exception error) { Log(error.Message); }
    }

    private float DrawPrefabBar(float x, float y, float width)
    {
        var workspace = _document.Workspace;
        if (!workspace.EditingPrefab) return y;
        Fill(x, y, width, 30, Theme.Menu);
        Fill(x, y + 28, width, 2, PrefabBlue);
        float back = Math.Min(width * .35f, Math.Min(180, 36 + _window.MeasureTextWidth(workspace.MainSceneName, Theme.Font)));
        BackButton(x, y, back, workspace.MainSceneName, () => LeavePrefab());
        float right = x + width;
        if (workspace.HasUnsavedChanges && width >= 224)
        {
            right -= 70;
            Button(right, y, 70, "Discard", () => LeavePrefab(discard: true));
            right -= 55;
            Button(right, y, 52, "Save", () => SaveScene(false), selected: true);
        }
        string label = workspace.ActivePrefab?.Name ?? "Missing Prefab";
        DrawChevron(new(x + back + 3, y, 16, 26), down: false, PrefabBlue);
        Text(x + back + 22, y, right - x - back - 26, 26,
            label + (workspace.HasUnsavedChanges ? " *" : ""), PrefabBlue, Theme.Font);
        return y + 32;
    }

    private float DrawPrefabInspector(GameObject owner, float x, float y, float width)
    {
        var workspace = _document.Workspace;
        if (SceneTransfer.PrefabRoot(owner) is not { } root) return y;
        Guid id = SceneTransfer.PrefabAsset(root);
        var asset = workspace.Project?.Assets.Find(id);
        bool missing = asset?.Kind != AssetKind.Prefab;
        if (_checkedPrefab != root)
        {
            _hasPrefabOverrides = SceneTransfer.HasPrefabOverrides(root);
            _checkedPrefab = root;
        }
        uint color = missing ? Theme.Error : PrefabBlue;
        if (ClipRow(x, y, ref width, 24))
        {
            Fill(x, y + 3, 3, 18, color);
            Text(x + 9, y, width - 10, 24, missing ? "Missing Prefab" :
                "Prefab   " + asset!.Name + (_hasPrefabOverrides ? " *" : ""), color, Theme.Font);
        }
        y += 25;
        if (missing)
            Button(x, y, width, "Unpack Prefab", () => workspace.UnpackPrefab(root));
        else
        {
            float unit = (width - 6) / 3.55f;
            Button(x, y, unit, "Open", () => OpenPrefab(id, owner));
            Button(x + unit + 3, y, unit, "Select", () => SelectPrefabAsset(id));
            float left = x + 2 * unit + 6;
            var anchor = new DockRect(left, y, x + width - left, 26);
            Button(left, y, anchor.W, "Overrides", () => OpenViewportMenu(anchor, menu =>
            {
                menu.Register(ViewportMenuPath + "/Apply All", () =>
                {
                    if (WindowsDialogs.Confirm(_window.Handle, $"Apply all overrides to '{asset!.Name}' and update its instances?"))
                        workspace.ApplyPrefabOverrides(root);
                }, canExecute: () => CanEditHierarchy && _hasPrefabOverrides);
                menu.Register(ViewportMenuPath + "/Revert All", () => workspace.RevertPrefabOverrides(root),
                    canExecute: () => CanEditHierarchy && _hasPrefabOverrides);
                menu.Register(ViewportMenuPath + "/Unpack Prefab", () => workspace.UnpackPrefab(root),
                    canExecute: () => CanEditHierarchy);
            }), _hasPrefabOverrides);
            if (anchor.W >= 90) DrawDisclosureTriangle(new(anchor.Right - 20, y, 16, 26), down: true, Ink);
        }
        return y + 30;
    }
}
