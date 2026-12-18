using BladeEditor.Extensibility;

namespace BladeEditor;

/// <summary>Shared creation commands for the GameObject menu and Hierarchy Create menus.</summary>
public static class GameObjectCreationMenu
{
    public const string RootPath = "GameObject";

    /// <summary>
    /// Register a path relative to GameObject, for example "3D Object/Cube".
    /// Dispose the returned lease to remove the command from every presentation.
    /// </summary>
    public static IDisposable Register(IEditorMenuRegistry registry, string path, Action create,
        int priority = 300, Func<bool>? canCreate = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return registry.Register(RootPath + "/" + path, create, priority, canCreate);
    }

    /// <summary>Register a creation command owned by the current Editor module's menu scope.</summary>
    public static IDisposable Register(IEditorHost host, string path, Action create,
        int priority = 300, Func<bool>? canCreate = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        return Register(host.Menus ?? throw new InvalidOperationException("This Editor host has no menu registry."),
            path, create, priority, canCreate);
    }
}
