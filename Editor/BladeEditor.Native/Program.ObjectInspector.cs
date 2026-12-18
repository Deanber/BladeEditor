using System.Runtime.CompilerServices;
using BladeEditor.Extensibility;
using BladeEditor.Panels;
using BladeEditor.Projects;
using BladeEngine;
using BladeEngine.Physics;
using BladeEngine.UI;

namespace BladeEditor;

internal sealed partial class Program
{
    private sealed record ComponentInspector(string Title, Action<Component, InspectorFields> Draw, IEditorHost? Host = null);
    private sealed class ComponentFoldout { internal bool Expanded = true; }
    private sealed record ObjectInspectorView(GameObject Owner, Component[] Components, InspectorFields Fields);
    private sealed record BodyChoice(RigidBody? Body, string Label) { public override string ToString() => Label; }
    private sealed record LayerChoice(int Slot, string Name) { public override string ToString() => Name; }
    private readonly Dictionary<Type, ComponentInspector> _componentInspectors = [];
    private const string InspectorAddComponentMenu = "InspectorAddComponent";
    private static readonly Dictionary<Type, (string Title, Action<Program, Component, InspectorFields> Draw)> BuiltInInspectors = new()
    {
        [typeof(Transform)] = BuiltIn<Transform>("Transform", (_, value, fields) => TransformInspector.Draw(value, fields)),
        [typeof(Camera)] = BuiltIn<Camera>("Camera", (program, value, fields) => CameraInspector.Draw(value, fields, () => program._document.Editor.LayerNames)),
        [typeof(AppCamera)] = BuiltIn<AppCamera>("App Camera", (program, value, fields) => CameraInspector.DrawApp(value, fields, () => program._document.Editor.LayerNames)),
        [typeof(SkySphere)] = BuiltIn<SkySphere>("Sky Sphere", (_, value, fields) => RenderEnvironmentInspector.Draw(value, fields)),
        [typeof(RenderEnvironment)] = BuiltIn<RenderEnvironment>("Render Environment", (_, value, fields) => RenderEnvironmentInspector.Draw(value, fields)),
        [typeof(DirectionalLight)] = BuiltIn<DirectionalLight>("Directional Light", (_, value, fields) => DirectionalLightInspector.Draw(value, fields)),
        [typeof(MeshFilter)] = BuiltIn<MeshFilter>("Mesh Filter", (program, value, fields) => program.DrawMeshFilterInspector(value, fields)),
        [typeof(MeshRenderer)] = BuiltIn<MeshRenderer>("Mesh Renderer", (program, value, fields) => program.DrawMeshRendererInspector(value, fields))
    };

    private static (string Title, Action<Program, Component, InspectorFields> Draw) BuiltIn<T>(string title,
        Action<Program, T, InspectorFields> draw) where T : Component =>
        (title, (program, component, fields) => draw(program, (T)component, fields));

    private readonly ConditionalWeakTable<Component, ComponentFoldout> _componentFoldouts = new();
    private ObjectInspectorView? _objectInspectorView;

    private void InvalidateObjectInspector()
    {
        _objectInspectorView = null;
        _dirty = true;
    }

    private void DrawObjectInspector(GameObject owner, float x, float y, float width, int offset)
    {
        using var scope = _document.EnterScope();
        using var registrations = _document.Editor.PlayComponentScope?.Invoke();
        if (_document.Workspace.IsPlaying)
        {
            var fields = new InspectorFields(this);
            fields.Header(owner.Name);
            fields.ReadOnlyText("Active", owner.ActiveSelf ? "Yes" : "No");
            foreach (var component in owner.Components) fields.Header(InspectorTitle(component));
            DrawFieldRows(fields, x, y, width, offset, scrollPanel: "inspector");
            return;
        }
        y = DrawPrefabInspector(owner, x, y, width);
        _inspectorScriptDrop = (_panelClip ?? default, owner);
        if (_objectInspectorView is not { } view || view.Owner != owner || !view.Components.SequenceEqual(owner.Components))
            _objectInspectorView = view = new(owner, owner.Components.ToArray(), BuildObjectInspector(owner));
        view.Fields.Refresh();
        DrawFieldRows(view.Fields, x, y, width, offset, scrollPanel: "inspector");
    }

