using System.Text.Json;
using System.Text.Json.Serialization;
using BladeProject.Assets;

namespace BladeEditor.Projects;

internal sealed record AssemblySettings
{
    public required string Name { get; init; }
    public string[] References { get; init; } = [];
    public string[] IncludePlatforms { get; init; } = [];
    public bool AutoReferenced { get; init; } = true;
    public bool OverrideReferences { get; init; }
    public string[] PrecompiledReferences { get; init; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extensions { get; init; }
}

internal sealed record ScriptDefinition(string Path, Guid Id, AssemblySettings Settings, string Original)
{
    internal string Name => Settings.Name;
    internal bool EditorOnly => ProjectAssetRules.IsEditorOnly(Path) || Settings.IncludePlatforms.Length != 0;
    internal string Reference => Id == Guid.Empty ? Name : $"GUID:{Id:N}";
    internal bool Matches(string reference) => reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase)
        ? Id != Guid.Empty && Guid.TryParse(reference.AsSpan(5), out var id) && Id == id
        : StringComparer.OrdinalIgnoreCase.Equals(Name, reference);
}

/// <summary>One source owner and one set of direct dependencies for the IDE, Play and the App builder.</summary>
internal sealed class ScriptAssemblies
{
    internal const string Runtime = "BladeProject.Scripts";
    internal const string Editor = ScriptIdeWorkspace.EditorProjectName;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, ScriptDefinition> _folders = new(Names);
    internal ScriptDefinition[] Definitions { get; }
    internal ScriptIdeWorkspace.Plugin[] Plugins { get; }

