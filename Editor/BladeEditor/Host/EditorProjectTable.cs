using System.IO;
using System.Text.Json;
using static BladeEditor.Host.EditorProjectCatalog;

namespace BladeEditor.Host;

/// <summary>The per-user project list. Only an absent list or a different root requires discovery.</summary>
internal sealed class EditorProjectTable(string path)
{
    private sealed record Table(string Root, EditorProjectEntry[]? Projects = null, bool ScanPending = false);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private Table _table = new(DefaultRoot);

    internal string Root => _table.Root;
    internal IReadOnlyList<EditorProjectEntry> Projects => _table.Projects ?? [];
    internal bool NeedsScan(string directory) =>
        _table.Projects == null || _table.ScanPending || !Paths.Equals(Root, Normalize(directory));

    internal void Load() => _table = Read();

    private Table Read()
    {
        if (!File.Exists(path)) return new(DefaultRoot);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var table = JsonSerializer.Deserialize<Table>(stream, JsonOptions);
        if (table?.Root == null || !Path.IsPathFullyQualified(table.Root))
            throw new InvalidDataException("Invalid project list. Check " + path);
        // Loading a saved list must work even when a drive is disconnected.
        var entries = table.Projects?.Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name) &&
                p.ManifestPath != null && Path.IsPathFullyQualified(p.ManifestPath) && IsManifestPath(p.ManifestPath))
            .Select(p => p with { ManifestPath = Path.GetFullPath(p.ManifestPath) })
            .DistinctBy(p => p.ManifestPath, Paths).ToArray();
        return table with { Root = Normalize(table.Root), Projects = entries };
    }

    internal void FinishScan(string directory, IReadOnlyList<EditorProjectEntry> found)
    {
        string root = Normalize(directory);
        Update(entries =>
        {
            var keep = found.Select(p => p.ManifestPath).ToHashSet(Paths);
            foreach (var old in entries.Values.ToArray())
                if (!old.Manual && !old.Favorite && !keep.Contains(old.ManifestPath)) entries.Remove(old.ManifestPath);
            foreach (var item in found)
                entries[item.ManifestPath] = entries.TryGetValue(item.ManifestPath, out var old)
                    ? old with { Name = item.Name } : item;
        }, root);
    }

    internal void Add(IEnumerable<EditorProjectEntry> projects) => Update(entries =>
    {
        foreach (var item in projects)
        {
            entries.TryGetValue(item.ManifestPath, out var old);
            entries[item.ManifestPath] = item with { Manual = true, Favorite = old?.Favorite ?? item.Favorite,
                LastOpenedUtc = old?.LastOpenedUtc ?? item.LastOpenedUtc };
        }
    });

    internal void Opened(EditorProjectEntry project, bool created = false) => Update(entries =>
    {
        entries.TryGetValue(project.ManifestPath, out var old);
        entries[project.ManifestPath] = project with { Favorite = old?.Favorite == true,
            Manual = created || old == null || old.Manual, LastOpenedUtc = DateTimeOffset.UtcNow };
    });

    internal void SetFavorite(string manifest, bool favorite) => Update(entries =>
    {
        if (entries.TryGetValue(manifest, out var project)) entries[manifest] = project with { Favorite = favorite };
    });

    internal void Remove(string manifest) => Update(entries => entries.Remove(manifest));

    private void Update(Action<Dictionary<string, EditorProjectEntry>> change, string? scannedRoot = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Other Editor instances may have added or opened projects since this window was shown.
        using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            1, FileOptions.DeleteOnClose);
        var current = Read();
        if (scannedRoot != null && !Paths.Equals(current.Root, Root))
            throw new IOException("Another Editor changed the project folder. Reopen Project Manager.");
        var entries = (current.Projects ?? []).ToDictionary(p => p.ManifestPath, Paths);
        change(entries);
        var next = new Table(scannedRoot ?? current.Root, entries.Values.ToArray(),
            scannedRoot == null && (current.Projects == null || current.ScanPending));
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, next, JsonOptions);
            File.Move(temporary, path, overwrite: true);
            _table = next;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
