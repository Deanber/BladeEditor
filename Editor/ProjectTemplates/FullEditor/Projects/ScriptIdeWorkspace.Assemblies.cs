using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace BladeEditor.Projects;

internal static partial class ScriptIdeWorkspace
{
    private static string ProjectPath(string name) => name switch
    {
        ProjectName => ProjectFile,
        EditorProjectName => Path.Combine("Editor", EditorProjectFile),
        _ => Path.Combine("Assemblies", name, name + ".csproj")
    };

    private static string BuildSolution(ScriptAssemblies graph)
    {
        var entries = new StringBuilder();
        var configs = new StringBuilder();
        foreach (var d in graph.Definitions)
        {
            string id = (d.Id != Guid.Empty ? d.Id :
                new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(d.Name)).AsSpan(0, 16))).ToString("B").ToUpperInvariant();
            entries.AppendLine($"Project(\"{{9A19103F-16F7-4668-BE54-9A1E7A4F7556}}\") = \"{d.Name}\", \".blade\\ide\\{ProjectPath(d.Name)}\", \"{id}\"");
            entries.AppendLine("EndProject");
            foreach (string config in new[] { "Debug|Any CPU", "Release|Any CPU" })
            {
                configs.AppendLine($"        {id}.{config}.ActiveCfg = {config}");
                configs.AppendLine($"        {id}.{config}.Build.0 = {config}");
            }
        }
        return Solution.Insert(Solution.LastIndexOf("    EndGlobalSection", StringComparison.Ordinal), configs.ToString())
            .Insert(Solution.IndexOf("\nGlobal", StringComparison.Ordinal) + 1, entries.ToString());
    }

    internal static void WriteProjects(string root, string directory, IEnumerable<string> sources,
        ScriptAssemblies graph, bool includeEditor, string? referencesPath = null)
    {
        bool ide = referencesPath != null;
        var groups = sources.Where(IsAuthoredSource).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .ToLookup(graph.Owner);
        RequirePlainPath(Path.Combine(directory, "Assemblies"));
        foreach (var d in graph.Definitions.Where(d => includeEditor || !d.EditorOnly))
            Write(d.Name, d.EditorOnly, d);
        Write(ProjectName, false, null);
        if (includeEditor) Write(EditorProjectName, true, null);

        void Write(string name, bool editor, ScriptDefinition? definition)
        {
            string path = Path.Combine(directory, ProjectPath(name));
            string folder = Path.GetDirectoryName(path)!;
            RequirePlainPath(folder);
            string? prior = ReadGenerated(path, ProjectMarker);
            Directory.CreateDirectory(folder);
            string Relative(string full) => ide ? Path.GetRelativePath(folder, full) : full;
            var references = References.Concat(editor ? EditorReferences : []).Select(reference =>
                (reference.Name, ide ? Relative(Path.Combine(referencesPath!, reference.Name + ".dll")) : reference.Path));
            var plugins = graph.Plugins.Where(p => editor || !p.EditorOnly).ToArray();
            var settings = definition?.Settings;
            var project = DefineProject(groups[name].Select(source =>
                    (Relative(Path.Combine(root, source)), ide ? source : null)), references, editor,
                plugins: plugins.Where(p => p.Managed && (settings?.OverrideReferences != true ||
                        settings.PrecompiledReferences.Contains(Path.GetFileName(p.FullPath), StringComparer.OrdinalIgnoreCase)))
                    .Select(p => (p.Name, Relative(p.FullPath))),
                nativePlugins: definition == null ? plugins.Where(p => !p.Managed).Select(p => Relative(p.FullPath)) : null,
                packageSources: ide && name == EditorProjectName ? SourcePackages.Files(SourcePackages.Roots(root))
                    .Where(source => IsPackageSource(source.RelativePath))
                    .Select(source => (Relative(source.FullPath), (string?)source.RelativePath)) : null);
            var properties = project.Root!.Element("PropertyGroup")!;
            properties.SetElementValue("AssemblyName", name);
            properties.SetElementValue("DisableTransitiveProjectReferences", "true");
            project.Root.Add(new XElement("ItemGroup", graph.Dependencies(definition, editor).Select(dependency =>
                new XElement("ProjectReference",
                    new XAttribute("Include", Escape(Relative(Path.Combine(directory, ProjectPath(dependency.Name))))),
                    dependency.Reference ? null : new XElement("ReferenceOutputAssembly", "false")))));
            WriteIfChanged(path, prior, project.ToString() + Environment.NewLine);
        }
    }
}
