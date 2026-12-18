using System.Text.Json;
using BladeEngine;

namespace BladeEditor.Projects;

internal static class WebPlayerBuild
{
    // The editor captures the selection before starting the worker. Never touch live editor objects here.
    internal static string Package(string manifest, string output, BuildSelection selection,
        IProgress<string> log, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        output = Path.GetFullPath(output);
        if (ProjectFiles.Contains(Path.Combine(root, "Assets"), output))
            throw new InvalidOperationException("Choose a package folder outside the project's Assets directory.");
        var project = EditorProject.OpenCore(manifest, initializeNewProject: false, cancellation: cancellation);
        var entries = selection.Resolve(project);
        var branding = new PlayerBranding(root, project.Name, project.Settings);
        string FileName(ProjectAsset asset) => asset.Id == selection.Startup ? "index.html" : $"{asset.Id:N}.html";
        var routes = entries.Select(asset => new
        {
            id = asset.Id, path = BuildSelection.DisplayPath(asset), file = FileName(asset)
        });
        string navigation = entries.Length == 1 ? "" :
            $"""<script type="application/json" id="blade-routes">{JsonSerializer.Serialize(routes)}</script><script src="navigation.js"></script>""";

        string staged = ProjectFiles.TemporaryPath(output);
        string destination = Path.Combine(output, $"Web-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staged);
        var deployed = new HashSet<string>();
        using var compiler = new WebScriptCompiler(project, log, cancellation);
        try
        {
            if (entries.Length > 1) Deploy("navigation.js");
            if (entries.Any(a => a.Kind == AssetKind.Scene)) Deploy("player.js");
            log.Report("Web Player uses saved assets and supported C# callbacks. Native plug-ins are excluded.");
            log.Report(selection.EncryptWebData
                ? "Web scene and script data use automatic encryption. Keys ship with the page. Use HTTPS, localhost or a local file."
                : "Web scene and script data will be readable in HTML.");
            foreach (var asset in entries)
            {
                cancellation.ThrowIfCancellationRequested();
                string file = Path.Combine(staged, FileName(asset));
                var playback = new WebPlayback(compiler, Deploy, log, selection.EncryptWebData, branding, asset.Id == selection.Startup);
                log.Report($"Building {asset.RelativePath} → {FileName(asset)}");
                if (asset.Kind == AssetKind.Page)
                {
                    var page = project.Assets.LoadPage(asset.Id);
                    WebPlayerPage.Write(page, file, navigation, playback);
                    continue;
                }

                using var editor = new EditorScene();
                var workspace = new ProjectWorkspace(editor);
                workspace.SetProject(project, workspace.Packages, project.Assets.PrepareScene(asset, playback.Capture));
                using var scope = editor.Scene.World!.EnterScope();
                WebPlayerScene.Write(editor.Scene, file, navigation, log, cancellation, playback);
            }
            cancellation.ThrowIfCancellationRequested();
            long bytes = Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
            log.Report($"Web Player size: {bytes:N0} bytes ({bytes / 1_000_000d:F3} MB).");
            if (selection.LimitWebSize && bytes > 5_000_000)
                throw new InvalidDataException($"Web package is {bytes:N0} bytes. Reduce assets or disable the 5 MB limit.");
            if (bytes > 2_000_000) log.Report("Web content exceeds 2 MB. Check host limits before embedding.");
            Directory.Move(staged, destination);
            return Path.Combine(destination, "index.html");
        }
        finally
        {
            if (Directory.Exists(staged)) Directory.Delete(staged, true);
        }

        void Deploy(string name)
        {
            if (!deployed.Add(name)) return;
            if (name == "jolt.js") { WebPlayback.WriteJolt(staged); return; }
            using var source = typeof(WebPlayerBuild).Assembly.GetManifestResourceStream("WebPlayer." + name)
                ?? throw new InvalidOperationException($"Missing Web Player resource {name}.");
            using var file = File.Create(Path.Combine(staged, name));
            source.CopyTo(file);
        }
    }
}
