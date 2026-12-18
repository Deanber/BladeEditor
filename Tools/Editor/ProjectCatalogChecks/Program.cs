using System.Text.Json;
using BladeEditor.Host;

var temp = Directory.CreateTempSubdirectory("BladeProjectCatalog-");
try
{
    string root = temp.CreateSubdirectory("projects").FullName;
    string other = temp.CreateSubdirectory("other").FullName;
    string path = Path.Combine(temp.FullName, "projects.json");
    int scans = 0;
    EditorProjectTable Open(string? directory = null)
    {
        var table = new EditorProjectTable(path);
        table.Load();
        directory ??= table.Root;
        if (table.NeedsScan(directory))
        {
            ++scans;
            table.FinishScan(directory, EditorProjectCatalog.Scan(directory, default));
        }
        return table;
    }

    var fresh = new EditorProjectTable(path);
    fresh.Load();
    Check(fresh.NeedsScan(fresh.Root), "first launch needs discovery");
    File.WriteAllText(path, JsonSerializer.Serialize(new { root }));
    var table = Open();
    Check(Open().Projects.Count == 0 && scans == 1, "legacy root migrates to a persistent empty list");
    string Create(string parent, string name) => EditorProjectCatalog.CreateFolder(parent, name).ManifestPath!;
    string first = Create(root, "First");
    string second = Create(root, "Second");
    Check(Open(root + Path.DirectorySeparatorChar).Projects.Count == 0 && scans == 1,
        "same folder and subsequent launches ignore new files");
    var pinned = EditorProjectCatalog.ReadProject(first);
    table.Add([pinned, pinned with { ManifestPath = first.ToUpperInvariant() }]);
    table.Opened(EditorProjectCatalog.ReadProject(first));
    var simultaneous = Open();
    table.SetFavorite(first, true);
    simultaneous.Opened(EditorProjectCatalog.ReadProject(second), created: true);
    table = Open();
    Check(table.Projects.Count == 2 && table.Projects.Single(p => p.Favorite).LastOpenedUtc != null && scans == 1,
        "case-insensitive deduplication, favorites, creation and independent windows");
    string third = Create(other, "Third");
    string fourth = Create(other, "Fourth");
    table = Open(other);
    Check(scans == 2 && table.Projects.Count == 4 && Open().Root == other, "folder change scans once and preserves manual projects");
    table.Remove(third);
    Check(Open().Projects.Count == 3 && File.Exists(third) && scans == 2, "remove only affects the table");
    File.Delete(fourth);
    table = Open();
    Check(table.Projects.Any(p => p.ManifestPath == fourth) && scans == 2, "missing projects stay listed without a rescan");
    string firstCopy = Create(root, "Another");
    table = Open(root);
    Check(table.Projects.Count == 3 && table.Projects.Any(p => p.ManifestPath == firstCopy) &&
        table.Projects.Any(p => p.Favorite) && scans == 3, "new discovery replaces automatic rows and keeps favorites");
    foreach (var entry in table.Projects) table.Remove(entry.ManifestPath);
    Check(Open().Projects.Count == 0 && scans == 3, "removing every project does not restart discovery");
    File.WriteAllText(path, "{bad");
    try { table.Add([pinned]); throw new Exception("Corrupt list was overwritten."); }
    catch (JsonException) { }
    Check(File.ReadAllText(path) == "{bad", "invalid JSON is preserved");
}
finally { temp.Delete(recursive: true); }

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}
