using BladeEditor.Projects;

namespace BladeEditor;

internal sealed partial class Program
{
    private (ProjectAsset Asset, InspectorFields Fields)? _assemblyView;
    private (ProjectAsset Asset, InspectorFields Fields)? _scriptSummary;

    private float DrawScriptSummary(ProjectAsset asset, float x, float y, float width)
    {
        if (asset.IsBuiltIn || asset.IsFolder || _document.Workspace.Project is not { } project) return y;
        bool script = ScriptIdeWorkspace.IsAuthoredSource(asset.RelativePath);
        if (!script && !(ProjectAssetRules.IsPlugin(asset.RelativePath) &&
                asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !ProjectAssetRules.IsStreamingAsset(asset.RelativePath))) return y;
        if (_scriptSummary is not { } view || !ReferenceEquals(view.Asset, asset))
        {
            var fields = new InspectorFields(this);
            try
            {
                var graph = ScriptAssemblies.Load(project.RootDirectory);
                if (script)
                {
                    string name = graph.Owner(asset.RelativePath);
                    if (graph.Resolve(name) is { } owner)
                        fields.Button("Assembly", name, () => _document.Workspace.Select(owner.Id));
                    else fields.ReadOnlyText("Assembly", name);
                }
                else if (graph.Plugins.FirstOrDefault(p => p.RelativePath == asset.RelativePath) is { } plugin)
                {
                    fields.Header(plugin.Managed ? "Managed Assembly" : "Native Plugin");
                    fields.ReadOnlyText("Name", plugin.Name);
                    fields.ReadOnlyText("Platform", plugin.EditorOnly ? "Editor" : "Runtime");
                    if (plugin.Managed)
                    {
                        fields.Header("Compiled References");
                        foreach (string dependency in plugin.Dependencies.Order()) fields.Message(dependency);
                    }
                }
            }
            catch (Exception error) when (ProjectFiles.IsOperationError(error)) { fields.Message(error.Message); }
            _scriptSummary = view = (asset, fields);
        }
        return DrawFieldRows(view.Fields, x, y, width, 0) + 4;
    }

    private void DrawAssemblyInspector(ProjectAsset asset, float x, float y, float width, int offset)
    {
        if (_assemblyView is not { } view || view.Asset != asset)
        {
            var fields = new InspectorFields(this);
            fields.Header("Assembly Definition");
            fields.ReadOnlyText("Path", asset.RelativePath);
            try { ConfigureAssemblyFields(fields, asset); }
            catch (Exception error) when (ProjectFiles.IsOperationError(error))
            {
                fields.Message(error.Message);
                fields.Button("Assets", "Refresh", _document.Workspace.RefreshAssets);
            }
            _assemblyView = view = (asset, fields);
        }
        DrawFieldRows(view.Fields, x, y, width, offset, scrollPanel: "inspector");
    }

