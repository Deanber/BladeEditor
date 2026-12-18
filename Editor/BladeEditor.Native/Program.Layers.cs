using BladeEditor.EditorUI;
using BladeEditor.Projects;

namespace BladeEditor;

internal sealed partial class Program
{
    private EditorLayerRegistry _editorLayers = new();
    private Stack? _layersRoot;
    private Toggle? _handlesLayer;
    private Label? _layerNameHint;
    private readonly List<(Button Heading, Stack Fields, TextField Name, Toggle Visible)> _runtimeLayerControls = [];

    private void LoadEditorLayers(string projectDirectory)
    {
        var layers = new EditorLayerRegistry(Path.Combine(projectDirectory, ".blade", "editor-layers.json"));
        _editorLayers.Dispose();
        _editorLayers = layers;
        ComponentGizmoDrawers.Register(layers);
        layers.Changed += (_, _) =>
        {
            if (!layers.IsVisible(EditorLayers.Handles)) CancelObjectGesture();
            _gizmoDirty = _dirty = _publish = true;
        };
        _sceneComponentIcons.Clear();
        _sceneComponentGizmos.Clear();
        _controlScroll.Remove("layers");
        _layersRoot = null;
        _runtimeLayerControls.Clear();
        _gizmoDirty = _dirty = _publish = true;
    }

    private void DrawLayers(DockRect content)
    {
        _layersRoot ??= CreateLayers();
        var workspace = _document.Workspace;
        var scene = _document.Editor;
        _handlesLayer!.Value = _editorLayers.IsVisible(EditorLayers.Handles);
        _layerNameHint!.Visible = workspace.Project == null;
        for (int index = 0; index < _runtimeLayerControls.Count; ++index)
        {
            var row = _runtimeLayerControls[index];
            string name = scene.GetLayerName(index);
            row.Heading.Disclosure = row.Fields.Visible;
            row.Name.Value = name;
            row.Name.ReadOnly = workspace.Project == null || workspace.IsPlaying;
            row.Visible.Value = scene.IsLayerVisible(index);
        }
        DrawEditorUI("layers", _layersRoot, content);
    }

    private Stack CreateLayers()
    {
        var root = new Stack { Padding = 8, Gap = 6 };
        var scene = _document.Editor;
        var workspace = _document.Workspace;
        root.Add(new Label("Editor Layers") { Style = LabelStyle.Heading });
        root.Add(new Label("Visibility of tools in the Scene view.") { Style = LabelStyle.Secondary });
        root.Add(VisibilityButtons(SetHandlesVisible));
        _handlesLayer = new Toggle("Transform Handles", SetHandlesVisible)
        {
            Tooltip = "Show transform handles in Scene"
        };
        root.Add(_handlesLayer);
        root.Add(new Stack { Height = 12 });
        root.Add(new Divider());
        root.Add(new Label("Runtime Layers") { Style = LabelStyle.Heading });
        root.Add(new Label("GameObject layer names and Scene visibility.") { Style = LabelStyle.Secondary });
        root.Add(VisibilityButtons(scene.SetAllLayersVisible));
        _layerNameHint = new Label("Open a project to save layer names.") { Style = LabelStyle.Secondary };
        root.Add(_layerNameHint);
        for (int index = 0; index < ProjectSettings.LayerCount; ++index)
        {
            int slot = index;
            var fields = new Stack { Padding = 6, Background = Theme.Input,
                Visible = slot < 8 || scene.GetLayerName(slot).Length != 0 };
            var heading = new Button($"Layer {slot}", () => fields.Visible = !fields.Visible);
            var name = new TextField("Name", value => workspace.SetLayerName(slot, value.Trim()))
            {
                Tooltip = "Reserved layer names are validated by project settings."
            };
            var visible = new Toggle("Visible in Scene", value => scene.SetLayerVisible(slot, value))
            {
                Tooltip = $"Show runtime layer {slot} in Scene"
            };
            fields.Add(name);
            fields.Add(visible);
            root.Add(heading);
            root.Add(fields);
            _runtimeLayerControls.Add((heading, fields, name, visible));
        }
        return root;

        static Stack VisibilityButtons(Action<bool> apply)
        {
            var row = new Stack(Direction.Horizontal) { Gap = 6 };
            row.Add(new Button("Show All", () => apply(true)) { Width = 76 });
            row.Add(new Button("Hide All", () => apply(false)) { Width = 76 });
            return row;
        }
    }

    private void SetHandlesVisible(bool visible)
    {
        _editorLayers.SetVisible(EditorLayers.Handles, visible);
    }
}
