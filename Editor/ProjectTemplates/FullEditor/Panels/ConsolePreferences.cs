using System.Globalization;
using System.IO;
using System.Text.Json;
using BladeEditor.Diagnostics;
using BladeEditor.Projects;

namespace BladeEditor.Panels;

internal sealed class ConsolePreferences
{
    internal static readonly EditorLogLevel[] Levels = Enum.GetValues<EditorLogLevel>();
    internal uint[] Colors { get; } = [0xffd9e1ea, 0xffffc750, 0xffff6b6b];
    internal EditorStackTraceMode[] StackTraces { get; } =
        [EditorStackTraceMode.Full, EditorStackTraceMode.Full, EditorStackTraceMode.Full];

    private sealed class Settings
    {
        public Dictionary<string, string>? Colors { get; set; }
        public Dictionary<string, EditorStackTraceMode>? StackTraces { get; set; }
    }

    internal static string ProjectPath(string projectDirectory) => Path.Combine(projectDirectory, ".blade", "console-settings.json");

    internal static ConsolePreferences Load(string? path)
    {
        var result = new ConsolePreferences();
        if (string.IsNullOrWhiteSpace(path)) return result;
        try
        {
            if (!File.Exists(path)) return result;
            using var input = ProjectFiles.OpenRead(path);
            var settings = JsonSerializer.Deserialize<Settings>(input) ?? throw new JsonException("Empty console settings.");
            foreach (var level in Levels)
            {
                string name = level.ToString();
                int index = (int)level;
                if (settings.Colors?.TryGetValue(name, out var hex) == true)
                {
                    if (!TryColor(hex, out uint color)) throw new JsonException("Invalid console color.");
                    result.Colors[index] = color;
                }
                if (settings.StackTraces?.TryGetValue(name, out var mode) == true)
                {
                    if (!Enum.IsDefined(mode)) throw new JsonException("Invalid stack trace mode.");
                    result.StackTraces[index] = mode;
                }
            }
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            EditorDebug.LogWarning("Could not load console settings: " + error.Message);
            return new ConsolePreferences();
        }
    }

    internal void Save(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            path = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var settings = new Settings
            {
                Colors = Levels.ToDictionary(level => level.ToString(), level => Hex(Colors[(int)level])),
                StackTraces = Levels.ToDictionary(level => level.ToString(), level => StackTraces[(int)level])
            };
            ProjectFiles.Write(path, stream => JsonSerializer.Serialize(stream, settings,
                new JsonSerializerOptions { WriteIndented = true }), overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { EditorDebug.LogWarning("Could not save console settings: " + error.Message); }
    }

    internal void CaptureStackTraces()
    {
        foreach (var level in Levels) StackTraces[(int)level] = EditorDebug.GetStackTraceMode(level);
    }

    internal void ApplyStackTraces()
    {
        foreach (var level in Levels) EditorDebug.SetStackTraceMode(level, StackTraces[(int)level]);
    }

    internal ConsolePreferences Copy()
    {
        var copy = new ConsolePreferences();
        Colors.CopyTo(copy.Colors, 0);
        StackTraces.CopyTo(copy.StackTraces, 0);
        return copy;
    }

    internal static string Hex(uint color) => $"#{color & 0xffffff:X6}";

    internal static bool TryColor(string? hex, out uint color)
    {
        color = 0;
        if (hex is not { Length: 7 } || hex[0] != '#' ||
            !uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)) return false;
        color = 0xff000000 | rgb;
        return true;
    }
}
