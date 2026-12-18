namespace BladeEditor.Projects;

internal sealed record BuildSelection(Guid[] Entries, Guid Startup, bool LimitWebSize = true, bool UseProjectPlayer = false,
    bool EncryptWebData = true)
{
    private static string FilePath(EditorProject project) =>
        Path.Combine(project.RootDirectory, "ProjectSettings", "Build.json");

    internal static bool IsConfigured(EditorProject project) => File.Exists(FilePath(project));

    internal static bool CanInclude(ProjectAsset asset) =>
        asset.Kind is AssetKind.Scene or AssetKind.Page && !asset.IsBuiltIn &&
        !ProjectAssetRules.IsEditorOnly(asset.RelativePath) && !ProjectAssetRules.IsStreamingAsset(asset.RelativePath);

    internal static string DisplayPath(ProjectAsset asset)
    {
        string path = asset.RelativePath.Replace('\\', '/');
        return path.StartsWith("Assets/", StringComparison.Ordinal) ? path[7..] : path;
    }

    internal static BuildSelection Default(EditorProject project)
    {
        Guid id = project.StartupPage != Guid.Empty ? project.StartupPage : project.StartupScene;
        return new(id == Guid.Empty ? [] : [id], id);
    }

    internal static BuildSelection Load(EditorProject project)
    {
        string file = FilePath(project);
        if (!File.Exists(file)) return Default(project);
        var saved = ProjectFiles.ReadJson<BuildSelection>(file);
        if (saved?.Entries == null || saved.Entries.Distinct().Count() != saved.Entries.Length)
            throw new InvalidDataException("Invalid Build.json selection.");
        return saved;
    }

    internal ProjectAsset[] Resolve(EditorProject project)
    {
        if (Entries.Length == 0 || !Entries.Contains(Startup) || Entries.Distinct().Count() != Entries.Length)
            throw new InvalidDataException("Include at least one Scene or Page and choose which one opens first.");
        return Entries.Select(id => project.Assets.Find(id) is { } asset && CanInclude(asset)
            ? asset : throw new InvalidDataException($"Missing or excluded asset {id}. Check the Build selection.")).ToArray();
    }

    internal void Save(EditorProject project)
    {
        string path = FilePath(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ProjectFiles.WriteJson(path, this, overwrite: true);
    }

    internal BuildSelection Toggle(Guid id, bool include)
    {
        Guid[] entries = include ? Entries.Append(id).Distinct().ToArray() : Entries.Where(item => item != id).ToArray();
        return this with { Entries = entries, Startup = entries.Contains(Startup) ? Startup : entries.FirstOrDefault() };
    }
}
