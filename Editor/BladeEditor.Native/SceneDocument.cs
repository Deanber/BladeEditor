using BladeEditor.Extensibility;
using BladeEditor.Projects;
using BladeEditor.TwoD;
using BladeEngine;

namespace BladeEditor;

internal sealed class SceneDocument : IDisposable
{
    private readonly AssetImporterRegistry _importers = new();
    private readonly IDisposable _textureImporter;
    private readonly IDisposable _textureInspector;
    internal EditorScene Editor { get; } = new();
    internal ProjectWorkspace Workspace { get; }

    internal Scene Scene => Editor.Scene;
    internal Camera Camera => Editor.SceneCamera;
    internal string? Manifest => Workspace.Project?.ManifestPath;
    internal string ProjectName => Workspace.Project?.Name ?? "Blade Editor";
    internal GameObject? Selection { get => Editor.Selection; set => Editor.Select(value); }

    internal SceneDocument()
    {
        _textureImporter = _importers.RegisterImporter(new Texture2DImporter(AssetImages.ReadHeader));
        _textureInspector = _importers.RegisterInspector(new Texture2DImporterInspector());
        Workspace = new ProjectWorkspace(Editor, _importers);
    }

    internal sealed record PreparedProject(EditorProject Project, AssetCatalog Packages,
        AssetCatalog.PreparedScene? Startup, bool HasScripts);

    internal static PreparedProject PrepareProject(string manifest, bool initialize, CancellationToken cancellation)
    {
        // Never invoke extensions belonging to the active project on the worker.
        using var builtins = new AssetImporterRegistry();
        using var texture = builtins.RegisterImporter(new Texture2DImporter(AssetImages.ReadHeader));
        var project = EditorProject.OpenCore(manifest, initialize, builtins, cancellation);
        var packages = new AssetCatalog(Path.Combine(AppContext.BaseDirectory, "Packages"), builtIn: true);
        packages.SetImporters(builtins);
        packages.SetPackageRoots(SourcePackages.Roots(project.RootDirectory), cancellation);
        cancellation.ThrowIfCancellationRequested();
        var asset = project.Assets.Find(project.StartupScene) is { Kind: AssetKind.Scene } startup
            ? startup : project.Assets.Items.FirstOrDefault(entry => entry.Kind == AssetKind.Scene);
        var scene = asset == null ? null : project.Assets.PrepareScene(asset);
        cancellation.ThrowIfCancellationRequested();
        ProjectWorkspace.RefreshScriptWorkspace(project);
        return new(project, packages, scene, ScriptIdeWorkspace.HasInputs(project));
    }

    internal void Open(PreparedProject prepared)
    {
        if (Workspace.IsPlaying) throw new InvalidOperationException("Stop Play before opening a project.");
        Workspace.SetProject(prepared.Project, prepared.Packages, prepared.Startup);
    }

    internal IDisposable EnterScope() => Editor.Scene.World?.EnterScope()
        ?? throw new InvalidOperationException("The Editor scene has no owning world.");

    public void Dispose()
    {
        Workspace.CloseScripts();
        Editor.Dispose();
        _textureInspector.Dispose();
        _textureImporter.Dispose();
        _importers.Dispose();
    }
}
