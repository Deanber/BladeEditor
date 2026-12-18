using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using BladeEngine;
using BladeEngine.App;

namespace BladeEditor.Projects;

internal static class PlayerBuild
{
    private static string SdkRoot => Path.Combine(AppContext.BaseDirectory, "SDK");
    private static string SdkConfigDirectory => Path.Combine(SdkRoot, "lib", "cmake", "BladeEngine");

    internal static string[] Configurations() => new[] { "Release", "Debug", "RelWithDebInfo", "MinSizeRel" }
        .Where(configuration => HasConfiguration("Runtime", configuration) && HasConfiguration("Rendering", configuration))
        .ToArray();

    internal static Task<string> PackageAsync(string manifest, string packageParent, string configuration,
        IProgress<string> log, CancellationToken cancellation) =>
        PackageSelectionAsync(manifest, packageParent, configuration, log, cancellation, null);

    internal static async Task<string> PackageSelectionAsync(string manifest, string packageParent, string configuration,
        IProgress<string> log, CancellationToken cancellation, BuildSelection? selection)
    {
        if (!Configurations().Contains(configuration))
            throw new InvalidOperationException($"The bundled Player SDK does not contain the {configuration} configuration.");

        string root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        string output = Path.GetFullPath(packageParent);
        string fromAssets = Path.GetRelativePath(Path.Combine(root, "Assets"), output);
        if (!Path.IsPathRooted(fromAssets) && fromAssets != ".." &&
            !fromAssets.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Choose a package folder outside the project's Assets directory.");

        cancellation.ThrowIfCancellationRequested();
        var project = EditorProject.Open(manifest);
        if (selection == null && (project.StartupPage != Guid.Empty || project.StartupScene != Guid.Empty ||
            BuildSelection.IsConfigured(project)))
            selection = BuildSelection.Load(project);
        var content = selection == null ? null : new WindowsBuildAssets(project, selection, cancellation);
        bool sceneViewer = selection is { UseProjectPlayer: false } && project.ManagedPlayer == null;
        using var protection = new PlayerPackage(project, sceneViewer);
        string destination = Path.Combine(output, $"Windows-x64-{configuration}-{Guid.NewGuid():N}");
        string staged = ProjectFiles.TemporaryPath(output);
        string package = ProjectFiles.TemporaryPath(Path.Combine(root, ".blade"));
        Directory.CreateDirectory(package);
        try
        {
            string executable;
            if (project.StartupPage != Guid.Empty)
            {
                content!.Deploy(project, package, cancellation);
                executable = await PackagePageAsync(project, package, configuration, log, cancellation).ConfigureAwait(false);
            }
            else
            {
                executable = sceneViewer
                    ? await PackageSceneHostAsync(project, package, configuration, log, cancellation).ConfigureAwait(false)
                    : await BuildPayloadAsync(project, package, configuration, log, cancellation, content != null).ConfigureAwait(false);
                if (content != null)
                {
                    content.Deploy(project, package, cancellation);
                    string app = Path.Combine(package, "BladeEngine.App.dll");
                    if (Directory.Exists(Path.Combine(package, "Pages")) && !File.Exists(app))
                        File.Copy(Path.Combine(SdkRoot, "bin", configuration, "BladeEngine.App.dll"), app);
                }
                else DeployScenes(project, package, cancellation);
            }
            if (content?.Images.Count > 0)
                PlayerMaterialTextureCooker.Cook(root, package, log, cancellation, content.Images);
            cancellation.ThrowIfCancellationRequested();
            DeployNativeModules(root, package, log);
            Directory.CreateDirectory(staged);
            protection.Seal(executable, staged, log, cancellation, content == null ? null : content.Include);
            cancellation.ThrowIfCancellationRequested();
            Directory.Move(staged, destination);
            return Path.Combine(destination, Path.GetFileName(executable));
        }
        finally
        {
            try { if (Directory.Exists(package)) Directory.Delete(package, recursive: true); }
            finally { if (Directory.Exists(staged)) Directory.Delete(staged, recursive: true); }
        }
    }

    private static void DeployScenes(EditorProject project, string package, CancellationToken cancellation)
    {
        // The native CMake layout only deploys special folders. Keep scene GUIDs and the
        // project-relative layout for project-owned hosts that resolve the startup manifest.
        Copy(project.ManifestPath, Path.GetFileName(project.ManifestPath));
        foreach (var asset in project.Assets.Items)
        {
            cancellation.ThrowIfCancellationRequested();
            if (asset.Kind is not (AssetKind.Scene or AssetKind.Prefab or AssetKind.Material) ||
                ProjectAssetRules.IsEditorOnly(asset.RelativePath) || ProjectAssetRules.IsStreamingAsset(asset.RelativePath)) continue;
            Copy(asset.FullPath, asset.RelativePath);
            if (File.Exists(asset.FullPath + ".meta")) Copy(asset.FullPath + ".meta", asset.RelativePath + ".meta");
        }

        void Copy(string source, string relative)
        {
            string target = Path.Combine(package, relative);
            if (File.Exists(target)) return;
            if (ProjectFiles.IsLink(source)) throw new InvalidDataException("Cannot deploy a linked scene file.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }
    }

    private static async Task<string> PackageSceneHostAsync(EditorProject project, string package, string configuration,
        IProgress<string> log, CancellationToken cancellation)
    {
        log.Report("Building the Windows scene viewer. Project scripts and physics are not executed.");
        string sdk = Path.Combine(SdkRoot, "bin", configuration);
        foreach (string name in new[] { "BladeEngine.Runtime.dll", "BladeEngine.Rendering.dll", "dxcompiler.dll", "dxil.dll" })
            File.Copy(Path.Combine(sdk, name), Path.Combine(package, name));
        foreach (string name in new[] { "BladePlayer.exe", "BladePlayer.dll", "BladePlayer.runtimeconfig.json", "BladePlayer.deps.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(package, name));
        foreach (var reference in ScriptIdeWorkspace.References)
            File.Copy(reference.Path, Path.Combine(package, Path.GetFileName(reference.Path)));
        await RunCMakeAsync(project.RootDirectory, log, cancellation, "-E", "copy_directory",
            Path.Combine(SdkRoot, "licenses"), Path.Combine(package, "licenses")).ConfigureAwait(false);
        return Path.Combine(package, "BladePlayer.exe");
    }

    private static async Task<string> BuildPayloadAsync(EditorProject project, string package, string configuration,
        IProgress<string> log, CancellationToken cancellation, bool selected)
    {
        string root = project.RootDirectory;
        string build = Path.Combine(root, ".blade", "player-build");
        Directory.CreateDirectory(build);
        using var buildLock = new FileStream(Path.Combine(build, "build.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        if (project.ManagedPlayer is { } player)
        {
            // A managed desktop host owns its window and packages its project settings.
            // Never seed the native sample into a managed Player source folder.
            string source = Path.Combine(root, "Player", player);
            if (!File.Exists(source)) throw new FileNotFoundException("Missing managed Player project.", source);
            await PublishManagedAsync(project, source, package, configuration, log, cancellation).ConfigureAwait(false);
            string managedExe = Path.Combine(package, Path.ChangeExtension(player, ".exe"));
            if (!File.Exists(managedExe))
                throw new IOException($"Expected the managed Player to publish {managedExe}.");
            return managedExe;
        }
        ProjectPlayerGenerator.CreateFromManifest(project.ManifestPath);

        log.Report("Configuring native Windows x64 Player (C++). Managed scripting backend does not apply.");
        await RunCMakeAsync(root, log, cancellation, "-S", Path.Combine(root, "Player"), "-B", build, "-A", "x64",
            "-DCMAKE_INTERPROCEDURAL_OPTIMIZATION_RELEASE=ON", "-DCMAKE_INTERPROCEDURAL_OPTIMIZATION_MINSIZEREL=ON",
            $"-DCMAKE_PREFIX_PATH={SdkRoot}", $"-DBladeEngine_DIR={SdkConfigDirectory}").ConfigureAwait(false);
        log.Report($"Building {configuration}…");
        await RunCMakeAsync(root, log, cancellation, "--build", build, "--config", configuration, "--parallel").ConfigureAwait(false);
        log.Report("Packaging Player and runtime dependencies…");
        await RunCMakeAsync(root, log, cancellation, "--install", build, "--config", configuration, "--prefix", package)
            .ConfigureAwait(false);

        string executable = Path.Combine(package, "BladePlayer.exe");
        if (!File.Exists(executable))
            throw new IOException($"CMake did not install BladePlayer.exe in {package}.");
        string appRuntime = Path.Combine(package, "BladeEngine.App.dll");
        if (!selected && HasConfiguration("App", configuration) && !File.Exists(appRuntime))
        {
            // Existing project-owned Player templates may predate Page deployment.
            string deploy = Path.Combine(AppContext.BaseDirectory, "ProjectTemplates", "Player", "DeployAssets.cmake");
            await RunCMakeAsync(root, log, cancellation, $"-DBLADE_PROJECT_ASSETS_DIRECTORY={Path.Combine(root, "Assets")}",
                $"-DBLADE_PLAYER_DATA_DIRECTORY={package}", "-DBLADE_DEPLOY_PAGES_ONLY=ON", "-P", deploy).ConfigureAwait(false);
            File.Copy(Path.Combine(SdkRoot, "bin", configuration, "BladeEngine.App.dll"), appRuntime);
        }
        if (selected) return executable;
        log.Report("Cooking ordinary material textures…");
        int textures = PlayerMaterialTextureCooker.Cook(root, package, log, cancellation);
        log.Report($"Cooked {textures} material texture(s).");
        return executable;
    }

    // Preserve package-relative paths so the Editor and Player use identical
    // configuration and the module can locate its own assets and dependencies.
    private static void DeployNativeModules(string root, string package, IProgress<string> log)
    {
        var modules = ProjectPipelineModules.ReadAll(root);
        void Copy(string file)
        {
            if (ProjectFiles.IsLink(file)) throw new InvalidDataException($"Cannot deploy linked pipeline file '{file}'.");
            string target = Path.Combine(package, Path.GetRelativePath(root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        foreach (string name in new[] { ProjectPipelineModules.Settings, ProjectPipelineModules.NativeSettings })
        {
            string settings = Path.Combine(root, name);
            if (File.Exists(settings)) Copy(settings);
        }
        if (modules.Count == 0) return;
        foreach (var directory in modules.Values.Select(p => Path.GetDirectoryName(p)!).Distinct(ProjectFiles.PathComparer))
        {
            foreach (var file in Directory.EnumerateFiles(directory)) Copy(file);
        }
        log.Report($"Deployed {modules.Count} project native module(s).");
    }

    private static async Task<string> PackagePageAsync(EditorProject project, string package, string configuration,
        IProgress<string> log, CancellationToken cancellation)
    {
        string sdkBin = Path.Combine(SdkRoot, "bin", configuration);
        var page = project.Assets.LoadPage(project.StartupPage);
        string[] binaries = ["BladeEngine.App.dll", "dxcompiler.dll", "dxil.dll"];
        if (binaries.Any(name => !File.Exists(Path.Combine(sdkBin, name))) ||
            (!page.HasScripts && !File.Exists(Path.Combine(sdkBin, "BladeApp.exe"))))
            throw new InvalidOperationException($"The bundled {configuration} SDK is missing required App binaries.");

        IReadOnlyList<string> backends = ProjectGraphicsApis.Read(project.RootDirectory) ?? ProjectGraphicsApis.Available;
        log.Report($"Packaging startup Page '{page.Title}'…");
        cancellation.ThrowIfCancellationRequested();
        await RunCMakeAsync(project.RootDirectory, log, cancellation, "-E", "copy_directory",
            Path.Combine(SdkRoot, "licenses"), Path.Combine(package, "licenses")).ConfigureAwait(false);
        foreach (string name in binaries)
            File.Copy(Path.Combine(sdkBin, name), Path.Combine(package, name));
        cancellation.ThrowIfCancellationRequested();
        string executable = Path.Combine(package, "BladeApp.exe");
        string startup = Path.Combine(package, "Startup.page");
        if (page.HasScripts)
        {
            string path = Path.GetRelativePath(project.Assets.AssetsDirectory,
                project.Assets.Find(project.StartupPage)!.FullPath).Replace('\\', '/');
            var deployed = AppPage.LoadAsset(path, AssetFiles.ForPlayer(package));
            string build = Path.Combine(project.RootDirectory, ".blade", "app-build", Guid.NewGuid().ToString("N"));
            try { await BuildScriptedAppAsync(project, deployed, package, build, configuration, log, cancellation).ConfigureAwait(false); }
            finally { if (Directory.Exists(build)) Directory.Delete(build, recursive: true); }
            ProjectFiles.WriteJson(startup, new { path, backends });
        }
        else
        {
            ProjectFiles.Write(startup, stream => WriteStartupPage(stream, page, backends));
            File.Copy(Path.Combine(sdkBin, "BladeApp.exe"), executable);
        }
        return executable;
    }

    private static Task PublishManagedAsync(EditorProject project, string source, string package, string configuration,
        IProgress<string> log, CancellationToken cancellation)
    {
        bool aot = project.Settings.ScriptingBackend == PlayerScriptingBackend.AOT;
        log.Report($"Publishing {Path.GetFileName(source)} with {(aot ? "Native AOT (win-x64)" : "JIT")}…");
        string[] backend = aot ? ["--runtime", "win-x64", "--self-contained", "true", "-p:PublishAot=true"]
            : ["--no-self-contained", "-p:PublishAot=false", "-p:PublishReadyToRun=false"];
        return RunToolAsync("dotnet.exe", project.RootDirectory, log, cancellation,
            ["publish", source, $"-p:BladeEditorDirectory={Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)}",
             "--configuration", configuration == "Debug" ? "Debug" : "Release", "-p:DebugType=none",
             "-p:DebugSymbols=false", .. backend, "--output", package, "--nologo"]);
    }

    private static async Task BuildScriptedAppAsync(EditorProject project, AppPage page, string package, string build,
        string configuration, IProgress<string> log, CancellationToken cancellation)
    {
        log.Report($"Building App launcher and project scripts ({project.Settings.ScriptingBackend})…");
        bool aot = project.Settings.ScriptingBackend == PlayerScriptingBackend.AOT;
        string launcher = Directory.CreateDirectory(Path.Combine(build, "Launcher")).FullName;
        string scriptsProject = Path.Combine(build, "BladeProject.Scripts.csproj");
        var graph = ScriptAssemblies.Load(project.RootDirectory);
        var plugins = graph.Plugins.Where(plugin => !plugin.EditorOnly).ToArray();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "BladeApp", "BladeEngine.App", "BladeEngine.Runtime", "BladeEngine.Rendering", "dxcompiler", "dxil" };
        foreach (var plugin in plugins)
            if (reserved.Contains(plugin.Name) || reserved.Contains(Path.GetFileNameWithoutExtension(plugin.FullPath)))
                throw new InvalidDataException($"Plugin '{plugin.RelativePath}' conflicts with an engine or App binary.");
        ScriptIdeWorkspace.WriteProjects(project.RootDirectory, build,
            ScriptIdeWorkspace.ListSources(project).Select(source => source.RelativePath), graph, includeEditor: false);

        string appProject = Path.Combine(launcher, "BladeApp.csproj");
        string program = Path.Combine(launcher, "Program.cs");
        var app = ScriptIdeWorkspace.DefineProject([("Program.cs", null)], ScriptIdeWorkspace.References,
            runtimeProject: aot ? null : scriptsProject);
        var properties = app.Root!.Element("PropertyGroup")!;
        properties.SetElementValue("AssemblyName", "BladeApp");
        properties.SetElementValue("OutputType", "WinExe");
        properties.SetElementValue("PlatformTarget", "x64");
        foreach (var reference in app.Descendants("Reference")) reference.SetElementValue("Private", "true");
        if (!aot)
        {
            File.WriteAllText(program, "return await BladeEngine.App.AppPageRuntime.RunPackageAsync(args);");
            app.Save(appProject);
        }

        // Validate the same script binaries that are shipped (JIT) or statically linked (AOT).
        string config = Path.Combine(build, "scripts.config");
        File.WriteAllText(config, "<configuration><packageSources><clear /></packageSources></configuration>");
        string output = Path.Combine(build, "bin");
        await RunToolAsync("dotnet.exe", build, log, cancellation, "build", aot ? scriptsProject : appProject, "--configuration",
            configuration == "Debug" ? "Debug" : "Release", "--output", output, "--configfile", config,
            "-p:DebugType=none", "-p:DebugSymbols=false", "--nologo", "--verbosity", "minimal").ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        string assembly = Path.Combine(output, "BladeProject.Scripts.dll");
        ProjectFiles.WriteJson(Path.ChangeExtension(assembly, ".plugins.json"), graph.RuntimeManifest);
        using (var scripts = ProjectScriptAssembly.Load(assembly))
            AppPageRuntime.ValidateScripts(page, scripts);

        if (aot)
        {
            // Page callbacks are discovered by name, including types that no other code references.
            var libraries = graph.RuntimeManifest.Prepend("BladeProject.Scripts.dll").Select(file =>
            {
                string path = Path.Combine(output, file);
                return (Name: System.Reflection.AssemblyName.GetAssemblyName(path).Name!, Path: path);
            }).ToArray();
            app.Root.Add(new XElement("ItemGroup", libraries.Select(lib => new XElement("Reference",
                    new XAttribute("Include", ScriptIdeWorkspace.Escape(lib.Name)), new XElement("HintPath", ScriptIdeWorkspace.Escape(lib.Path)))),
                // Built-in component registration scans constructors and private UI fields at startup.
                libraries.Select(lib => lib.Name).Concat(["BladeEngine.World", "BladeEngine.UI"])
                    .Select(name => new XElement("TrimmerRootAssembly", new XAttribute("Include", ScriptIdeWorkspace.Escape(name))))));
            string names = JsonSerializer.Serialize(libraries.Select(lib => lib.Name));
            File.WriteAllText(program, $"return await BladeEngine.App.AppPageRuntime.RunCompiledPackageAsync(args, {names});");
            app.Save(appProject);
            string native = Path.Combine(build, "native");
            await PublishManagedAsync(project, appProject, native, configuration, log, cancellation).ConfigureAwait(false);
            File.Copy(Path.Combine(native, "BladeApp.exe"), Path.Combine(package, "BladeApp.exe"));
            foreach (var plugin in plugins.Where(p => !p.Managed))
                File.Copy(plugin.FullPath, Path.Combine(package, Path.GetFileName(plugin.FullPath)));
            return;
        }
        string[] appFiles = ["BladeApp.dll", "BladeApp.deps.json", "BladeApp.runtimeconfig.json",
            "BladeProject.Scripts.dll", "BladeProject.Scripts.deps.json", "BladeProject.Scripts.plugins.json", "BladeApp.exe"];
        foreach (string name in ScriptIdeWorkspace.References.Select(reference => Path.GetFileName(reference.Path))
            .Concat(plugins.Select(plugin => Path.GetFileName(plugin.FullPath))).Concat(graph.RuntimeLibraries).Concat(appFiles))
        {
            cancellation.ThrowIfCancellationRequested();
            File.Copy(Path.Combine(output, name), Path.Combine(package, name));
        }
    }

    private static void WriteStartupPage(Stream stream, AppPage page, IReadOnlyList<string> backends)
    {
        using var writer = new BinaryWriter(stream);
        writer.Write(0x32475042u); // BPG2, read by the native App launcher.
        writer.Write(page.Width);
        writer.Write(page.Height);
        WriteText(page.Title);
        writer.Write(backends.Count);
        foreach (string backend in backends) WriteText(backend);
        writer.Write(page.Elements.Length);
        foreach (var element in page.Elements)
        {
            bool button = element.Kind == AppPageElementKind.Button;
            writer.Write(button ? 1u : 0u);
            WriteText(element.Text);
            WriteText(button ? element.Action! : "");
            var transform = element.Transform ?? AppTransform2D.Identity;
            writer.Write(transform.X);
            writer.Write(transform.Y);
            writer.Write(transform.RotationDegrees);
            writer.Write(transform.ScaleX);
            writer.Write(transform.ScaleY);
            writer.Write(transform.OriginX);
            writer.Write(transform.OriginY);
        }

        void WriteText(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
    }

    private static bool HasConfiguration(string module, string configuration) => File.Exists(Path.Combine(SdkConfigDirectory,
        $"BladeEngine{module}Targets-{configuration.ToLowerInvariant()}.cmake"));

    private static Task RunCMakeAsync(string root, IProgress<string> log, CancellationToken cancellation,
        params string[] arguments) => RunToolAsync("cmake.exe", root, log, cancellation, arguments);

    internal static async Task RunToolAsync(string tool, string root, IProgress<string> log, CancellationToken cancellation,
        params string[] arguments)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(tool)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try { if (!process.Start()) throw new InvalidOperationException($"Could not start {tool}."); }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            throw new InvalidOperationException(tool == "dotnet.exe"
                ? "dotnet was not found in PATH. Install a .NET SDK that can build .NET 9 projects."
                : "CMake was not found in PATH. Install CMake and the Visual Studio C++ x64 tools.", error);
        }

        Task stdout = ReadLinesAsync(process.StandardOutput, log);
        Task stderr = ReadLinesAsync(process.StandardError, log);
        try { await process.WaitForExitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        finally { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); }
        if (process.ExitCode != 0) throw new InvalidOperationException($"{tool} exited with code {process.ExitCode}. See the build log.");
    }

    private static async Task ReadLinesAsync(StreamReader stream, IProgress<string> log)
    {
        while (await stream.ReadLineAsync().ConfigureAwait(false) is { } line)
            log.Report(line);
    }
}
