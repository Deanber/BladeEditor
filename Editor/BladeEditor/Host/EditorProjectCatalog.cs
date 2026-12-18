using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BladeEditor.Host;

internal sealed record EditorProjectEntry(string Name, string ManifestPath,
    [property: JsonIgnore] bool PendingInitialization = false, bool Manual = false, bool Favorite = false,
    DateTimeOffset? LastOpenedUtc = null)
{
    [JsonIgnore] internal string DirectoryPath => Path.GetDirectoryName(ManifestPath)!;
    internal EditorProjectLaunch ToLaunch() => new(DirectoryPath, ManifestPath, IsNew: PendingInitialization);
}

internal sealed record EditorProjectLaunch(string DirectoryPath, string? ManifestPath, bool IsNew);

internal static class EditorProjectCatalog
{
    private const string ManifestExtension = ".bladeproject";
    private const string TemporaryPrefix = ".blade-tmp-";
    private sealed record Manifest(int Version, string? Name, Guid StartupScene, bool PendingInitialization);

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly EnumerationOptions ChildDirectories = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    internal static string DefaultRoot => Environment.GetFolderPath(
        Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);

    internal static IReadOnlyList<EditorProjectEntry> Scan(string root, CancellationToken cancellationToken)
    {
        var projects = new List<EditorProjectEntry>();
        var pending = new Stack<string>();
        root = ExistingDirectory(root);
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (directory != root && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    continue;

                projects.AddRange(ReadProjects(directory, cancellationToken));

                foreach (string child in Directory.EnumerateDirectories(directory, "*", ChildDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Path.GetFileName(child).StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase))
                        pending.Push(child);
                }
            }
            catch (Exception error) when (directory != root && error is (IOException or UnauthorizedAccessException))
            {
                // A folder may be inaccessible, deleted or moved while a scan is in progress.
            }
        }

        return Sort(projects);
    }

    internal static IReadOnlyList<EditorProjectEntry> ReadProjects(string directory, CancellationToken cancellationToken = default) =>
        ReadProjects(directory, cancellationToken, out _);

    private static IReadOnlyList<EditorProjectEntry> ReadProjects(
        string directory, CancellationToken cancellationToken, out Exception? invalidManifest)
    {
        cancellationToken.ThrowIfCancellationRequested();
        directory = Normalize(directory);
        invalidManifest = null;
        var projects = new List<EditorProjectEntry>();
        foreach (string path in Directory.EnumerateFiles(directory, "*" + ManifestExtension))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                projects.Add(ReadProject(path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                invalidManifest ??= error;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Sort(projects);
    }

    internal static EditorProjectLaunch CreateFolder(string root, string name)
    {
        root = ExistingDirectory(root);
        ValidateName(name);
        string destination = Path.Combine(root, name);
        string temporary = Path.Combine(root, $"{TemporaryPrefix}{Guid.NewGuid():N}");
        string manifestName = name + ManifestExtension;
        string temporaryManifest = Path.Combine(temporary, manifestName);
        Directory.CreateDirectory(temporary);
        try
        {
            using (var output = new FileStream(temporaryManifest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, new Manifest(1, name, Guid.Empty, PendingInitialization: true), JsonOptions);
            Directory.Move(temporary, destination);
        }
        catch (IOException error) when (Directory.Exists(destination) || File.Exists(destination))
        {
            throw new IOException($"A file or folder named '{name}' already exists in '{root}'.", error);
        }
        finally
        {
            if (Directory.Exists(temporary))
            {
                File.Delete(temporaryManifest);
                Directory.Delete(temporary);
            }
        }

        return new EditorProjectLaunch(destination, Path.Combine(destination, manifestName), IsNew: true);
    }

    internal static EditorProjectLaunch OpenFolder(string directory)
    {
        directory = ExistingDirectory(directory);
        var projects = ReadProjects(directory, CancellationToken.None, out Exception? invalidManifest);
        return projects.Count switch
        {
            1 => projects[0].ToLaunch(),
            0 when invalidManifest != null => throw new InvalidDataException(
                $"No valid .bladeproject manifest was found in '{directory}'. {invalidManifest.Message}", invalidManifest),
            0 => throw new InvalidDataException($"No .bladeproject manifest was found in '{directory}'."),
            _ => throw new InvalidDataException(
                $"Multiple Blade projects were found in '{directory}'. Open one from the project list.")
        };
    }

    internal static bool IsManifestPath(string path) =>
        string.Equals(Path.GetExtension(path), ManifestExtension, StringComparison.OrdinalIgnoreCase);

    internal static EditorProjectLaunch OpenManifest(string path) => ReadProject(Path.GetFullPath(path)).ToLaunch();

    internal static EditorProjectEntry ReadProject(string path)
    {
        path = Path.GetFullPath(path);
        if (!IsManifestPath(path))
            throw new InvalidDataException($"Expected a .bladeproject manifest: {path}");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"The project manifest is a link: {path}");

        using var input = OpenRead(path);
        var manifest = JsonSerializer.Deserialize<Manifest>(input, JsonOptions);
        if (manifest is not { Version: 1 } || string.IsNullOrWhiteSpace(manifest.Name))
            throw new InvalidDataException($"The project manifest requires version 1 and a name: {path}");

        return new EditorProjectEntry(manifest.Name, path, manifest.PendingInitialization);
    }

    internal static string SettingsPath()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            throw new DirectoryNotFoundException("The local application data directory is unavailable.");
        return Path.Combine(local, "BladeEngine", "Editor", "projects.json");
    }

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string ExistingDirectory(string path)
    {
        path = Normalize(path);
        return Directory.Exists(path) ? path : throw new DirectoryNotFoundException($"The folder does not exist or is inaccessible: {path}");
    }

    private static IReadOnlyList<EditorProjectEntry> Sort(List<EditorProjectEntry> projects) => projects
        .OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(project => project.ManifestPath, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static void ValidateName(string name)
    {
        // Match the workspace's project name rules before handing it a new directory.
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Enter a valid project name.", nameof(name));

        string stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]))
            throw new ArgumentException("This name is reserved by Windows.", nameof(name));
    }
}
