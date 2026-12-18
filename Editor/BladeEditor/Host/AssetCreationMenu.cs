using BladeEditor.Extensibility;

namespace BladeEditor;

/// <summary>Registers commands shared by the Assets menu and the Project panel.</summary>
public static class AssetCreationMenu
{
    public const string RootPath = "Assets/Create";

    /// <summary>Registers a command relative to Assets/Create, for example Rendering/Material.</summary>
    public static IDisposable Register(IEditorMenuRegistry registry, string path, Action create,
        int priority = 400, Func<bool>? canCreate = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return registry.Register(RootPath + "/" + path.TrimStart('/'), create, priority, canCreate);
    }

    /// <summary>Registers an asset creation command owned by the current Editor module's menu scope.</summary>
    public static IDisposable Register(IEditorHost host, string path, Action create,
        int priority = 400, Func<bool>? canCreate = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        return Register(host.Menus ?? throw new InvalidOperationException("This Editor host has no menu registry."),
            path, create, priority, canCreate);
    }
}