    private InspectorFields BuildObjectInspector(GameObject owner)
    {
        var editor = _document.Editor;
        var workspace = _document.Workspace;
        var fields = new InspectorFields(this, () => editor.CommitViewportEdit(owner));
        fields.ObjectIdentity(() => owner.Name, value => editor.Rename(owner, value), () => owner.ActiveSelf, owner.SetActive);
        if (workspace.Project?.Settings is { } settings)
        {
            fields.Choice("Tag", settings.TagNames, () => owner.Tag, value => owner.Tag = value);
            var layers = editor.LayerNames.Select((name, slot) => new LayerChoice(slot, name)).Where(layer => layer.Name.Length != 0).ToArray();
            fields.Choice("Layer", layers, () => layers.FirstOrDefault(layer => layer.Slot == owner.Layer),
                layer => { if (layer != null) editor.SetObjectLayer(owner, layer.Slot); });
        }

        foreach (var component in owner.Components.OrderBy(item => item == owner.Transform ? 0 : 1))
        {
            var state = _componentFoldouts.GetOrCreateValue(component);
            var section = fields.ComponentGroup(InspectorTitle(component), state.Expanded,
                anchor => ShowInspectorComponentMenu(owner, component, anchor), writeExpanded: expanded => state.Expanded = expanded);
            try { DrawRegisteredComponent(owner, component, section); }
            catch (Exception error) { section.Clear(); section.Message(error.Message); }
        }
        fields.Button("Components", "Add Component…", () => ShowAddComponentMenu(owner));
        return fields;
    }

    private string InspectorTitle(Component component)
    {
        var type = component.GetType();
        if (_componentInspectors.TryGetValue(type, out var extension)) return extension.Title;
        if (BuiltInInspectors.TryGetValue(type, out var builtIn)) return builtIn.Title;
        return SceneComponentRegistry.Find(type)?.DisplayName ?? type.Name;
    }

    private void DrawRegisteredComponent(GameObject owner, Component component, InspectorFields fields)
    {
        var type = component.GetType();
        if (_componentInspectors.TryGetValue(type, out var extension))
        {
            using var context = EditorContext.Use(extension.Host!);
            extension.Draw(component, fields);
            return;
        }
        var registration = SceneComponentRegistry.Find(type);
        for (Type? current = type; current != null; current = current.BaseType)
        {
            if (!BuiltInInspectors.TryGetValue(current, out var editor)) continue;
            editor.Draw(this, component, fields);
            if (registration != null && type != current)
                SerializedInspectorFields.Draw(fields, component,
                    registration.Fields.Where(field => field.DeclaringType?.IsSubclassOf(current) == true).ToArray());
            return;
        }

        if (component is ModelNodeBinding binding)
        {
            fields.ReadOnlyText("Local ID", () => binding.LocalId.ToString());
            return;
        }
        fields.Toggle("Enabled", () => component.enabled, value => component.enabled = value);
        if (component is ModelAnimation animation)
        {
            var none = new ModelClipChoice(0, "None");
            var clips = animation.GetClipChoices();
            fields.Choice("Clip", new[] { none }.Concat(clips).ToArray(),
                () => clips.FirstOrDefault(clip => clip.LocalId == animation.ClipLocalId) ?? none, clip => animation.ClipLocalId = clip.LocalId);
            fields.Toggle("Loop", () => animation.Loop, value => animation.Loop = value);
            return;
        }
        if (registration == null)
        {
            fields.Message("This component has no registered properties.");
            return;
        }
        string? imageField = component switch
        {
            Image image => DrawInspectorImage(fields, nameof(Image.Sprite), () => image.Sprite, value => image.Sprite = value),
            RawImage image => DrawInspectorImage(fields, nameof(RawImage.Texture), () => image.Texture, value => image.Texture = value),
            _ => null
        };
        SerializedInspectorFields.Draw(fields, component, imageField == null ? registration.Fields :
            registration.Fields.Where(field => field.Id != imageField).ToArray());
        if (component is PhysicsJoint joint)
        {
            var world = new BodyChoice(null, "World");
            var bodies = _document.Scene.Objects.Where(candidate => candidate != owner)
                .Select(candidate => candidate.GetComponent<RigidBody>()).OfType<RigidBody>()
                .Select(body => new BodyChoice(body, body.gameObject.Name)).ToArray();
            fields.Choice("Connected Body", new[] { world }.Concat(bodies).ToArray(),
                () => bodies.FirstOrDefault(option => option.Body == joint.ConnectedBody) ?? world,
                option => joint.ConnectedBody = option.Body);
        }
        else if (component is TerrainRenderer terrain)
        {
            fields.ReadOnlyText("Grid", () => terrain.Asset is { } asset
                ? $"{asset.SamplesX:N0} × {asset.SamplesZ:N0} samples · {asset.Settings.TilesX} × {asset.Settings.TilesZ} tiles"
                : terrain.SourceError ?? "Select a terrain asset.");
            fields.ReadOnlyText("Spacing", () => terrain.Asset is { } asset ? $"{asset.Settings.SampleSpacing:G}" : "—");
            fields.ReadOnlyText("Elevation", () => terrain.Asset is { } asset ? $"{asset.Settings.MinHeight:G} to {asset.Settings.MaxHeight:G}" : "—");
        }
        else if (component is TerrainCollider terrainCollider)
            fields.ReadOnlyText("Resident Tiles", () => terrainCollider.ResidentTileCount.ToString());
    }