    private void ConfigureAssemblyFields(InspectorFields fields, ProjectAsset asset)
    {
        var workspace = _document.Workspace;
        var project = workspace.Project!;
        var definitions = ScriptAssemblies.Read(project.RootDirectory);
        var plugins = ScriptIdeWorkspace.ListPlugins(project.RootDirectory);
        var current = definitions.Single(d => d.Id == asset.Id);
        var settings = current.Settings;
        var others = definitions.Where(d => d.Id != current.Id).OrderBy(d => d.Name).ToArray();
        var errorText = "";
        Populate();

        void Change(AssemblySettings next)
        {
            settings = next;
            Populate();
        }

        void Populate()
        {
            fields.Clear();
            fields.Header("Assembly Definition");
            fields.ReadOnlyText("Path", asset.RelativePath);
            fields.Text("Name", () => settings.Name, value =>
            {
                Change(settings with { Name = value.Trim() });
                return true;
            }, "Assembly name");
            var draft = current with { Settings = settings };
            if (ProjectAssetRules.IsEditorOnly(asset.RelativePath)) fields.ReadOnlyText("Platform", "Editor folder");
            else fields.Toggle("Editor Only", () => draft.EditorOnly, on =>
                Change(settings with { IncludePlatforms = on ? ["Editor"] : [] }));
            fields.Toggle("Auto Referenced", () => settings.AutoReferenced, on => Change(settings with { AutoReferenced = on }));

            fields.Header("Assembly References");
            foreach (string key in settings.References)
            {
                var target = definitions.FirstOrDefault(d => d.Matches(key));
                fields.Button("Remove", target?.Name ?? $"Missing · {key}", () =>
                    Change(settings with { References = settings.References.Where(r => r != key).ToArray() }));
            }
            var choices = others.Where(d => (draft.EditorOnly || !d.EditorOnly) &&
                !settings.References.Any(d.Matches) && !DependsOnCurrent(d, new HashSet<Guid>())).ToArray();
            if (choices.Length != 0)
                fields.AddChoice("Add Reference", choices.Select(d => d.Name).ToArray(), () => "Select assembly…",
                    name => Add(choices.First(d => d.Name == name)),
                    dropped => choices.FirstOrDefault(d => d.Id == dropped.Id) is { } target ? () => Add(target) : null);
            else fields.Message("No more compatible assemblies.");
            void Add(ScriptDefinition d) => Change(settings with { References = [.. settings.References, d.Reference] });

            fields.Header("Managed Plugins");
            fields.Toggle("Override References", () => settings.OverrideReferences,
                on => Change(settings with { OverrideReferences = on }));
            if (settings.OverrideReferences)
            {
                var files = plugins.Where(p => p.Managed && (draft.EditorOnly || !p.EditorOnly))
                    .Select(p => Path.GetFileName(p.FullPath)).ToArray();
                foreach (string file in files.Union(settings.PrecompiledReferences, StringComparer.OrdinalIgnoreCase))
                {
                    bool selected = settings.PrecompiledReferences.Contains(file, StringComparer.OrdinalIgnoreCase);
                    fields.Toggle(files.Contains(file, StringComparer.OrdinalIgnoreCase) ? file : $"Missing · {file}",
                        () => selected, on => Change(settings with
                        {
                            PrecompiledReferences = on ? [.. settings.PrecompiledReferences, file] :
                                settings.PrecompiledReferences.Where(r => !StringComparer.OrdinalIgnoreCase.Equals(r, file)).ToArray()
                        }));
                }
            }
            else fields.Message("All compatible managed plugins.");

            fields.Header("Referenced By");
            if (settings.AutoReferenced)
            {
                if (!draft.EditorOnly) fields.Message(ScriptAssemblies.Runtime);
                fields.Message(ScriptAssemblies.Editor);
            }
            foreach (var d in others.Where(d => d.Settings.References.Any(current.Matches))) fields.Message(d.Name);
            try
            {
                _ = new ScriptAssemblies([.. others, draft], plugins);
                errorText = "";
            }
            catch (Exception error) when (ProjectFiles.IsOperationError(error)) { errorText = error.Message; }
            if (errorText.Length > 0)
            {
                fields.Message(errorText);
                fields.Button("Diagnosis", "Show in Console", () => Log(errorText));
            }
            else fields.Button("Changes", "Apply", () =>
            {
                if (!CanEditProjectAssets || workspace.Project != project || workspace.Selection != asset) return;
                project.Assets.SaveAssemblyDefinition(current, settings);
                workspace.RefreshAssets();
                if (!workspace.EditingPrefab) CompileScripts(refreshAssets: false);
            });
            fields.Button("", "Revert", () => _assemblyView = null);
            fields.Button("Asset", "Rename File…", () => { if (CanEditProjectAssets) RenameProjectAsset(asset); });
            fields.Button("", "Move to Trash…", () => { if (CanEditProjectAssets) DeleteProjectAsset(asset); });
        }

        bool DependsOnCurrent(ScriptDefinition d, HashSet<Guid> visited) => visited.Add(d.Id) &&
            d.Settings.References.Any(key => current.Matches(key) ||
                others.FirstOrDefault(candidate => candidate.Matches(key)) is { } target && DependsOnCurrent(target, visited));
    }
}