    internal static bool IsDefinition(string path) => path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) &&
        !ProjectAssetRules.IsStreamingAsset(path) && !path.Split('/', '\\').SkipLast(1).Any(ProjectAssetRules.IsGeneratedDirectory);

    internal static ScriptDefinition[] Read(string root)
    {
        var result = new List<ScriptDefinition>();
        foreach (string file in ScriptIdeWorkspace.EnumerateFiles(Path.Combine(root, "Assets"))
                     .Where(file => file.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!IsDefinition(relative)) continue;
            string text = File.ReadAllText(file);
            AssemblySettings? settings;
            try { settings = JsonSerializer.Deserialize<AssemblySettings>(text, JsonSerializerOptions.Web); }
            catch (JsonException error) { throw new InvalidDataException($"{relative}: {error.Message}", error); }
            if (settings == null || string.IsNullOrWhiteSpace(settings.Name) || settings.References == null ||
                settings.IncludePlatforms == null || settings.PrecompiledReferences == null ||
                settings.References.Concat(settings.PrecompiledReferences).Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException($"Invalid assembly name or reference list in '{relative}'.");
            string meta = file + ".meta";
            if (File.Exists(meta) && ProjectFiles.IsLink(meta)) throw new IOException($"Linked metadata: {relative}");
            result.Add(new(relative, File.Exists(meta) ? AssetMetadata.Read(meta).Guid : Guid.Empty, settings, text));
        }
        return result.ToArray();
    }

    internal static ScriptAssemblies Load(string root) => new(Read(root), ScriptIdeWorkspace.ListPlugins(root));

    internal ScriptAssemblies(ScriptDefinition[] definitions, ScriptIdeWorkspace.Plugin[] plugins)
    {
        Definitions = definitions;
        Plugins = plugins;
        var reserved = ScriptIdeWorkspace.References.Concat(ScriptIdeWorkspace.EditorReferences)
            .Select(reference => reference.Name).Concat(plugins.Select(p => p.Name))
            .Concat(plugins.Select(p => Path.GetFileNameWithoutExtension(p.FullPath)))
            .Concat([Runtime, Editor, "BladeProject.Shaders", "BladeApp", "BladeEngine.App", "BladeEngine.Runtime",
                "BladeEngine.Rendering", "dxcompiler", "dxil", "mscorlib", "netstandard", "System"]).ToHashSet(Names);
        var ids = new HashSet<Guid>();
        foreach (var d in definitions)
        {
            try { ProjectFiles.ValidateName(d.Name); }
            catch (ArgumentException error) { throw new InvalidDataException($"Invalid assembly name in '{d.Path}'.", error); }
            if (!char.IsLetterOrDigit(d.Name[0]) && d.Name[0] != '_' ||
                d.Name.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '.' or '-')) ||
                d.Name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                d.Name.StartsWith("BladeEditor.", StringComparison.OrdinalIgnoreCase) ||
                !reserved.Add(d.Name) || d.Id != Guid.Empty && !ids.Add(d.Id))
                throw new InvalidDataException($"Invalid, reserved or duplicate assembly '{d.Name}' in {d.Path}.");
            if (!_folders.TryAdd(Folder(d.Path), d))
                throw new InvalidDataException($"Only one assembly definition is allowed in '{Folder(d.Path)}'.");
            if (d.Settings.IncludePlatforms is not ([] or ["Editor"]))
                throw new InvalidDataException($"'{d.Name}' supports only all platforms or Editor.");
        }
        foreach (var plugin in plugins.Where(p => p.Managed && !p.EditorOnly))
            foreach (string dependency in plugin.Dependencies)
                if (definitions.Any(d => d.EditorOnly && Names.Equals(d.Name, dependency)))
                    throw new InvalidDataException($"Runtime plugin '{plugin.RelativePath}' references editor assembly '{dependency}'.");

        var done = new HashSet<string>(Names);
        var stack = new List<string>();
        foreach (var d in definitions) Visit(d);

        void Visit(ScriptDefinition d)
        {
            if (done.Contains(d.Name)) return;
            if (stack.Contains(d.Name))
                throw new InvalidDataException("Assembly cycle: " + string.Join(" -> ", stack.Append(d.Name)));
            stack.Add(d.Name);
            var seen = new HashSet<string>(Names);
            foreach (string key in d.Settings.References)
            {
                var target = Resolve(key) ?? throw new InvalidDataException($"'{d.Name}' references missing assembly '{key}'.");
                if (!seen.Add(target.Name)) throw new InvalidDataException($"'{d.Name}' references '{target.Name}' twice.");
                if (target.EditorOnly && !d.EditorOnly)
                    throw new InvalidDataException($"Runtime assembly '{d.Name}' cannot reference editor assembly '{target.Name}'.");
                Visit(target);
            }
            if (d.Settings.OverrideReferences)
            {
                seen.Clear();
                foreach (string file in d.Settings.PrecompiledReferences)
                    if (!seen.Add(file) || !plugins.Any(p => p.Managed && (!p.EditorOnly || d.EditorOnly) &&
                            Names.Equals(Path.GetFileName(p.FullPath), file)))
                        throw new InvalidDataException($"'{d.Name}' has a missing, incompatible or duplicate plugin '{file}'.");
            }
            stack.RemoveAt(stack.Count - 1);
            done.Add(d.Name);
        }
    }

    internal ScriptDefinition? Resolve(string key) => Definitions.FirstOrDefault(d => d.Matches(key));
    private static string Folder(string path) => path[..path.LastIndexOf('/')];

    internal string Owner(string source)
    {
        bool editor = ProjectAssetRules.IsEditorOnly(source);
        for (string path = source.Replace('\\', '/'); path.Contains('/');)
        {
            path = Folder(path);
            if (_folders.TryGetValue(path, out var d))
                return editor && !d.EditorOnly ? Editor : d.Name;
        }
        return editor ? Editor : Runtime;
    }

    internal IEnumerable<string> RuntimeLibraries => Definitions.Where(d => !d.EditorOnly).Select(d => d.Name + ".dll");
    internal string[] RuntimeManifest => RuntimeLibraries.Concat(Plugins.Where(p => p.Managed && !p.EditorOnly)
        .Select(p => Path.GetFileName(p.FullPath))).ToArray();

    internal IEnumerable<(string Name, bool Reference)> Dependencies(ScriptDefinition? definition, bool editor)
    {
        if (definition != null)
        {
            foreach (string key in definition.Settings.References) yield return (Resolve(key)!.Name, true);
            yield break;
        }
        if (editor) yield return (Runtime, true);
        // Non-auto-referenced libraries still need to build and register components.
        foreach (var d in Definitions.Where(d => editor || !d.EditorOnly))
            yield return (d.Name, d.Settings.AutoReferenced);
    }
}
