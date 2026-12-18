using BladeEngine;

namespace BladeEditor;

/// <summary>Built-ins use the same public creation registration API as project extensions.</summary>
internal static class BuiltInObjectCreationMenus
{
    internal static IDisposable Register(IEditorMenuRegistry registry, EditorScene scene,
        Projects.ProjectWorkspace? workspace, Func<bool> canEdit, Action<Action>? dispatch = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(canEdit);
        var scope = registry.CreateScope();
        try
        {
            Add("Create Empty", () => scene.CreateObject());
            Add("Create Empty Child", () => { if (scene.Selection is { } parent) scene.CreateObject(parent); },
                () => scene.Selection is { IsDestroyed: false } selected && ReferenceEquals(selected.Scene, scene.Scene));
            foreach (string primitive in new[] { "Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad" })
                Add("3D Object/" + primitive, () => scene.CreatePrimitive(workspace!.GetPrimitiveMesh(primitive)),
                    () => workspace?.Project != null);
            Add("Camera", () => scene.CreateCamera());
            Add("3D Object/Text - TextMeshPro", () => scene.CreateWorldText());
            Add("Rendering/Sky Sphere", () => scene.CreateSkySphere());
            Add("Light/Directional Light", () => scene.CreateDirectionalLight());
            UiCreationMenus.Register(scope, () => Execute(() => scene.CreateCanvas()),
                element => Execute(() => scene.CreateUiElement(element)), () => Execute(() => scene.CreateEventSystem()),
                () => !scene.IsDisposed && canEdit());
            return scope;
        }
        catch { scope.Dispose(); throw; }

        void Execute(Action create)
        {
            if (scene.IsDisposed || !canEdit()) return;
            if (dispatch == null) create(); else dispatch(create);
        }
        void Add(string path, Action create, Func<bool>? available = null) =>
            GameObjectCreationMenu.Register(scope, path, () => Execute(create),
                canCreate: () => !scene.IsDisposed && canEdit() && (available?.Invoke() ?? true));
    }
}