    private void DrawMeshFilterInspector(MeshFilter filter, InspectorFields fields)
    {
        var workspace = _document.Workspace;
        var models = AssetChoices(workspace.MeshModels);
        fields.ResourceChoice("Shared Mesh", models,
            () => filter.SharedMesh is { } mesh ? new(mesh.AssetId, mesh.Name) : models[0], option =>
            {
                if (option.Id == Guid.Empty) { filter.SharedMesh = null; return; }
                var meshes = workspace.GetModelMeshes(option.Id);
                if (meshes.Count == 1) filter.SharedMesh = meshes[0].Mesh;
                else if (meshes.Count > 1 && _cursorPoint is { } cursor)
                    OpenInspectorOptions(new(cursor.X, cursor.Y, 0, 0), meshes.Select(mesh => new InspectorFields.Option(mesh.Name, () =>
                    {
                        filter.SharedMesh = mesh.Mesh;
                        _document.Editor.CommitViewportEdit(filter.gameObject);
                    })).ToArray(), null);
            });
        var details = fields.Subsection(() => filter.SharedMesh != null);
        details.ReadOnlyText("Vertices", () => filter.SharedMesh?.VertexCount.ToString("N0") ?? "");
        details.ReadOnlyText("Indices", () => filter.SharedMesh?.IndexCount.ToString("N0") ?? "");
        details.ReadOnlyText("Mesh Local ID", () => filter.SharedMesh?.AssetLocalId.ToString() ?? "");
        if (workspace.Project != null)
            fields.Subsection(() => MeshSculptSceneTool.CanCreateCopy(filter))
                .Button("Sculpt", "Create Sculpt Copy", () =>
                {
                    MeshSculptSceneTool.CreateCopy(workspace, filter);
                    _document.Editor.CommitViewportEdit(filter.gameObject);
                });
    }

