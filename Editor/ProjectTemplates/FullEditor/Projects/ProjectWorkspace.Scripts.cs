using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    private sealed record ScriptBuild(ProjectScriptAssembly Assembly, string Path, string Fingerprint,
        IReadOnlyDictionary<Guid, IReadOnlyList<SceneComponentRegistration>> Components);
    private ScriptBuild? _scripts;
    private Assembly[] _scriptEditorAssemblies = [];
    private IDisposable? _scriptMenuLease;
    private Guid? _pendingScriptScene;
    private CancellationTokenSource? _scriptCompilation;
    private int _scriptEpoch;

    internal bool IsCompilingScripts => _scriptCompilation != null;
    internal bool ReloadPending { get; private set; }

    private bool DeferReload(Action<string>? log)
    {
        if (!EditorApplication.IsReloadAssembliesLocked) return false;
        ReloadPending = true;
        log?.Invoke("Assembly reload locked. Compilation queued until unlock.");
        return true;
    }
    internal Func<IReadOnlyList<Assembly>, IDisposable?>? RegisterEditorMenus { get; set; }
    internal bool StartupSceneNeedsCompilation => _pendingScriptScene.HasValue;
    internal string? ScriptAssemblyPath => _scripts?.Path;
    internal IEnumerable<string> PageScriptNames => _scripts?.Assembly.Components
        .Where(entry => typeof(MonoBehaviour).IsAssignableFrom(entry.ComponentType))
        .Select(entry => entry.ComponentType.FullName!).Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>();
    internal bool NeedsScriptCompilation
    {
        get
        {
            if (Project is not { } project) return false;
            try
            {
                string? fingerprint = CurrentFingerprint(project);
                return fingerprint != _scripts?.Fingerprint;
            }
            catch (Exception error) when (ProjectFiles.IsOperationError(error)) { return true; }
        }
    }

    internal IReadOnlyList<SceneComponentRegistration> GetScriptComponents(Guid asset) =>
        _scripts?.Components.GetValueOrDefault(asset) ?? [];

    /// <summary>Build project C# sources separately, then replace component registrations and scene instances together.</summary>
    internal async Task<bool> CompileScriptsAsync(Action<string>? log = null, CancellationToken cancellationToken = default,
        bool refreshAssets = true)
    {
        var project = RequireProject();
        if (IsCompilingScripts) throw new InvalidOperationException("Project scripts are already compiling.");
        RequireMainStage();
        cancellationToken.ThrowIfCancellationRequested();
        if (DeferReload(log)) return false;
        ReloadPending = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _scriptCompilation = cancellation;
        int epoch = _scriptEpoch;
        ProjectScriptAssembly? candidate = null;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (refreshAssets) project.Assets.Refresh(cancellation.Token);
            var sources = Sources(project);
            // Snapshot the exact inputs sent to the compiler. Directory walks
            // and hashing must not stall the editor's event loop.
            var (graph, fingerprint) = await Task.Run(() =>
            {
                var assemblies = ScriptAssemblies.Load(project.RootDirectory);
                return (assemblies, Fingerprint(sources.Select(s => (s.RelativePath, s.FullPath)), assemblies));
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            string buildDirectory = System.IO.Path.Combine(project.RootDirectory, ".blade", "scripts",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(buildDirectory);
            string editorProjectPath = System.IO.Path.Combine(buildDirectory, "Editor", ScriptIdeWorkspace.EditorProjectName + ".csproj");
            ScriptIdeWorkspace.WriteProjects(project.RootDirectory, buildDirectory, sources.Select(s => s.RelativePath), graph, includeEditor: true);
            string config = System.IO.Path.Combine(buildDirectory, "NuGet.Config");
            File.WriteAllText(config, "<configuration><packageSources><clear /></packageSources></configuration>", new UTF8Encoding(false));
            string output = System.IO.Path.Combine(buildDirectory, "bin");
            var start = new ProcessStartInfo("dotnet") { WorkingDirectory = buildDirectory, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            foreach (string argument in new[] { "build", editorProjectPath, "--configuration", "Release", "--output", output,
                         "--configfile", config, "--nologo", "--verbosity", "minimal" }) start.ArgumentList.Add(argument);
            start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
            start.Environment["DOTNET_NOLOGO"] = "1";
            log?.Invoke($"Compiling {sources.Count} C# project source file(s). Build log: {buildDirectory}");
            using var process = Process.Start(start) ?? throw new IOException("Could not start the project script compiler.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(cancellation.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                throw;
            }
            string diagnostics = await stdout + await stderr;
            File.WriteAllText(System.IO.Path.Combine(buildDirectory, "build.log"), diagnostics, new UTF8Encoding(false));
            foreach (string line in diagnostics.Split('\n', StringSplitOptions.RemoveEmptyEntries)) log?.Invoke(line.TrimEnd('\r'));
            if (process.ExitCode != 0) return false;
            var startup = _pendingScriptScene is { } id ? project.Assets.RequireScene(id) : null;
            var (prepared, currentFingerprint) = await Task.Run(() =>
            {
                // The file may have changed during compilation. Read it again
                // before applying components, without touching the live world.
                var scene = startup == null ? null : project.Assets.PrepareScene(startup);
                return (scene, CurrentFingerprint(project));
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (epoch != _scriptEpoch || Project != project)
                throw new OperationCanceledException("The project was closed or changed while scripts compiled.", cancellation.Token);
            if (DeferReload(log)) return false;
            if (currentFingerprint != fingerprint)
                throw new InvalidOperationException("C# sources, assembly definitions or plugins changed during compilation. Compile again.");
            string assemblyPath = System.IO.Path.Combine(output, "BladeProject.Scripts.dll");
            File.WriteAllText(System.IO.Path.ChangeExtension(assemblyPath, ".plugins.json"),
                JsonSerializer.Serialize(graph.RuntimeManifest), new UTF8Encoding(false));
            // Constructors and codecs run synchronously below and must see this project's asset roots.
            using var contentScope = _scene.Scene.World!.EnterScope();
            candidate = ProjectScriptAssembly.Load(assemblyPath);
            var editorAssemblies = graph.Definitions.Where(d => d.EditorOnly).Select(d => d.Name)
                .Append(ScriptIdeWorkspace.EditorProjectName)
                .Select(name => candidate.LoadCompanion(System.IO.Path.Combine(output, name + ".dll"))).ToArray();
            // Capture after the asynchronous build, preserving edits made while the compiler was working.
            using var snapshot = new MemoryStream();
            if (!_pendingScriptScene.HasValue) SceneTransfer.Write(snapshot, _scene.Scene);
            if (DeferReload(log)) return false;
            int selected = _scene.Selection == null ? -1 : _scene.Scene.Objects.ToList().IndexOf(_scene.Selection);
            var previous = _scripts;
            var previousEditorAssemblies = _scriptEditorAssemblies;
            previous?.Assembly.Unregister();
            Scene? replacement = null;
            IDisposable? candidateMenus = null;
            bool replacedMenus = false;
            try
            {
                candidate.Register();
                if (_pendingScriptScene is { } pending)
                    replacement = prepared?.Id == pending ? prepared.Load() : project.Assets.LoadScene(pending);
                else
                {
                    replacement = new Scene { Name = _scene.Scene.Name };
                    snapshot.Position = 0;
                    SceneTransfer.Read(snapshot, replacement);
                }
                var components = new Dictionary<Guid, IReadOnlyList<SceneComponentRegistration>>();
                var byAssembly = sources.ToLookup(source => graph.Owner(source.RelativePath));
                foreach (string file in graph.RuntimeLibraries.Prepend("BladeProject.Scripts.dll"))
                {
                    string name = System.IO.Path.GetFileNameWithoutExtension(file);
                    var registrations = candidate.Components.Where(c => c.ComponentType.Assembly.GetName().Name == name).ToArray();
                    foreach (var pair in BuildComponentMap(byAssembly[name].ToArray(), registrations, System.IO.Path.Combine(output, file)))
                        components.Add(pair.Key, pair.Value);
                }
                foreach (var plugin in graph.Plugins.Where(plugin => plugin.Managed && !plugin.EditorOnly))
                {
                    var asset = project.Assets.Items.Single(item => item.RelativePath == plugin.RelativePath);
                    components[asset.Id] = candidate.Components.Where(component => component.ComponentType.Assembly.GetName().Name == plugin.Name).ToArray();
                }
                var completed = new ScriptBuild(candidate, assemblyPath, fingerprint, components);
                // Release only after compilation and scene preparation succeeded.
                // This permits the new Editor assembly to register the same paths.
                replacedMenus = true;
                _scriptMenuLease?.Dispose();
                _scriptMenuLease = null;
                candidateMenus = RegisterEditorMenus?.Invoke(editorAssemblies);
                try
                {
                    _scene.ReplaceScene(replacement, (uint)selected < (uint)replacement.Objects.Count ? replacement.Objects[selected] : null,
                        preserveSelectionVersion: true);
                }
                finally
                {
                    // ReplaceScene commits ownership before running old user-code teardown/events.
                    if (ReferenceEquals(_scene.Scene, replacement))
                    {
                        _scripts = completed;
                        _scriptEditorAssemblies = editorAssemblies;
                        _scriptMenuLease = candidateMenus;
                        candidateMenus = null;
                        candidate = null;
                        previous?.Assembly.Dispose();
                    }
                }
                if (_pendingScriptScene is { } opened) { _sceneId = opened; HasUnsavedChanges = false; }
                _pendingScriptScene = null;
                ResetSceneHistory();
                RefreshMaterialBindings();
                SceneChanged?.Invoke();
                AssetsChanged?.Invoke();
                log?.Invoke($"Loaded {_scripts!.Assembly.Components.Count} project component type(s).");
                return true;
            }
            catch (Exception failure)
            {
                if (candidate != null)
                {
                    var rollbackErrors = new List<Exception>();
                    Restore(() => candidateMenus?.Dispose());
                    Restore(() => { if (replacement is { World: null }) { using var cleanup = new World(); cleanup.AddScene(replacement); } });
                    Restore(candidate.Unregister);
                    Restore(() => previous?.Assembly.Register());
                    Restore(() =>
                    {
                        if (replacedMenus && previousEditorAssemblies.Length != 0)
                            _scriptMenuLease = RegisterEditorMenus?.Invoke(previousEditorAssemblies);
                    });
                    if (rollbackErrors.Count != 0)
                        throw new AggregateException("Project script rollback could not restore every resource.", new[] { failure }.Concat(rollbackErrors));

                    void Restore(Action action)
                    {
                        try { action(); }
                        catch (Exception error) { rollbackErrors.Add(error); }
                    }
                }
                throw;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            log?.Invoke("Project scripts were not applied: " + error);
            return false;
        }
        finally
        {
            candidate?.Dispose();
            if (ReferenceEquals(_scriptCompilation, cancellation)) _scriptCompilation = null;
        }
    }

    internal void CloseScripts() => DisposeScripts();

    private void DisposeScripts()
    {
        _scriptEpoch++;
        ReloadPending = false;
        _scriptCompilation?.Cancel();
        var previous = _scripts;
        _scripts = null;
        var menus = _scriptMenuLease;
        _scriptMenuLease = null;
        _scriptEditorAssemblies = [];
        try { menus?.Dispose(); }
        finally { previous?.Assembly.Dispose(); }
    }

    private static IReadOnlyList<ProjectAsset> Sources(EditorProject project) => ScriptIdeWorkspace.AuthoredAssets(project);

    private string? CurrentFingerprint(EditorProject project)
    {
        var sources = ScriptIdeWorkspace.ListSources(project);
        var graph = ScriptAssemblies.Load(project.RootDirectory);
        return _scripts == null && sources.Length == 0 && graph.Definitions.Length == 0 && graph.Plugins.Length == 0
            ? null : Fingerprint(sources, graph);
    }

    private static string Fingerprint(IEnumerable<(string RelativePath, string FullPath)> paths, ScriptAssemblies graph)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var definition in graph.Definitions)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(definition.Path));
            hash.AppendData(definition.Id.ToByteArray());
            hash.AppendData(Encoding.UTF8.GetBytes(definition.Original));
            hash.AppendData([0]);
        }
        var sources = paths.Concat(graph.Plugins.Select(p => (p.RelativePath, p.FullPath)))
            .OrderBy(input => input.RelativePath, StringComparer.Ordinal);
        foreach (var source in sources)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(source.RelativePath));
            hash.AppendData([0]);
            hash.AppendData(File.ReadAllBytes(source.FullPath));
            hash.AppendData([0]);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IReadOnlyDictionary<Guid, IReadOnlyList<SceneComponentRegistration>> BuildComponentMap(
        IReadOnlyList<ProjectAsset> sources, IReadOnlyList<SceneComponentRegistration> components, string assemblyPath)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var byPath = sources.ToDictionary(source => System.IO.Path.GetFullPath(source.FullPath), comparer);
        var mapped = sources.ToDictionary(source => source.Id, _ => new List<SceneComponentRegistration>());
        using var image = new PEReader(File.OpenRead(assemblyPath));
        var metadata = image.GetMetadataReader();
        using var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(System.IO.Path.ChangeExtension(assemblyPath, ".pdb")));
        var symbols = provider.GetMetadataReader();
        var typeDocuments = new Guid("932e74bc-dba9-4478-8d46-0f32a7bab3d3");
        foreach (var component in components)
        {
            var documents = new HashSet<DocumentHandle>();
            var type = MetadataTokens.TypeDefinitionHandle(component.ComponentType.MetadataToken & 0x00ffffff);
            // Roslyn emits this record for empty/partial types without source sequence points.
            foreach (var custom in symbols.GetCustomDebugInformation(type))
            {
                var info = symbols.GetCustomDebugInformation(custom);
                if (symbols.GetGuid(info.Kind) != typeDocuments) continue;
                var blob = symbols.GetBlobReader(info.Value);
                while (blob.RemainingBytes != 0) documents.Add(MetadataTokens.DocumentHandle(blob.ReadCompressedInteger()));
            }
            foreach (var method in metadata.GetTypeDefinition(type).GetMethods())
            {
                var debug = symbols.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(MetadataTokens.GetRowNumber(method)));
                if (!debug.Document.IsNil) documents.Add(debug.Document);
                foreach (var point in debug.GetSequencePoints()) if (!point.Document.IsNil) documents.Add(point.Document);
            }
            bool found = false;
            foreach (var document in documents)
            {
                string path = symbols.GetString(symbols.GetDocument(document).Name);
                if (!byPath.TryGetValue(System.IO.Path.GetFullPath(path), out var source)) continue;
                var entries = mapped[source.Id];
                if (!entries.Contains(component)) entries.Add(component);
                found = true;
            }
            if (!found) throw new InvalidDataException($"Compiler symbols do not identify the source asset for '{component.ComponentType.FullName}'.");
        }
        return mapped.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<SceneComponentRegistration>)pair.Value.ToArray());
    }
}
