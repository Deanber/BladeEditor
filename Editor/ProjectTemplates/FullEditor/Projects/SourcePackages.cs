using System.IO;

namespace BladeEditor.Projects;

/// <summary>Resolves physical source packages. A project package replaces the whole bundled package of the same name.</summary>
internal static class SourcePackages
{
    internal static bool IsVisible(string relativePath) => !relativePath.Replace('\\', '/').Split('/').Skip(1).Take(1)
        .Any(part => part.Equals("Templates", StringComparison.OrdinalIgnoreCase));
    internal static string[] Roots(string? projectDirectory, string? bundledDirectory = null) =>
        (projectDirectory == null ? new[] { bundledDirectory ?? Path.Combine(AppContext.BaseDirectory, "Packages") }
            : new[] { Path.Combine(projectDirectory, "Packages"), bundledDirectory ?? Path.Combine(AppContext.BaseDirectory, "Packages") })
        .Select(Path.GetFullPath).Distinct(ProjectFiles.PathComparer).ToArray();

    internal static IReadOnlyList<(string Name, string FullPath)> Entries(IEnumerable<string> roots)
    {
        var entries = new Dictionary<string, string>(ProjectFiles.PathComparer);
        foreach (string root in roots)
        {
            if (!Directory.Exists(root) || ProjectFiles.IsLink(root)) continue;
            foreach (string entry in Directory.EnumerateFileSystemEntries(root).Order(ProjectFiles.PathComparer))
            {
                string name = Path.GetFileName(entry);
                if (ProjectAssetRules.IsGeneratedDirectory(name) || ProjectFiles.IsTemporary(entry) ||
                    ProjectFiles.IsMetadata(entry) || ProjectFiles.IsLink(entry)) continue;
                entries.TryAdd(name, entry);
            }
        }
        return entries.OrderBy(pair => pair.Key, ProjectFiles.PathComparer).Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    internal static IEnumerable<(string RelativePath, string FullPath)> Files(IEnumerable<string> roots)
    {
        var pending = new Stack<(string RelativePath, string FullPath)>(Entries(roots).Select(entry => (entry.Name, entry.FullPath)).Reverse());
        while (pending.TryPop(out var entry))
        {
            if (!Directory.Exists(entry.FullPath)) { yield return ("Packages/" + entry.RelativePath, entry.FullPath); continue; }
            foreach (string child in Directory.EnumerateFileSystemEntries(entry.FullPath).OrderDescending(ProjectFiles.PathComparer))
            {
                if (ProjectFiles.IsMetadata(child) || ProjectFiles.IsTemporary(child) || ProjectFiles.IsLink(child) ||
                    ProjectAssetRules.IsGeneratedDirectory(Path.GetFileName(child))) continue;
                string relative = entry.RelativePath + "/" + Path.GetFileName(child);
                if (IsVisible(relative)) pending.Push((relative, child));
            }
        }
    }
}