    private void DrawMeshRendererInspector(MeshRenderer renderer, InspectorFields fields)
    {
        var workspace = _document.Workspace;
        fields.Toggle("Enabled", () => renderer.enabled, value => renderer.enabled = value);
        fields.Toggle("Visible", () => renderer.Enabled, value => renderer.Enabled = value);
        var filters = renderer.gameObject.GetComponents<MeshFilter>();
        if (filters.Length > 1)
        {
            string[] choices = ["Automatic", .. Enumerable.Range(1, filters.Length).Select(index => $"Mesh Filter {index}")];
            fields.Choice("Geometry Source", choices, () => choices[Array.IndexOf(filters, renderer.Filter) + 1], value =>
            {
                int index = Array.IndexOf(choices, value) - 1;
                renderer.Filter = index >= 0 ? filters[index] : null;
            });
        }
        var materials = AssetChoices(asset => asset.Kind == AssetKind.Material);
        fields.ResourceChoice("Material", materials, () => renderer.Material is { } material && material.AssetId == Guid.Empty
            ? new AssetChoice(Guid.Empty, material.Name + " (Scene Material)") : ChoiceFor(materials, renderer.Material?.AssetId ?? Guid.Empty),
            value => renderer.Material = value.Id == Guid.Empty ? null : workspace.TryLoadMaterial(value.Id));
        fields.Subsection(() => renderer.Material is { AssetId: var id } && id != Guid.Empty)
            .Button("Material", "Open Material Asset", () =>
            {
                if (renderer.Material is not { AssetId: var id } || id == Guid.Empty) return;
                workspace.SelectResource(id, workspace.Project?.Assets.Find(id) == null);
                OpenDockPanel("inspector");
            });
    }

    private string DrawInspectorImage(InspectorFields fields, string label, Func<UiSprite?> read, Action<UiSprite?> write)
    {
        var workspace = _document.Workspace;
        var images = AssetChoices(asset => asset.Kind == AssetKind.Image && !ProjectAssetRules.IsEditorOnly(asset.RelativePath));
        fields.ResourceChoice(label, images, () => read() is { AssetId: var id } sprite
            ? id == Guid.Empty ? new(Guid.Empty, "Embedded Image") : ChoiceFor(images, id)
            : images[0], value =>
        {
            if (value.Id == Guid.Empty) write(null);
            else if ((workspace.Project?.Assets.Find(value.Id) ?? workspace.Packages.Find(value.Id)) is { } asset)
                write(AssetImages.LoadUiSprite(asset) ?? throw new InvalidOperationException("Could not decode this image."));
        });
        fields.Subsection(() => read() != null).ReadOnlyText("Image Size", () => read() is { } sprite
            ? $"{sprite.Width} × {sprite.Height}" : "");
        return label;
    }

    private void ShowInspectorComponentMenu(GameObject owner, Component component, DockRect anchor)
    {
        const string root = "InspectorComponent";
        var menu = new EditorMenuRegistry();
        menu.Register(root + "/Remove Component", () =>
        {
            if (owner.Components.Contains(component)) _document.Editor.RemoveComponent(owner, component);
        }, canExecute: () => owner.Components.Contains(component) && (component is not Transform || owner.CanRemoveTransform));
        OpenContextMenu(root, anchor, menu);
    }

    private void ShowAddComponentMenu(GameObject owner)
    {
        var menu = new EditorMenuRegistry();
        var entries = SceneComponentRegistry.ComponentMenuEntries;
        foreach (var group in entries.GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase))
        {
            bool duplicate = group.Skip(1).Any();
            foreach (var item in group)
            {
                var entry = item;
                string path = duplicate ? $"{entry.Path} ({entry.ComponentType.FullName})" : entry.Path;
                menu.Register($"{InspectorAddComponentMenu}/{path.Replace('\\', '∖')}", () =>
                {
                    if (entry.Registration is { } registration) _document.Editor.AddComponent(owner, registration);
                    else _document.Editor.AddMenuComponent(owner, entry.ComponentType);
                    InvalidateObjectInspector();
                }, priority: entry.Order,
                canExecute: () => _document.Selection == owner && !owner.Components.Any(component => component.GetType() == entry.ComponentType) &&
                    (entry.Registration?.Id.StartsWith("script:", StringComparison.Ordinal) != true || _compileTask is not { IsCompleted: false }));
            }
        }
        var cursor = _cursorPoint ?? (0, 0);
        if (menu.Entries.Count == 0)
            menu.Register(InspectorAddComponentMenu + "/No components registered", () => { }, canExecute: () => false);
        OpenContextMenu(InspectorAddComponentMenu, new(cursor.X, cursor.Y + 6, 0, 0), menu);
    }
}
