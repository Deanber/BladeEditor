using System.IO;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using BladeEditor.Extensibility;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed class EditorProject
{
    private sealed record Manifest(int Version, string Name, Guid StartupScene,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PendingInitialization = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid StartupPage = default,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManagedPlayer = null);
    internal string ManifestPath { get; }
    internal string RootDirectory => Path.GetDirectoryName(ManifestPath)!;
    internal string Name { get; }
    internal Guid StartupScene { get; private set; }
    internal Guid StartupPage { get; private set; }
    internal string? ManagedPlayer { get; }
    internal AssetCatalog Assets { get; }
    internal ProjectSettings Settings { get; private set; }
    internal AssetFiles CreateAssetFiles() => AssetFiles.ForProject(RootDirectory,
        Settings.DisplayName(Name), Settings.CompanyName, Settings.Version);
    private string SettingsPath => Path.Combine(RootDirectory, "ProjectSettings", "Editor.json");

    private EditorProject(string path, Manifest manifest, AssetImporterRegistry? importers, CancellationToken cancellation)
    {
        ManifestPath = Path.GetFullPath(path);
        Name = manifest.Name;
        StartupScene = manifest.StartupScene;
        StartupPage = manifest.StartupPage;
        if (manifest.ManagedPlayer is { } player)
        {
            ProjectFiles.ValidateName(player);
            if (!Path.GetExtension(player).Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(player)))
                throw new InvalidDataException("managedPlayer must name a .csproj file inside Player.");
            ManagedPlayer = player;
        }
        Assets = new AssetCatalog(Path.Combine(RootDirectory, "Assets"));
        Assets.SetImporters(importers);
        Directory.CreateDirectory(Assets.AssetsDirectory);
        Assets.Refresh(cancellation);
        Settings = (File.Exists(SettingsPath) ? ProjectFiles.ReadJson<ProjectSettings>(SettingsPath) : null)
            ?.Validate() ?? new ProjectSettings();
    }

    internal static EditorProject Create(string parent, string name)
    {
        ProjectFiles.ValidateName(name);
        string root = Path.Combine(Path.GetFullPath(parent), name);
        if (File.Exists(root) || Directory.Exists(root)) throw new IOException("The project directory already exists.");
        Directory.CreateDirectory(root);
        return CreateInDirectory(root, name);
    }

    internal static EditorProject CreateInDirectory(string root, string? name = null)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        name ??= Path.GetFileName(root);
        ProjectFiles.ValidateName(name);
        string path = Path.Combine(root, name + ".bladeproject");
        if (!File.Exists(path))
            ProjectFiles.WriteJson(path, new Manifest(1, name, Guid.Empty, PendingInitialization: true));
        return OpenOrInitialize(path);
    }

    internal static EditorProject Open(string path) => OpenCore(path, initializeNewProject: false);

    // Only used on the build worker's private project. Never write back to the authoring manifest.
    internal void SetPackageStartup(ProjectAsset asset)
    {
        StartupScene = asset.Kind == AssetKind.Scene ? asset.Id : Guid.Empty;
        StartupPage = asset.Kind == AssetKind.Page ? asset.Id : Guid.Empty;
    }

    internal static EditorProject OpenOrInitialize(string path) => OpenCore(path, initializeNewProject: true);

    internal static EditorProject OpenCore(string path, bool initializeNewProject,
        AssetImporterRegistry? importers = null, CancellationToken cancellation = default)
    {
        var manifest = ProjectFiles.ReadJson<Manifest>(path) ?? throw new InvalidDataException("The project manifest is empty.");
        if (manifest.Version != 1 || string.IsNullOrWhiteSpace(manifest.Name))
            throw new InvalidDataException("Unsupported project manifest.");
        if (!manifest.PendingInitialization) return new EditorProject(path, manifest, importers, cancellation);
        if (!initializeNewProject)
            throw new InvalidDataException("This project still needs initialization. Open it from the project launcher.");

        var project = new EditorProject(path, manifest, importers, cancellation);
        // Existing assets are indexed as-is. A new scene is created only in an empty catalog.
        var sceneAsset = project.Assets.Items.FirstOrDefault(asset => asset.Kind == AssetKind.Scene);
        if (sceneAsset != null) project.StartupScene = sceneAsset.Id;
        else if (!project.Assets.Items.Any())
        {
            var scene = EditorScene.CreateDefaultScene("Main");
            try { project.StartupScene = project.Assets.SaveScene(Path.Combine(project.Assets.AssetsDirectory, "Main.bladescene"), scene, false); }
            finally { using var cleanup = new World(); cleanup.AddScene(scene); }
        }
        project.SaveSettings(project.Settings);
        foreach (string folder in new[] { "Editor", "Plugins", "StreamingAssets", "Resources" })
            Directory.CreateDirectory(Path.Combine(project.Assets.AssetsDirectory, folder));
        project.Assets.Refresh();
#if !BLADE_KERNEL_DISTRIBUTION
        if (project.ManagedPlayer == null) ProjectPlayerGenerator.CreateFromManifest(path);
#endif
        ProjectFiles.WriteJson(path, new Manifest(1, manifest.Name, project.StartupScene, StartupPage: project.StartupPage,
            ManagedPlayer: project.ManagedPlayer), overwrite: true);
        return project;
    }

    internal void SaveSettings(ProjectSettings settings)
    {
        settings = settings.Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        ProjectFiles.WriteJson(SettingsPath, settings, overwrite: true);
        Settings = settings;
    }

    internal void SetStartupScene(Guid scene)
    {
        if (Assets.Find(scene) is not { Kind: AssetKind.Scene })
            throw new InvalidOperationException("Select a project scene.");
        var manifest = ProjectFiles.ReadJson<JsonObject>(ManifestPath)
            ?? throw new InvalidDataException("The project manifest is empty.");
        manifest["startupScene"] = scene;
        manifest.Remove("startupPage");
        ProjectFiles.WriteJson(ManifestPath, manifest, overwrite: true);
        StartupScene = scene;
        StartupPage = Guid.Empty;
    }

    internal void SetStartupPage(Guid page)
    {
        if (Assets.Find(page) is not { Kind: AssetKind.Page })
            throw new InvalidOperationException("Select a project Page.");
        var manifest = ProjectFiles.ReadJson<JsonObject>(ManifestPath)
            ?? throw new InvalidDataException("The project manifest is empty.");
        manifest["startupPage"] = page;
        ProjectFiles.WriteJson(ManifestPath, manifest, overwrite: true);
        StartupPage = page;
    }
}
