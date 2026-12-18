using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BladeEditor.Projects;

internal static class ProjectFiles
{
    internal const string TemporaryPrefix = ".blade-tmp-";
    internal static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static T? ReadJson<T>(string path)
    {
        using var stream = OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, JsonOptions);
    }

    internal static void WriteJson<T>(string path, T value, bool overwrite = false) =>
        Write(path, stream => JsonSerializer.Serialize(stream, value, JsonOptions), overwrite);

    internal static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    internal static void Write(string path, Action<Stream> write, bool overwrite = false)
    {
        string temporary = TemporaryPath(Path.GetDirectoryName(path)!);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                write(stream);
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    internal static string TemporaryPath(string folder) => Path.Combine(folder, TemporaryPrefix + Guid.NewGuid().ToString("N"));

    internal static string CreateUnique(string folder, string name, string extension, Func<string, bool> occupied,
        Action<string> create, bool identifier = false)
    {
        for (int suffix = 0; ; suffix++)
        {
            string stem = name;
            if (suffix > 0)
            {
                string number = suffix.ToString(CultureInfo.InvariantCulture);
                stem += identifier ? "_" + number : " (" + number + ")";
            }
            string path = Path.Combine(folder, stem + extension);
            if (occupied(path)) continue;
            try
            {
                create(path);
                return path;
            }
            catch (Exception error) when (error is (IOException or UnauthorizedAccessException) && occupied(path))
            {
                // A concurrent creator claimed the name before the no-overwrite move.
            }
        }
    }

    internal static bool Contains(string folder, string path)
    {
        string relative = Path.GetRelativePath(folder, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static bool IsMetadata(string path) => path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

    internal static bool IsTemporary(string path) => Path.GetFileName(path).StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool IsOperationError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or NotSupportedException or FormatException or JsonException or System.ComponentModel.Win32Exception;

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            IsMetadata(name) || IsTemporary(name))
            throw new ArgumentException("Enter a valid file or folder name.");

        string stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]))
            throw new ArgumentException("This name is reserved by Windows.");
    }
}
