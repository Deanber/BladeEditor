namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    // Apply the proposed paths in memory before moving a definition or one of its parents.
    private void ValidateAssemblyMove(ProjectAsset item, string? destination)
    {
        string prefix = item.RelativePath + "/";
        bool Inside(string path) => item.IsFolder
            ? path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            : ProjectFiles.PathComparer.Equals(path, item.RelativePath);
        if (!Items.Any(a => a.Kind == AssetKind.AssemblyDefinition && Inside(a.RelativePath))) return;
        string root = Path.GetDirectoryName(AssetsDirectory)!;
        ScriptAssemblies current;
        try { current = ScriptAssemblies.Load(root); }
        catch (InvalidDataException) { return; } // Allow moves and removal to repair an already broken graph.
        var next = new List<ScriptDefinition>();
        foreach (var definition in current.Definitions)
        {
            if (!Inside(definition.Path)) next.Add(definition);
            else if (destination != null)
            {
                string path = Path.GetRelativePath(root, destination).Replace('\\', '/') + definition.Path[item.RelativePath.Length..];
                if (ScriptAssemblies.IsDefinition(path)) next.Add(definition with { Path = path });
            }
        }
        _ = new ScriptAssemblies(next.ToArray(), current.Plugins);
    }

    internal Guid CreateAssemblyDefinition(Guid parent, string name)
    {
        RequireWritable();
        ProjectFiles.ValidateName(name);
        string folder = RequireFolder(parent);
        string path = Path.Combine(folder, name + ".asmdef");
        string root = Path.GetDirectoryName(AssetsDirectory)!;
        string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (!ScriptAssemblies.IsDefinition(relative))
            throw new InvalidOperationException("Choose a script folder outside StreamingAssets and generated directories.");
        var settings = new AssemblySettings { Name = name };
        using (AcquireAssetWriteLock())
        {
            RequireFree(path);
            var created = new ScriptDefinition(relative, Guid.Empty, settings, "");
            _ = new ScriptAssemblies([.. ScriptAssemblies.Read(root), created], ScriptIdeWorkspace.ListPlugins(root));
            ProjectFiles.WriteJson(path, settings);
        }
        return RegisterNew(path, directory: false);
    }

    internal void SaveAssemblyDefinition(ScriptDefinition original, AssemblySettings settings)
    {
        RequireWritable();
        var asset = Require(original.Id);
        string root = Path.GetDirectoryName(AssetsDirectory)!;
        using var writer = AcquireAssetWriteLock();
        var definitions = ScriptAssemblies.Read(root);
        int index = Array.FindIndex(definitions, d => d.Id == original.Id && d.Path == original.Path);
        if (index < 0 || asset.RelativePath != original.Path || definitions[index].Original != original.Original)
            throw new IOException("Assembly definition changed on disk. Refresh and try again.");
        definitions[index] = original with { Settings = settings };
        _ = new ScriptAssemblies(definitions, ScriptIdeWorkspace.ListPlugins(root));
        ProjectFiles.WriteJson(asset.FullPath, settings, overwrite: true);
    }
}
