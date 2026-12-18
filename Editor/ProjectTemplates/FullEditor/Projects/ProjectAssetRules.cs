using System.IO;

namespace BladeEditor.Projects;

/// <summary>Directory conventions shared by script compilation, IDE generation and resource deployment.</summary>
internal static class ProjectAssetRules
{
    internal static bool IsEditorOnly(string path) => Directories(path)
        .TakeWhile(directory => !directory.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase))
        .Any(directory => directory.Equals("Editor", StringComparison.OrdinalIgnoreCase));
    internal static bool IsStreamingAsset(string path) => HasDirectory(path, "StreamingAssets");
    internal static bool IsPlugin(string path) => HasDirectory(path, "Plugin") || HasDirectory(path, "Plugins");

    internal static bool IsAuthoredSource(string path) =>
        Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) &&
        !path.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) &&
        !IsStreamingAsset(path) && !Directories(path).Any(IsGeneratedDirectory);

    internal static bool IsGeneratedDirectory(string name) => name.StartsWith('.') ||
        name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Library", StringComparison.OrdinalIgnoreCase);

    private static bool HasDirectory(string path, string name) =>
        Directories(path).Any(directory => directory.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Directories(string path) => path.Split('/', '\\').SkipLast(1);
}
