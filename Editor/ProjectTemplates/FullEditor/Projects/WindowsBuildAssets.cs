using System.Text.Json.Nodes;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed class WindowsBuildAssets
{
    private readonly Dictionary<string, string> _files = new(ProjectFiles.PathComparer);
    private readonly Dictionary<Guid, string> _entries = [];
    private readonly HashSet<Guid> _images = [];
    internal IReadOnlySet<Guid> Images => _images;

    internal WindowsBuildAssets(EditorProject project, BuildSelection selection, CancellationToken cancellation)
    {
        var selected = selection.Resolve(project);
        project.SetPackageStartup(selected.Single(a => a.Id == selection.Startup));
        var catalog = project.Assets;
        foreach (var asset in selected) Add(asset);

        void Add(ProjectAsset asset)
        {
            cancellation.ThrowIfCancellationRequested();
            string file = asset.Kind == AssetKind.Page ? "Pages/" + BuildSelection.DisplayPath(asset) : asset.RelativePath.Replace('\\','/');
            if (!_entries.TryAdd(asset.Id, file)) return;
            _files[file] = asset.FullPath;
            if (asset.Kind == AssetKind.Page) return;
            if (File.Exists(asset.FullPath + ".meta")) _files[file + ".meta"] = asset.FullPath + ".meta";
            if (asset.Kind == AssetKind.Material)
            {
                _images.UnionWith(catalog.ReadAuthoredMaterialImageReferences(asset.Id));
                return;
            }
            using var input = ProjectFiles.OpenRead(asset.FullPath);
            var images = SceneTransfer.ReadRenderDependencies(input,
                name => ProjectFiles.OpenRead(Resource("SceneData", name)),
                id =>
                {
                    if (catalog.Find(id) is { Kind: AssetKind.Prefab or AssetKind.Material } dependency &&
                        !ProjectAssetRules.IsEditorOnly(dependency.RelativePath) && !ProjectAssetRules.IsStreamingAsset(dependency.RelativePath))
                        Add(dependency);
                }, name => Resource("Terrain", name));
            _images.UnionWith(images);
        }

        string Resource(string folder, string name)
        {
            ProjectFiles.ValidateName(name);
            string target = $"Resources/{folder}/{name}";
            string path = Path.Combine(catalog.AssetsDirectory, "Resources", folder, name);
            if (ProjectFiles.IsLink(Path.GetDirectoryName(path)!) || ProjectFiles.IsLink(Path.Combine(catalog.AssetsDirectory, "Resources")) ||
                ProjectFiles.IsLink(path)) throw new InvalidDataException($"Cannot deploy linked resource '{name}'.");
            _files[target] = path;
            return path;
        }
    }

    internal void Deploy(EditorProject project, string package, CancellationToken cancellation)
    {
        foreach (var (file, source) in _files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (ProjectFiles.IsLink(source)) throw new InvalidDataException($"Cannot deploy linked asset '{source}'.");
            string target = Path.Combine(package, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            ProjectFiles.Write(target, stream =>
            {
                using var input = ProjectFiles.OpenRead(source);
                input.CopyTo(stream);
            }, overwrite: true);
        }
        var manifest = ProjectFiles.ReadJson<JsonObject>(project.ManifestPath)!;
        manifest["startupScene"] = project.StartupScene;
        manifest["startupPage"] = project.StartupPage;
        ProjectFiles.WriteJson(Path.Combine(package, Path.GetFileName(project.ManifestPath)), manifest, overwrite: true);
        var window = project.Settings.InitialWindow;
        ProjectFiles.WriteJson(Path.Combine(package, "PlayerBuild.json"), new
        {
            startup = project.StartupPage != Guid.Empty ? project.StartupPage : project.StartupScene,
            entries = _entries.Select(item => new { id = item.Key, file = item.Value }),
            backends = ProjectGraphicsApis.Read(project.RootDirectory) ?? ProjectGraphicsApis.Available,
            window.Width, window.Height, window.Borderless
        }, overwrite: true);
    }

    // Project-owned CMake installs can still stage whole asset folders. Filter those before sealing.
    internal bool Include(string file)
    {
        if (_files.ContainsKey(file)) return true;
        if (file.StartsWith("Pages/", StringComparison.OrdinalIgnoreCase) ||
            file.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
            file.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase) ||
            file.StartsWith("StreamingAssets/", StringComparison.OrdinalIgnoreCase)) return false;
        return !file.EndsWith(".bladescene", StringComparison.OrdinalIgnoreCase) &&
            !file.EndsWith(".bladepage", StringComparison.OrdinalIgnoreCase);
    }
}
