using System.IO;

namespace BladeEditor;

/// <summary>Windows graphics API selection shared by the host and project settings UI.</summary>
public static class ProjectGraphicsApis
{
    public static IReadOnlyList<string> Available { get; } = Array.AsReadOnly(new[] { "dx12", "vulkan", "dx11" });

    private static string SettingsPath(string projectRoot) =>
        Path.Combine(projectRoot, "ProjectSettings", "WindowsGraphicsApis.txt");

    public static string[]? Read(string projectRoot)
    {
        string path = SettingsPath(projectRoot);
        if (!File.Exists(path)) return null;
        var apis = File.ReadAllLines(path).Select(line => line.Trim()).Where(line => line.Length != 0).ToArray();
        Validate(apis);
        return apis;
    }

    public static void Save(string projectRoot, IReadOnlyList<string>? apis)
    {
        string path = SettingsPath(projectRoot);
        if (apis is null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        Validate(apis);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temporary, apis);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static IEnumerable<string> ForEditor(string projectRoot, string? overrideBackend)
    {
        if (overrideBackend != null) return [overrideBackend];
        if (Read(projectRoot) is { } apis) return apis;

        string config = Path.Combine(AppContext.BaseDirectory, "render-backend.cfg");
        string preferred = File.Exists(config) ? File.ReadAllText(config).Trim() : "dx12";
        return Available.Prepend(preferred).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public static string DisplayName(string api) => api switch
    {
        "dx12" => "Direct3D 12",
        "dx11" => "Direct3D 11",
        "vulkan" => "Vulkan",
        _ => api
    };

    private static void Validate(IReadOnlyList<string> apis)
    {
        if (apis.Count == 0 || apis.Any(api => !Available.Contains(api)) || apis.Distinct().Count() != apis.Count)
            throw new InvalidDataException("Windows graphics APIs must contain at least one supported API and no duplicates.");
    }
}
