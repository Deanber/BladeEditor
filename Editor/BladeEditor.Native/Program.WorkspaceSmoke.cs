using BladeEditor.Projects;
using BladeEditor.Host;
using BladeEditor.Diagnostics;
using BladeEditor.Panels;
using BladeEngine;
using BladeEngine.App;
using BladeEngine.Packaging;
using System.Runtime.InteropServices;

namespace BladeEditor;

internal sealed partial class Program
{
    private void VerifyAssemblyUi(string? result)
    {
        var project = EditorProject.Create(result == null ? Path.GetTempPath() : Path.GetDirectoryName(result)!,
            "AssemblySmoke" + Guid.NewGuid().ToString("N"));
        ActivateProject(SceneDocument.PrepareProject(project.ManifestPath, false, CancellationToken.None));
        ApplyDockLayout(DefaultDockLayout(false));
        var workspace = _document.Workspace;
        var catalog = workspace.Project!.Assets;
        Guid core = catalog.CreateFolder(Guid.Empty, "Common");
        Guid game = catalog.CreateFolder(Guid.Empty, "Gameplay");
        catalog.Refresh();
        Guid dependency = catalog.CreateAssemblyDefinition(core, "Game.Common");
        Guid consumer = catalog.CreateAssemblyDefinition(game, "Game.Play");
        workspace.RefreshAssets();
        _window.Update(out var bounds, out _);
        UpdateSurfaceBounds(bounds, true);
        workspace.Select(consumer);
        OpenDockPanel("inspector");
        Render();
        var fields = _assemblyView?.Fields ?? throw new InvalidOperationException("Missing assembly inspector.");
        fields.Visible().Single(i => i.Row.Title == "Add Reference").Row.Options!().Single(o => o.Name == "Game.Common").Apply();
        Render();
        var toggle = _editorMenus.Entries.Single(entry => entry.Path == "Assets/Lock Assembly Reload");
        if (!toggle.TryExecute() || !toggle.IsChecked) throw new InvalidOperationException("Manual lock failed.");
        fields.Visible().Single(i => i.Row.Title == "Changes").Row.Action!();
        if (!workspace.ReloadPending || workspace.IsCompilingScripts ||
            ScriptAssemblies.Load(project.RootDirectory).Resolve("Game.Play")?.Settings.References.Single() != $"GUID:{dependency:N}")
            throw new InvalidOperationException("Inspector did not save the dependency and queue the reload.");
        if (!toggle.TryExecute() || toggle.IsChecked) throw new InvalidOperationException("Manual unlock failed.");
        ResumePendingReload();
        FinishOnUi(_compileTask);
        if (workspace.ReloadPending || workspace.NeedsScriptCompilation || workspace.ScriptAssemblyPath == null)
            throw new InvalidOperationException("Pending assembly reload did not resume. " + _status);
        workspace.Select(dependency);
        Render();
        if (_assemblyView?.Fields.Visible().Any(item => item.Row.Title == "Add Reference") != false)
            throw new InvalidOperationException("The reference picker offered a cycle.");
        var player = new InspectorFields(this);
        DrawPlayerSettings(player);
        var backend = player.Visible().Single(i => i.Row.Title == "Scripting Backend").Row;
        foreach (string value in new[] { "AOT", "JIT" })
        {
            backend.Options!().Single(option => option.Name == value).Apply();
            if (EditorProject.Open(project.ManifestPath).Settings.ScriptingBackend.ToString() != value)
                throw new InvalidOperationException("Player backend did not persist: " + value);
        }
    }

    private void VerifyPrefabUi(string? result)
    {
        var project = EditorProject.Create(result == null ? Path.GetTempPath() : Path.GetDirectoryName(result)!,
            "PrefabSmoke" + Guid.NewGuid().ToString("N"));
        ActivateProject(SceneDocument.PrepareProject(project.ManifestPath, false, CancellationToken.None));
        ApplyDockLayout(DefaultDockLayout(false));
        var workspace = _document.Workspace;
        var owner = _document.Editor.CreateObject();
        var main = _document.Scene;
        Guid id = workspace.CreatePrefab(Guid.Empty, owner);
        SelectPrefabAsset(id);
        _window.Update(out var bounds, out _);
        foreach (float scale in new[] { 1.25f, 1.5f, 2f, 1f })
        {
            _window.UiScale = scale;
            UpdateSurfaceBounds(bounds, true);
            Render();
            if (!_arrows.Any(key => key.Shape == ArrowShape.Triangle && key.Pixels == MathF.Round(9 * _bounds.Scale)))
                throw new InvalidOperationException("Disclosure icon was not rendered at physical pixel size.");
        }
        var asset = _projectHits.Single(hit => !hit.Tree && !hit.Breadcrumb && hit.Id == id);
        Click(asset.Bounds);
        Click(asset.Bounds, doubleClick: true);
        if (workspace.ActivePrefab?.Id != id || _document.Scene == main || _game || _dockViewport.IsEmpty)
            throw new InvalidOperationException("Project double-click did not open Prefab Mode. " + _status);
        HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Escape, 0, 0, 0));
        Render();
        if (workspace.EditingPrefab || _document.Scene != main || SceneTransfer.PrefabAsset(owner) != id)
            throw new InvalidOperationException("Escape did not restore the original scene.");
        var row = _hierarchyRows.Single(entry => entry.Owner == owner).Bounds;
        Click(row with { X = row.Right - 24, W = 24 });
        if (workspace.ActivePrefab?.Id != id || _document.Selection != _document.Editor.PrefabStageRoot)
            throw new InvalidOperationException("The instance arrow did not open its source. " + _status);
        _document.Editor.Rename(_document.Selection!, "Renamed");
        HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, 19, 0, 0));
        if (workspace.HasUnsavedChanges) throw new InvalidOperationException("Ctrl+S did not save the prefab.");
        var back = _hit.First(hit => hit.H == 26 && hit.X == _dockViewport.X && IsPanelAt("scene", hit.X, hit.Y));
        Click(new(back.X, back.Y, back.W, back.H));
        if (_document.Scene.Find("Renamed") == null || _document.Scene.RootObjects.Count != 4)
            throw new InvalidOperationException("The isolated edit did not update the original instance.");
        _document.Selection = _document.Scene.Find("Renamed");
        Render();
        var locate = _hit.Where(hit => hit.H == 26 && hit.W > 30 && IsPanelAt("inspector", hit.X, hit.Y)).ElementAt(1);
        Click(new(locate.X, locate.Y, locate.W, locate.H));
        if (workspace.Selection?.Id != id || !_projectHits.Any(hit => hit.Id == id))
            throw new InvalidOperationException("Inspector Select did not reveal the prefab source.");

        void Click(DockRect rect, bool doubleClick = false)
        {
            int x = (int)((rect.X + rect.W / 2) * _bounds.Scale);
            int y = (int)((rect.Y + rect.H / 2) * _bounds.Scale);
            HandleInput(new(doubleClick ? EditorWindow.InputKind.PointerDoubleClick : EditorWindow.InputKind.PointerDown, x, y, default, 0, 0, 0));
            HandleInput(new(EditorWindow.InputKind.PointerUp, x, y, default, 0, 0, 0));
            Render();
        }
    }

    private void VerifyWorkspace(string? result)
    {
        var project = EditorProject.CreateInDirectory(Path.Combine(
            result == null ? Path.GetTempPath() : Path.GetDirectoryName(result)!,
            "workspace-smoke-" + Guid.NewGuid().ToString("N")), "Native Smoke");
        OpenProject(project.ManifestPath);
        FinishOpeningProject(_openingProject!);
        var workspace = _document.Workspace;
        var catalog = workspace.Project!.Assets;
        var editor = _document.Editor;

        // A busy database must not keep the window from cancelling a switch.
        using (File.Open(Path.Combine(catalog.AssetsDirectory, ".blade", "assetdb.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            OpenProject(project.ManifestPath);
            var opening = _openingProject ?? throw new InvalidOperationException("Project indexing ran on the UI thread.");
            Require(!opening.Task.IsCompleted, "The project opened despite an exclusive database lock.");
            HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Escape, 0, 0, 0));
            FinishOpeningProject(opening);
            Require(opening.Task.IsCanceled && workspace.Project?.Assets == catalog && !_exit,
                "Cancel did not preserve the active workspace.");
        }

        string layoutPath = Path.Combine(project.RootDirectory, ".blade", "native-dock-test.json");
        var layoutStore = new DockLayoutStore(layoutPath);
        var layout = DefaultDockLayout(false);
        var viewportGroup = layout.Main.Groups.Single(group => group.IndexOf("scene") >= 0);
        viewportGroup.Select("game");
        viewportGroup.SetLocked("scene", true);
        var settingsGroup = layout.Main.Groups.Single(group => group.IndexOf("inspector") >= 0);
        layout.Main.Split(settingsGroup, "stats", DockPosition.Bottom);
        var layoutState = new DockLayoutState { Current = layout };
        layoutState.Named.Add("Gameplay", layout.Copy());
        Require(layoutStore.TrySave(layoutState), "The shared Dock layout could not be saved.");
        var restored = layoutStore.Load(_dockPanels.Keys);
        Require(restored.Current is { } current && layout.Main.HasSameArrangement(current.Main) &&
            current.Main.Groups.Any(group => group.SelectedTab == "game") &&
            current.Main.Groups.Any(group => group.IsLocked("scene")) &&
            restored.Named.TryGetValue("Gameplay", out var saved) && saved.Main.Groups.Any(group => group.IsLocked("scene")),
            "Dock position, active tab, locked panel or named layout did not round-trip.");
        Require(UpdatePipeline(_pipeline!.Settings with { RenderScale = 0.75f }), "The graphics settings could not be applied.");
        Require(BladeEngine.Rendering.RenderPipelineAsset.Load(PipelinePath).Settings.RenderScale == 0.75f,
            "The pipeline settings did not round-trip.");
        UpdatePipeline(_pipeline.Settings with { RenderScale = 1 });

        Guid folder = catalog.CreateFolder(Guid.Empty, "Fixture");
        Guid pageId = catalog.CreatePage(folder, "工具面板");
        var page = catalog.LoadPage(pageId);
        var buttonTransform = new AppTransform2D
            { X = 60, Y = 32, RotationDegrees = 90, OriginX = 0, OriginY = 0 };
        page.Elements[1] = page.Elements[1] with { Transform = buttonTransform };
        catalog.SavePage(pageId, page with { Title = "Game Tools" });
        const string pagePath = "Fixture/工具面板.bladepage";
        var authoredPage = AppPage.LoadAsset(pagePath, AssetFiles.ForProject(project.RootDirectory));
        Require(authoredPage.Title == "Game Tools" && authoredPage.Elements[1].Transform == buttonTransform,
            "The Page asset did not round-trip independently of the Scene.");
        string fixture = Path.Combine(project.RootDirectory, "Texture.bmp");
        using (var writer = new BinaryWriter(File.Create(fixture)))
        {
            writer.Write((ushort)0x4d42); writer.Write(58u); writer.Write(0u); writer.Write(54u);
            writer.Write(40u); writer.Write(1); writer.Write(1); writer.Write((ushort)1); writer.Write((ushort)24);
            writer.Write(0u); writer.Write(4u); writer.Write(0u); writer.Write(0u); writer.Write(0u); writer.Write(0u);
            writer.Write(new byte[] { 20, 90, 220, 0 });
        }
        Guid imported = catalog.Import(folder, fixture);
        Require(catalog.GetImportResult(imported)?.SubAssets.Count == 1, "The image importer did not register a Texture2D sub-asset.");
        int decodes = 0;
        using (var importers = new Extensibility.AssetImporterRegistry())
        using (importers.RegisterImporter(new TwoD.Texture2DImporter(_ => { ++decodes; return (1, 1, false); })))
        {
            var reopened = new AssetCatalog(catalog.AssetsDirectory);
            reopened.SetImporters(importers);
            reopened.Refresh();
            Require(decodes == 0 && reopened.GetSubAssets(imported).Count == 1,
                "Reopening the catalog decoded an ordinary texture or lost its metadata.");
            Require(reopened.GetImportResult(imported)?.SubAssets.Count == 1 && decodes == 1,
                "The deferred texture import did not run on demand.");
        }
        var image = AssetImages.LoadMaterialImage(catalog.RequireMaterialImage(imported), 32);
        Require(image.Rgba8.Span.SequenceEqual(new byte[] { 220, 90, 20, 255 }), "The Windows RGBA decoder returned unexpected pixels.");
        catalog.Rename(imported, "Retained.bmp");
        catalog.Move(imported, Guid.Empty);
        workspace.RefreshAssets();
        Require(catalog.Find(imported) is { ParentId: var root, Name: "Retained.bmp" } && root == Guid.Empty,
            "Rename or move lost the imported asset GUID.");
        string virtualTexture = Path.Combine(catalog.AssetsDirectory, "Smoke" + VirtualTextureImporter.Extension);
        var vt = catalog.ImportVirtualTexture(fixture, virtualTexture, new VirtualTextureImportOptions { TileSize = 4, Gutter = 1 },
            replace: false, CancellationToken.None);
        Require(vt.Result.Width == 1 && vt.Result.Height == 1 && catalog.RequireVirtualTexture(vt.Id).FullPath == virtualTexture,
            "The virtual texture import did not register a project asset.");

        string computePath = Path.Combine(catalog.AssetsDirectory, "Smoke.compute");
        catalog.WriteComputeShader(computePath);
        OpenComputeShader(computePath);
        FinishOnUi(_computeJob);
        Require(_computeImport is { Succeeded: true, Asset.Kernels.Count: > 0 },
            "The Compute Preview panel could not compile its source. " + _computeStatus);

        var owner = editor.CreateObject();
        editor.Rename(owner, "Native data edit");
        workspace.ApplySceneHistory(redo: false);
        Require(editor.Scene.Find("Native data edit") == null, "Undo did not restore the previous scene.");
        workspace.ApplySceneHistory(redo: true);
        Require(editor.Scene.Find("Native data edit") != null, "Redo did not restore the edited object.");
        workspace.SaveScene(Path.Combine(catalog.AssetsDirectory, "Saved.bladescene"), overwrite: false);
        workspace.OpenScene(workspace.ActiveScene!.Id);
        Require(editor.Scene.Find("Native data edit") != null && !workspace.HasUnsavedChanges, "Saved scene did not round-trip.");
        Guid chapter = catalog.CreateFolder(folder, "Chapter");
        Guid detail = catalog.CreateFolder(chapter, "Detail");
        catalog.Refresh();
        using (var fixtureWorld = new World())
        {
            var nested = EditorScene.CreateDefaultScene("Nested", project.Settings.NewScenePrecision);
            fixtureWorld.AddScene(nested);
            catalog.SaveScene(Path.Combine(catalog.FolderPath(detail), "Nested.bladescene"), nested, overwrite: false);
        }
        project = workspace.Project!;
        project.SetStartupScene(workspace.ActiveScene!.Id);
        Require(EditorProject.Open(project.ManifestPath).StartupScene == workspace.ActiveScene.Id,
            "The startup scene did not persist in the manifest.");

        File.WriteAllText(Path.Combine(catalog.AssetsDirectory, "NativeSmokeBehaviour.cs"),
            "using BladeEngine; public sealed class NativeSmokeBehaviour : MonoBehaviour { }");
        File.WriteAllText(Path.Combine(catalog.AssetsDirectory, "SharedOffset.cs"),
            """
            using BladeEngine;
            using BladeEngine.App;
            using BladeEngine.UI;
            namespace Fixture;

            [RequireComponent(typeof(Transform))]
            public sealed class SharedOffset : MonoBehaviour
            {
                protected override void Start()
                {
                    transform!.LocalPosition = new(156, 32, 77);
                    transform.LocalScale = new(1, 1, 3);
                }
            }

            public sealed class PageLogic : MonoBehaviour, IAppPageActionHandler
            {
                private int clicks, events;
                private static void Signal(string name) =>
                    File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("BLADE_PLAYER_DIRECTORY") ??
                        AssetFiles.Current.RootDirectory, "page." + name), Environment.ProcessId.ToString());
                protected override void Start()
                {
                    var button = GetComponentInChildren<Button>()!;
                    if (World.Current != null || gameObject.Scene != null || AppPageContext.Current?.Window.IsAvailable != true ||
                        GameObject.Find("move") != button.gameObject)
                        throw new Exception("The Page did not isolate its UI components.");
                    button.Clicked += () => clicks++;
                    button.onClick.AddListener(() => events++);
                    Signal("started");
                }
                protected override void LateUpdate(float dt)
                {
                    if (Time.frameCount != 1) return;
                    var button = GetComponentInChildren<Button>()!;
                    if (dt <= 0 || dt != Time.deltaTime || button.transform!.LocalPosition.Z != 0 ||
                        button.transform.LocalScale.Z != 1 || button.RectTransform.anchoredPosition.X != 156)
                        throw new Exception("The Page did not project its UI components.");
                    Signal("frame");
                }
                public void OnAction(string action)
                {
                    if (action != "move") return;
                    var button = GetComponentInChildren<Button>()!;
                    button.Label = "Moved " + clicks;
                    GetComponentInChildren<Text>()!.Value = button.Label;
                    button.RectTransform.anchoredPosition = new(156 + 70 * clicks, 32);
                    if (events != clicks || button.transform!.position.x != 156 + 70 * clicks)
                        throw new Exception("Shared UI callbacks and Transform diverged.");
                    Signal("click" + clicks);
                }
                protected override void OnDisable() => Signal("disabled");
                protected override void OnDestroy() => Signal("destroyed");
            }
            """);
        var extensionDirectory = Directory.CreateDirectory(Path.Combine(catalog.AssetsDirectory, "Editor"));
        File.WriteAllText(Path.Combine(extensionDirectory.FullName, "NativeSmokeExtension.cs"),
            """
            using BladeEditor;
            using BladeEditor.EditorUI;
            using BladeEditor.Extensibility;
            using BladeEngine;
            public sealed class NativeSmokeExtension : IEditorModule
            {
                public void Initialize(IEditorHost host)
                {
                    host.RegisterPanel("native-smoke", "Native Smoke", fields => fields.Message("Native panel"));
                    var root = new Stack { Padding = 8 };
                    root.Add(new Label("Retained native panel") { Cursor = CursorShape.Crosshair });
                    host.RegisterEditorPanel("native-editor-ui-smoke", "Editor UI Smoke", root);
                    host.RegisterSettings("Smoke/General", fields => fields.Message("Smoke settings"));
                    host.RegisterSettings("Smoke/General/Child", fields => fields.Message("Nested settings"));
                    host.RegisterComponentInspector<NativeSmokeBehaviour>("Project Smoke Component", (component, fields) =>
                    {
                        if (EditorContext.CurrentHost != host) throw new System.InvalidOperationException("Missing Inspector context");
                        fields.Header("Project Inspector Fields");
                        var properties = fields.Group("Smoke Properties", expanded: true);
                        properties.Section().Toggle("Component Active", () => component.enabled, value => component.enabled = value);
                    });
                    AssetCreationMenu.Register(host, "Smoke/Fixture", () => host.ShowPanel("native-smoke"));
                    GameObjectCreationMenu.Register(host, "Smoke/Fixture Object", () => host.ShowPanel("native-smoke"));
                }
                public void Dispose() { }
                [SettingsProvider]
                private static SettingsProvider SmokeSettings() => new("Project/Graphics/Extension", SettingsScope.Project, ["fixture"])
                {
                    label = "Extension Page",
                    drawHandler = fields =>
                    {
                        if (EditorContext.CurrentHost == null || !SettingsService.Exists("Smoke/General"))
                            throw new System.InvalidOperationException("Missing settings context");
                        fields.Button("Jump", "Open Player", () => SettingsService.OpenProjectSettings("Project/Player"));
                    }
                };
                [MenuItem("Smoke/Nested/Open Native Panel")]
                private static void Show(IEditorHost host) => host.ShowPanel("native-smoke");
            }
            """);
        workspace.RefreshAssets();
        CompileScripts();
        FinishOnUi(_compileTask);
        Require(workspace.ScriptAssemblyPath != null && !workspace.NeedsScriptCompilation,
            "The project script build did not load. " + _status);
        Require(_editorMenus.Entries.SingleOrDefault(entry => entry.Path == "Smoke/Nested/Open Native Panel")?.TryExecute() == true &&
            FindDockPanel("native-smoke") != null, "The project Editor module could not register and open a native panel.");
        Require(_editorUIPanels.ContainsKey("native-editor-ui-smoke"),
            "The project Editor module could not register a retained EditorUI panel.");

        Require(workspace.PageScriptNames.Contains("Fixture.SharedOffset"), "Page Inspector cannot select a project behaviour.");
        var shared = SceneComponentRegistry.RegisteredComponents.Single(item => item.ComponentType.FullName == "Fixture.SharedOffset");
        var sharedOwner = editor.Scene.Find("Native data edit")!;
        editor.AddComponent(sharedOwner, shared);
        Scene authored = _document.Scene;
        StartPlay();
        Require(_play.State == EditorPlayState.Playing && workspace.IsPlaying && !ReferenceEquals(authored, _document.Scene),
            "Play did not create its own scene.");
        _livePlay!.AdvanceFrame();
        var spatial = _document.Scene.Find("Native data edit")!.Transform;
        Require(spatial?.LocalPosition.Z == 77 && spatial.LocalScale.Z == 3, "The shared script lost Z in a 3D Scene.");
        Render();
        var gameWindow = new DesktopWindow(_mainSurface.Window.Handle);
        var gameBounds = gameWindow.ScreenBounds ?? throw new InvalidOperationException("The Play window has no screen bounds.");
        var overlayBounds = new DesktopWindow.Bounds(gameBounds.X + 32, gameBounds.Y + 64, 420, 240);
        var openPage = AppPageWindow.OpenAsync(catalog.LoadPage(pageId), new()
        {
            GraphicsApi = _native.GraphicsApi,
            Owner = gameWindow,
            Bounds = overlayBounds
        });
        FinishOnUi(openPage);
        var pageWindow = openPage.GetAwaiter().GetResult();
        try
        {
            Require(pageWindow.Window.IsAvailable && pageWindow.Window.IsOwnedBy(gameWindow) &&
                pageWindow.Window != gameWindow, "The Play window did not own a separate App Page window.");
            nint handle = pageWindow.Window.NativeHandle;
            // The button starts at (16, 52) DIP. Its transformed point (66, 94)
            // is inside the rotated button and outside the original layout slot.
            float scale = GetWindowDpi(handle) / 96f;
            nint point = (int)MathF.Round(66 * scale) | (int)MathF.Round(94 * scale) << 16;
            SendWindowMessage(handle, 0x0201, 1, point);
            SendWindowMessage(handle, 0x0202, 0, point);
            using var actionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var action = pageWindow.Actions.ReadAsync(actionTimeout.Token).AsTask();
            _livePlay!.AdvanceFrame();
            FinishOnUi(action);
            Require(action.GetAwaiter().GetResult() == "close", "The transformed Page button did not receive pointer input.");
        }
        finally { FinishOnUi(pageWindow.DisposeAsync().AsTask()); }
        var openIndependentPage = AppPageWindow.OpenAsync(catalog.LoadPage(pageId), new()
        {
            GraphicsApi = _native.GraphicsApi,
            Bounds = overlayBounds
        });
        FinishOnUi(openIndependentPage);
        var independentPage = openIndependentPage.GetAwaiter().GetResult();
        try
        {
            var handles = new[] { gameWindow.NativeHandle, independentPage.Window.NativeHandle };
            var overlap = new CursorPosition(overlayBounds.X + 24, overlayBounds.Y + 48);
            Require(independentPage.Window.StackAbove(gameWindow), "The Page could not request stacking above Game.");
            CheckFrontWindow(independentPage.Window.NativeHandle);
            Require(independentPage.Window.StackBelow(gameWindow), "The Page could not request stacking below Game.");
            CheckFrontWindow(gameWindow.NativeHandle);

            void CheckFrontWindow(nint expected)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (WindowsUi.FindDragTargetWindow(handles, overlap) != expected)
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(5))
                        throw new InvalidOperationException("The desktop did not apply the requested Page stacking order.");
                    _window.Update(out _, out _);
                    _window.Wait(16);
                }
            }
        }
        finally { FinishOnUi(independentPage.DisposeAsync().AsTask()); }
        _livePlay!.AdvanceFrame();
        FinishOnUi(_play.TogglePauseAsync());
        Require(_play.State == EditorPlayState.Paused, "Runtime did not pause.");
        FinishOnUi(_play.StepAsync());
        FinishOnUi(_play.StopAsync());
        Require(_play.State == EditorPlayState.Stopped && !workspace.IsPlaying &&
            _document.Scene.Find("Native data edit") != null, "Stopping Play did not restore the saved authored scene.");
        // Discard the temporary script attachment before later asset navigation.
        workspace.OpenScene(workspace.ActiveScene!.Id);
        Require(!workspace.HasUnsavedChanges, "The shared component fixture left the Scene dirty.");

        _buildSelection = new([project.StartupScene, pageId], project.StartupScene);
        StartBuild(run: false);
        FinishOnUi(_buildTask);
        _buildSelection = null;
        Require(_package != null && File.Exists(Path.Combine(_package, "BladePlayer.exe")),
            "The shared workspace did not produce a Player package. " + _status);
        Require(File.Exists(Path.Combine(_package!, PlayerArchive.FileName)) && !Directory.Exists(Path.Combine(_package!, "Pages")),
            "The Player did not protect its authored Page data.");
        using (var session = new PlayerSession())
        {
            using var launch = new PlayerLaunch();
            Inspect(_package!, session, launch);
            using var pageData = launch.Assets!.Open("Pages/" + pagePath);
            Require(!launch.Assets.Paths.Any(p => Path.GetFileName(p) == "Nested.bladescene") &&
                !Directory.EnumerateFiles(session.DirectoryPath, "*.bladescene", SearchOption.AllDirectories).Any() &&
                File.Exists(Path.Combine(session.DirectoryPath, "BladeEngine.App.dll")) &&
                AppPage.Load(pageData).Title == "Game Tools",
                "The Player package is missing the App runtime or authored Page data.");
        }
        VerifyStartupPage();
        SaveGameView(new(GameViewSizeMode.FixedResolution, 640, 360, 0, 0));
        OpenDockPanel("inspector");
        OpenDockPanel("scene");

        static void Require(bool result, string message)
        {
            if (!result) throw new InvalidOperationException(message);
        }

        static void Inspect(string package, PlayerSession session, PlayerLaunch launch)
        {
            using var module = Mono.Cecil.ModuleDefinition.ReadModule(Path.Combine(package, "BladePlayer.Launcher.dll"));
            using var binding = module.Resources.OfType<Mono.Cecil.EmbeddedResource>().Single(r => r.Name == PlayerArchive.Resource).GetResourceStream();
            var file = File.OpenRead(Path.Combine(package, PlayerArchive.FileName));
            try { PlayerArchive.Open(file, binding, session.DirectoryPath, () => throw new InvalidOperationException(), launch); }
            catch { file.Dispose(); throw; }
        }

        void VerifyStartupPage()
        {
            Guid scene = project.StartupScene;
            project.SetStartupPage(pageId);
            var saved = EditorProject.Open(project.ManifestPath);
            Require(saved.StartupPage == pageId && saved.StartupScene == scene,
                "The startup Page did not round-trip alongside the authored Scene.");
            try
            {
                var authoredScene = _document.Scene;
                StartPlay();
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (_play.State == EditorPlayState.Starting && timer.Elapsed < TimeSpan.FromSeconds(10))
                {
                    while (_posted.TryDequeue(out var action)) action();
                    _window.Wait(16);
                }
                Require(_play.State == EditorPlayState.Playing && _pagePlay?.Window.IsAvailable == true &&
                    _livePlay == null && ReferenceEquals(authoredScene, _document.Scene),
                    "Play did not open the startup Page in an independent window. " + _status);
                FinishOnUi(_play.StopAsync());
                Require(_play.State == EditorPlayState.Stopped, "Stop did not close the startup Page.");

                ProjectGraphicsApis.Save(project.RootDirectory, [_native.GraphicsApi]);
                StartBuild(run: false);
                FinishOnUi(_buildTask);
                Require(_package != null, "The startup Page package could not be written. " + _status);
                string executable = Path.Combine(_package!, "BladeApp.exe");
                Require(File.Exists(executable) && File.Exists(Path.Combine(_package!, PlayerArchive.FileName)) &&
                    !File.Exists(Path.Combine(_package!, "Startup.page")) &&
                    !File.Exists(Path.Combine(_package!, "BladePlayer.exe")),
                    "The startup Page package did not contain an independent App launcher.");
                using var app = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable, "--smoke")
                    { WorkingDirectory = _package!, UseShellExecute = false }) ??
                    throw new InvalidOperationException("The packaged App launcher could not start.");
                if (!app.WaitForExit(15000))
                {
                    app.Kill();
                    throw new InvalidOperationException("The packaged App startup Page did not present before the deadline.");
                }
                Require(app.ExitCode == 0, "The packaged App did not present its startup Page.");
                VerifyPageScripts();
            }
            finally
            {
                FinishOnUi(_play.StopAsync());
                project.SetStartupScene(scene);
            }
            Require(EditorProject.Open(project.ManifestPath).StartupPage == Guid.Empty,
                "Choosing a startup Scene did not clear the startup Page.");
        }

        void VerifyPageScripts()
        {
            var original = catalog.LoadPage(pageId);
            var scripted = original with
            {
                Script = "Fixture.PageLogic",
                Elements = [original.Elements[0], original.Elements[1] with
                    { Text = "Move", Action = "move", Script = "Fixture.SharedOffset" },
                    new(AppPageElementKind.Button, "Close", "close")]
            };
            catalog.SavePage(pageId, scripted);
            StartPlay();
            WaitFor(() => _play.State != EditorPlayState.Starting, "Page script startup");
            Require(_play.State == EditorPlayState.Playing && _pagePlay?.Window.IsAvailable == true,
                "The scripted Page failed to open. " + _status);
            CheckActions(project.RootDirectory, _pagePlay!.Window.NativeHandle);
            FinishOnUi(_play.StopAsync());
            Require(File.Exists(Path.Combine(project.RootDirectory, "page.disabled")) &&
                File.Exists(Path.Combine(project.RootDirectory, "page.destroyed")), "Page teardown callbacks did not run.");
            Require(catalog.LoadPage(pageId).Elements[1].Transform == buttonTransform,
                "Page script changes leaked into the authored asset.");

            StartBuild(run: false);
            FinishOnUi(_buildTask);
            string package = _package ?? throw new InvalidOperationException(_status + "\n" + string.Join("\n", _buildLog.TakeLast(15)));
            Require(!File.Exists(Path.Combine(package, "BladeProject.Scripts.dll")), "App script assembly was exposed.");
            using (var session = new PlayerSession())
            {
                using var launch = new PlayerLaunch();
                Inspect(package, session, launch);
                string payload = session.DirectoryPath;
                Require(launch.Assets!.Paths.Contains("BladeProject.Scripts.dll") &&
                    !launch.Assets.Paths.Contains("BladeProject.Editor.dll") &&
                    !File.Exists(Path.Combine(payload, "BladeProject.Scripts.dll")) &&
                    !File.Exists(Path.Combine(payload, "BladeProject.Editor.dll")) &&
                    !File.Exists(Path.Combine(payload, "BladeEngine.Runtime.dll")) &&
                    !File.Exists(Path.Combine(payload, "BladeEngine.Rendering.dll")), "App script package has incorrect dependencies.");
            }
            using var launcher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(package, "BladeApp.exe"))
                { WorkingDirectory = project.RootDirectory, UseShellExecute = false })!;
            WaitFor(() => launcher.HasExited || File.Exists(Path.Combine(package, "page.frame")), "App startup");
            Require(!launcher.HasExited, "The protected App exited before startup.");
            using var app = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(package, "page.started"))));
            try
            {
                WaitFor(() => { app.Refresh(); return app.HasExited || app.MainWindowHandle != 0; }, "App window");
                Require(!app.HasExited, "The packaged C# App exited before opening.");
                CheckActions(package, app.MainWindowHandle);
                var loaded = app.Modules.Cast<System.Diagnostics.ProcessModule>().Select(module => module.ModuleName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                Require(loaded.Contains("BladeEngine.App.dll") && !loaded.Contains("BladeEngine.Runtime.dll") &&
                    !loaded.Contains("BladeEngine.Rendering.dll"), "The App loaded a native Scene dependency.");
                Click(app.MainWindowHandle, 64, 110);
                Require(app.WaitForExit(8000) && launcher.WaitForExit(8000) && launcher.ExitCode == 0 && File.Exists(Path.Combine(package, "page.destroyed")),
                    "The packaged App did not process close and destroy its scripts.");
            }
            finally { if (!app.HasExited) app.Kill(); }

            void CheckActions(string root, nint handle)
            {
                WaitFor(() => File.Exists(Path.Combine(root, "page.frame")), "Page LateUpdate");
                Require(File.Exists(Path.Combine(root, "page.started")), "Page Start did not run.");
                // The native hit region must follow both the shared script and the click-time RectTransform write.
                Click(handle, 162, 89);
                WaitFor(() => File.Exists(Path.Combine(root, "page.click1")), "first Page click");
                Click(handle, 232, 89);
                WaitFor(() => File.Exists(Path.Combine(root, "page.click2")), "moved Page click");
            }
            void WaitFor(Func<bool> done, string operation)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (!done())
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException(operation + " timed out. " + _status);
                    while (_posted.TryDequeue(out var work)) work();
                    _window.Wait(16);
                }
            }
            static void Click(nint handle, int x, int y)
            {
                float scale = GetWindowDpi(handle) / 96f;
                nint point = (int)MathF.Round(x * scale) | (int)MathF.Round(y * scale) << 16;
                SendWindowMessage(handle, 0x0201, 1, point);
                SendWindowMessage(handle, 0x0202, 0, point);
            }
        }
    }

    private void VerifyRuntimeCursor()
    {
        nint window = _window.Handle;
        try
        {
            MouseCursor.SetShape(window, CursorShape.IBeam);
            if (MouseCursor.GetState(window).Shape != CursorShape.IBeam)
                throw new InvalidOperationException("The Runtime did not apply a Win32 system cursor.");
            MouseCursor.SetVisible(window, false);
            if (MouseCursor.GetState(window).Visible)
                throw new InvalidOperationException("The Runtime did not hide the window cursor.");
            MouseCursor.SetVisible(window, true);
            using (var image = MouseCursor.CreateRgba([255, 255, 255, 255], 1, 1, 0, 0))
                MouseCursor.SetImage(window, image);
            if (MouseCursor.GetState(window) is not { Shape: CursorShape.Custom, Visible: true })
                throw new InvalidOperationException("The window did not retain its custom cursor image.");
            _ = MouseCursor.GetPosition(window);
        }
        finally
        {
            MouseCursor.Reset(window);
            _appliedCursor = default;
        }
        if (MouseCursor.GetState(window) is not { Shape: CursorShape.Default, Visible: true, Confinement: CursorConfinement.Unconfined })
            throw new InvalidOperationException("The Runtime did not restore the default cursor state.");

        OpenDockPanel("native-editor-ui-smoke");
        Render();
        var label = _controlHits.Single(hit => hit.Panel == "native-editor-ui-smoke");
        HandleInput(new(EditorWindow.InputKind.PointerMove,
            (int)((label.Bounds.X + label.Bounds.W / 2) * _bounds.Scale),
            (int)((label.Bounds.Y + label.Bounds.H / 2) * _bounds.Scale), default, 0, 0, 0));
        if (MouseCursor.GetState(window).Shape != CursorShape.Crosshair)
            throw new InvalidOperationException("EditorUI did not apply its Runtime cursor style.");
        HandleInput(new(EditorWindow.InputKind.PointerLeave, 0, 0, default, 0, 0, 0));
    }

    private void VerifyProjectBrowsing()
    {
        var workspace = _document.Workspace;
        var catalog = workspace.Project!.Assets;
        Guid fixture = catalog.Children(Guid.Empty).Single(asset => asset.Name == "Fixture").Id;
        Guid chapter = catalog.Children(fixture).Single(asset => asset.Name == "Chapter").Id;
        Guid detail = catalog.Children(chapter).Single(asset => asset.Name == "Detail").Id;
        Guid scene = catalog.Children(detail).Single(asset => asset.Kind == AssetKind.Scene).Id;
        Guid previousScene = workspace.ActiveScene!.Id;
        OpenDockPanel("project");
        var previousMaximized = _maximized;
        Render();
        if (_projectSplitter.IsEmpty)
        {
            _maximized = FindDockPanel("project")?.Group;
            _dirty = true;
            Render();
        }
        var splitter = _projectSplitter;
        if (splitter.IsEmpty) throw new InvalidOperationException($"The Project folder splitter was missing at width {_projectContent.W}.");
        int splitX = (int)((splitter.X + splitter.W / 2) * _bounds.Scale);
        int splitY = (int)((splitter.Y + splitter.H / 2) * _bounds.Scale);
        float side = splitter.X - _projectContent.X;
        float drag = ClampProjectFolderWidth(side + 24) >= side + 12 ? 24 : -24;
        int targetX = splitX + (int)(drag * _bounds.Scale);
        HandleInput(new(EditorWindow.InputKind.PointerMove, splitX, splitY, default, 0, 0, 0));
        if (MouseCursor.GetState(_window.Handle).Shape != CursorShape.ResizeHorizontal)
            throw new InvalidOperationException("The Project splitter did not show the resize cursor.");
        HandleInput(new(EditorWindow.InputKind.PointerDown, splitX, splitY, default, 0, 0, 0));
        HandleInput(new(EditorWindow.InputKind.PointerMove, targetX, splitY, default, 0, 0, 0));
        HandleInput(new(EditorWindow.InputKind.PointerUp, targetX, splitY, default, 0, 0, 0));
        Render();
        if (Math.Abs(_projectSplitter.X - splitter.X) < 12 || _projectSplitGrab != null ||
            _projectHits.Any(hit => !hit.Tree && hit.Bounds.X < _projectSplitter.Right))
            throw new InvalidOperationException("Dragging the Project splitter did not reflow the content and its hit areas.");

        var retained = catalog.Children(Guid.Empty).Single(asset => asset.Name == "Retained.bmp");
        Click(Find(retained.Id));
        if (_projectGrid || workspace.Selection?.Id != retained.Id || _projectThumbnails.ContainsKey(retained.FullPath))
            throw new InvalidOperationException("The Project list view should display type icons without decoding thumbnails.");
        ClickBounds(_projectGridToggle);
        var thumbnailTile = Find(retained.Id);
        _projectThumbnails.TryGetValue(retained.FullPath, out var thumbnail);
        if (!_projectGrid || workspace.Selection?.Id != retained.Id || thumbnailTile.Bounds.H <= ProjectListRowHeight ||
            thumbnail?.Pixels is not { Width: 1, Height: 1 } pixels || pixels.Rgba[0] != 220)
            throw new InvalidOperationException($"The Project grid did not keep the selection and show the resource thumbnail. " +
                $"Grid {_projectGrid}, selection {workspace.Selection?.Id == retained.Id}, tile height {thumbnailTile.Bounds.H}, " +
                $"thumbnail {thumbnail?.Pixels.Width} × {thumbnail?.Pixels.Height}, first red {thumbnail?.Pixels.Rgba[0]}.");

        var wheel = new EditorWindow.Input(EditorWindow.InputKind.Wheel,
            (int)((thumbnailTile.Bounds.X + thumbnailTile.Bounds.W / 2) * _bounds.Scale),
            (int)((thumbnailTile.Bounds.Y + thumbnailTile.Bounds.H / 2) * _bounds.Scale), default, 0, 120, 0);
        int scroll = _panelScroll.GetValueOrDefault("project");
        HandleInput(wheel);
        if (_panelScroll.GetValueOrDefault("project") != Math.Max(0, scroll - 48))
            throw new InvalidOperationException("The Project grid did not scroll by pixels.");
        for (int remaining = scroll - 48; remaining > 0; remaining -= 48) HandleInput(wheel);

        VerifyProjectContextAndMove(grid: true);
        OpenFolder(fixture);
        OpenFolder(chapter);
        OpenFolder(detail);
        Click(Find(chapter, breadcrumb: true));
        if (_assetFolder != chapter || Find(detail).Id != detail || _projectHits.Any(hit => !hit.Breadcrumb && !hit.Tree && hit.Id == scene))
            throw new InvalidOperationException("The Project breadcrumb did not open its own folder.");
        Click(Find(Guid.Empty, breadcrumb: true));
        if (_assetFolder != Guid.Empty)
            throw new InvalidOperationException("The Assets breadcrumb did not return to the root.");

        Render();
        ClickBounds(_projectListToggle);
        VerifyProjectContextAndMove(grid: false);
        OpenFolder(fixture);
        OpenFolder(chapter);
        OpenFolder(detail);
        var sceneRow = Find(scene);
        if (_projectGrid || sceneRow.Bounds.H != ProjectListRowHeight)
            throw new InvalidOperationException("The Project List toggle did not restore compact rows.");
        var maximizedProject = _maximized;
        OpenDockPanel("game");
        _maximized = maximizedProject;
        sceneRow = Find(scene);
        WindowClick(sceneRow);
        if (workspace.ActiveScene?.Id != previousScene || workspace.Selection?.Id != scene)
            throw new InvalidOperationException("A single click should select the scene asset.");
        WindowClick(sceneRow, doubleClick: true);
        Render();
        if (workspace.ActiveScene?.Id != scene || _document.Scene.Name != "Nested" ||
            FindDockPanel("scene")?.Group.SelectedTab != "scene" || _game || _dockViewport.IsEmpty)
            throw new InvalidOperationException("A double-click did not open the scene asset.");
        workspace.OpenScene(previousScene);
        OpenDockPanel("project");
        _maximized = maximizedProject;
        Render();
        ClickBounds(_projectGridToggle);
        var sceneTile = Find(scene);
        WindowClick(sceneTile);
        WindowClick(sceneTile, doubleClick: true);
        Render();
        if (workspace.ActiveScene?.Id != scene || _game || _dockViewport.IsEmpty)
            throw new InvalidOperationException("A double-click did not open the scene from its grid tile.");
        workspace.OpenScene(previousScene);
        SetProjectGrid(false);
        VerifyCrossPanelDrops();
        VerifyProjectImageBudget();
        _maximized = previousMaximized;
        _dirty = true;

        ProjectHit Find(Guid id, bool breadcrumb = false)
        {
            Render();
            var item = _projectHits.Find(hit => !hit.Tree && hit.Id == id && hit.Breadcrumb == breadcrumb);
            if (!breadcrumb && item.Bounds.IsEmpty)
            {
                _projectScrollIntoView = id;
                _dirty = true;
                Render();
                item = _projectHits.Find(hit => !hit.Tree && !hit.Breadcrumb && hit.Id == id);
            }
            if (item.Bounds.IsEmpty)
                throw new InvalidOperationException($"Project hit missing for {id} in {_assetFolder} (breadcrumb: {breadcrumb}, grid: {_projectGrid}).");
            return item;
        }

        void VerifyProjectContextAndMove(bool grid)
        {
            _projectScrollIntoView = retained.Id;
            _dirty = true;
            var source = Find(retained.Id);
            Send(EditorWindow.InputKind.PointerUp, source.Bounds, button: 1);
            Render();
            if (_projectGrid != grid || workspace.Selection?.Id != retained.Id ||
                !_menuHits.Any(hit => hit.Path == "ProjectContext/Create" && hit.Activate != null) ||
                !_menuHits.Any(hit => hit.Path == "ProjectContext/Rename…" && hit.Activate != null))
                throw new InvalidOperationException("The Project resource context menu did not open for the displayed layout.");
            HoverContextRow(ProjectCreatePath, ProjectCreatePath);
            HoverContextRow(ProjectCreatePath + "/Rendering", ProjectCreatePath + "/Rendering");
            HoverContextRow(ProjectCreatePath + "/Rendering/Material…", ProjectCreatePath + "/Rendering");
            HoverContextRow(ProjectCreatePath + "/Folder…", ProjectCreatePath);
            HoverContextRow(ProjectMenuRoot + "/Rename…", ProjectMenuRoot);
            if (_edit != null || _menuHits.Any(hit => hit.Path.StartsWith(ProjectCreatePath + "/", StringComparison.Ordinal)))
                throw new InvalidOperationException("Hovering Rename activated it or left the Create submenu open.");
            if (!grid)
            {
                ClickBounds(_menuHits.Single(hit => hit.Path == "ProjectContext/Create").Bounds);
                foreach (char character in "Compute")
                    HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, character, 0, 0));
                Render();
                if (!_menuHits.Any(hit => hit.Path == "ProjectContext/Create/Rendering") ||
                    _menuHits.Any(hit => hit.Path == "ProjectContext/Create/Folder…"))
                    throw new InvalidOperationException("Searching in the resource creation menu did not filter its commands.");
            }
            HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Escape, 0, 0, 0));
            Render();
            var folder = _projectHits.Single(hit => hit.Tree && hit.Id == fixture);
            Drag(source.Bounds, folder.Bounds);
            if (catalog.Find(retained.Id)?.ParentId != fixture || _assetFolder != fixture || workspace.Selection?.Id != retained.Id)
                throw new InvalidOperationException("Dragging the resource onto a Project folder did not move it.");
            Drag(Find(retained.Id).Bounds, Find(Guid.Empty, breadcrumb: true).Bounds);
            if (catalog.Find(retained.Id)?.ParentId != Guid.Empty || _assetFolder != Guid.Empty)
                throw new InvalidOperationException("Dragging the resource onto the Assets breadcrumb did not return it to the root.");
        }

        void Drag(DockRect source, DockRect destination)
        {
            Send(EditorWindow.InputKind.PointerDown, source);
            Send(EditorWindow.InputKind.PointerMove, destination);
            Send(EditorWindow.InputKind.PointerUp, destination);
        }

        void VerifyCrossPanelDrops()
        {
            var originalLayout = _dockLayout;
            ApplyDockLayout(DefaultDockLayout(false));
            OpenDockPanel("hierarchy");
            OpenDockPanel("inspector");
            OpenDockPanel("project");
            NavigateProjectFolder(Guid.Empty, false);
            var folder = Find(fixture);
            var owner = _document.Scene.Find("Native data edit")!;
            var hierarchyRow = _hierarchyRows.Single(row => row.Owner == owner);
            Drag(hierarchyRow.Bounds, folder.Bounds);
            if (workspace.Selection is not { Kind: AssetKind.Prefab } prefab || prefab.ParentId != fixture)
                throw new InvalidOperationException("Dragging a Hierarchy object onto Project did not create a prefab.");

            var item = Find(prefab.Id);
            Drag(item.Bounds, hierarchyRow.Bounds);
            if (!owner.Children.Any(child => child.Name == owner.Name))
                throw new InvalidOperationException("Dragging a prefab from Project onto Hierarchy did not instantiate it under the target.");

            workspace.OpenScene(previousScene);
            owner = _document.Scene.Find("Native data edit")!;
            _document.Editor.Select(owner);
            NavigateProjectFolder(Guid.Empty, false);
            var script = catalog.Children(Guid.Empty).Single(asset => asset.Name == "NativeSmokeBehaviour.cs");
            var scriptRow = Find(script.Id);
            if (_inspectorScriptDrop is not { } inspector)
                throw new InvalidOperationException("The Inspector could not accept script assets for the selected object.");
            Drag(scriptRow.Bounds, inspector.Bounds);
            if (!owner.Components.Any(component => component.GetType().Name == "NativeSmokeBehaviour"))
                throw new InvalidOperationException("Dragging a script from Project onto Inspector did not attach the component.");

            workspace.OpenScene(previousScene);
            VerifyExternalDrop(grid: false, fixture, "List");
            VerifyExternalDrop(grid: true, chapter, "Grid");
            SetProjectGrid(false);
            ApplyDockLayout(originalLayout);

            void VerifyExternalDrop(bool grid, Guid destination, string label)
            {
                SetProjectGrid(grid);
                NavigateProjectFolder(catalog.Find(destination)!.ParentId, false);
                _dirty = true;
                var target = Find(destination);
                var point = new CursorPosition((int)((target.Bounds.X + target.Bounds.W / 2) * _bounds.Scale),
                    (int)((target.Bounds.Y + target.Bounds.H / 2) * _bounds.Scale));
                var paths = new[] { "One", "Two" }.Select(suffix =>
                {
                    string file = Path.Combine(workspace.Project!.RootDirectory, label + suffix + ".txt");
                    File.WriteAllText(file, label + " import " + suffix);
                    return file;
                }).ToArray();
                HandleExternalProjectDrop(point, paths);
                if (_assetFolder != destination || paths.Any(source =>
                    !File.Exists(Path.Combine(catalog.FolderPath(destination), Path.GetFileName(source))) ||
                    File.ReadAllText(Path.Combine(catalog.FolderPath(destination), Path.GetFileName(source))) != File.ReadAllText(source)))
                    throw new InvalidOperationException("File drops did not import both files into the " + label + " folder under the pointer.");
            }
        }

        void Send(EditorWindow.InputKind kind, DockRect bounds, uint button = 0)
        {
            int x = (int)((bounds.X + bounds.W / 2) * _bounds.Scale);
            int y = (int)((bounds.Y + bounds.H / 2) * _bounds.Scale);
            HandleInput(new(kind, x, y, default, 0, 0, button));
        }

        void WindowClick(ProjectHit hit, bool doubleClick = false)
        {
            var bounds = hit.Bounds;
            int x = (int)((bounds.X + bounds.W / 2) * _bounds.Scale);
            int y = (int)((bounds.Y + bounds.H / 2) * _bounds.Scale);
            _window.InjectPointer(doubleClick ? EditorWindow.InputKind.PointerDoubleClick : EditorWindow.InputKind.PointerDown, x, y);
            _window.InjectPointer(EditorWindow.InputKind.PointerUp, x, y);
            _window.Update(out _, out _);
            while (_window.Read(out var input)) HandleInput(input);
        }

        void OpenFolder(Guid id)
        {
            Guid from = _assetFolder;
            var folder = Find(id);
            Click(folder);
            if (_assetFolder != from || workspace.Selection?.Id != id)
                throw new InvalidOperationException("A single click should select the folder asset.");
            Click(folder);
            if (_assetFolder != id) throw new InvalidOperationException("A double-click did not open the folder.");
        }

        void Click(ProjectHit hit) => ClickBounds(hit.Bounds);

        void ClickBounds(DockRect bounds)
        {
            int x = (int)((bounds.X + bounds.W / 2) * _bounds.Scale);
            int y = (int)((bounds.Y + bounds.H / 2) * _bounds.Scale);
            HandleInput(new(EditorWindow.InputKind.PointerDown, x, y, default, 0, 0, 0));
            HandleInput(new(EditorWindow.InputKind.PointerUp, x, y, default, 0, 0, 0));
            HandleInput(new(EditorWindow.InputKind.PointerCancel, 0, 0, default, 0, 0, 0));
        }
    }

    private void VerifyProjectImageBudget()
    {
        // A maximized grid can display more captions than the draw service can bind separately.
        _renderer.RenderEditorFrame(() =>
        {
            _window.Begin();
            for (int index = 0; index < 144; ++index)
                _window.Paint(6 + index % 8 * 85, 6 + index / 8 * 21, 80, 21, Ink, $"Asset {index:000}", EditorUI.Theme.Font);
            _window.Commit(_native.RenderingService, _viewport, 0, 0, 0, 0, 0, 0, game: false);
        });
        if (!_renderer.IsConnected)
            throw new InvalidOperationException(_renderer.LastError ?? "A large Project grid exceeded the renderer's image budget.");
    }

    private void VerifyViewportTools()
    {
        var originalGame = _gameView.Settings;
        var camera = _document.Editor.SceneCameraData;
        var originalCamera = camera.Settings;
        bool originalUi = _sceneUiPreview;
        OpenDockPanel("scene");
        Render();
        VerifyScenePalette();
        if (_document.Selection != null) _document.Selection = null;
        ClickTool("2D");
        if (!camera.Is2D || !camera.IsOrthographic) throw new InvalidOperationException("Scene 2D did not change the projection.");
        ClickTool("Axes ▾");
        ClickMenu("Top");
        if (_sceneDirection != SceneViewDirection.Top || camera.Is2D)
            throw new InvalidOperationException("The Scene axis menu did not align the camera.");
        ClickTool("UI");
        if (_sceneUiPreview == originalUi) throw new InvalidOperationException("The Scene UI button did not toggle preview.");
        ClickTool("Gizmos ▾");
        ClickMenu("Camera");
        string cameraLayer = EditorLayers.GetComponentId(typeof(Camera));
        if (_editorLayers.IsVisible(cameraLayer)) throw new InvalidOperationException("The Scene Gizmos menu could not hide camera icons.");
        _editorLayers.SetVisible(cameraLayer, true);
        ClickTool("Camera ▾");
        ClickMenu("Field of View", prefix: true);
        Type("61");
        if (camera.Settings.FieldOfViewDegrees != 61) throw new InvalidOperationException("The Scene camera menu did not change the FOV.");
        Click(_dockViewport);
        HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.E, 0, 0, 0));
        if (_gizmoMode != SceneGizmoMode.Rotate) throw new InvalidOperationException("Scene tool hotkeys did not reach the viewport.");
        VerifySceneFly();
        SelectSceneTool(SceneGizmoMode.Move);
        camera.Reset();
        SaveSceneCamera(originalCamera);
        SetSceneUiPreview(originalUi);

        OpenDockPanel("game");
        ClickTool("Display 1 ▾");
        ClickMenu("Display 2");
        Render();
        if (_gameView.Settings.Display != 1 || _gameCameraAvailable)
            throw new InvalidOperationException("Game display selection did not apply to the active camera display.");
        ClickTool("Size ▾");
        ClickMenu("Custom Resolution…");
        Type("800 600");
        Render();
        if (!_game || _renderWidth != 800 || _renderHeight != 600)
            throw new InvalidOperationException("Game's custom resolution did not resize the render output.");
        ClickTool("Fit ▾");
        ClickMenu("0.5×");
        Render();
        if (_viewportWidth != 400 || _viewportHeight != 300 || _renderWidth != 800 || _renderHeight != 600)
            throw new InvalidOperationException("Game scale did not resize presentation independently of render output.");
        if (FindDockPanel("stats") is { } existingStats)
        {
            RemoveDockPanel(existingStats.Tree, existingStats.Group, "stats");
            _dirty = true;
        }
        ClickTool("Stats");
        if (FindDockPanel("stats") is not { } stats || stats.Tree == _dockLayout.Main)
            throw new InvalidOperationException("Game Stats did not open a floating native statistics panel.");
        var samplesWait = System.Diagnostics.Stopwatch.StartNew();
        while (_statsHistory.Summarize() == null && samplesWait.Elapsed < TimeSpan.FromSeconds(3))
        {
            while (_posted.TryDequeue(out var action)) action();
            _renderer.SendRedraw(_viewport);
            _window.Wait(16);
        }
        var rows = RenderingStatsRows();
        if (!rows.Any(row => row.Label == "Renderer FPS" && row.Value is not (null or "Unavailable")) ||
            !rows.Any(row => row.Label == "Frame interval · p95") ||
            !rows.Any(row => row.Label == "Game viewport" && row.Value != null))
            throw new InvalidOperationException("Game Stats did not show the measured FPS and statistics groups.");
        ClickTool("Stats");
        if (FindDockPanel("stats") != null) throw new InvalidOperationException("Game Stats did not close its floating panel.");
        SaveGameView(originalGame);
        OpenDockPanel("scene");
        Render();

        void VerifyScenePalette()
        {
            var original = _scenePalette;
            var grip = _scenePaletteGrip;
            var gizmos = _viewportButtons.Single(button => button.Label == "Gizmos ▾").Bounds;
            var toggle2D = _viewportButtons.Single(button => button.Label == "2D").Bounds;
            if (original.IsEmpty || original.H <= original.W || original.Y < _dockViewport.Y || gizmos.X <= toggle2D.X)
                throw new InvalidOperationException($"Scene tool layout was misplaced. Palette {original}, view {_dockViewport}, Gizmos {gizmos}, 2D {toggle2D}.");
            Send(EditorWindow.InputKind.PointerDown, grip);
            Send(EditorWindow.InputKind.PointerMove, grip with { X = grip.X + 36, Y = grip.Y + 20 });
            Send(EditorWindow.InputKind.PointerUp, grip with { X = grip.X + 36, Y = grip.Y + 20 });
            Render();
            if (_scenePalette.X < original.X + 30 || _scenePaletteDrag != null)
                throw new InvalidOperationException("Dragging the Scene palette did not move it inside the viewport.");
            Click(_scenePaletteTools.Single(tool => tool.Icon == "Horizontal").Bounds);
            Render();
            if (_scenePalette.W <= _scenePalette.H)
                throw new InvalidOperationException("The Scene palette did not switch to horizontal.");
            Click(_scenePaletteTools.Single(tool => tool.Icon == "Vertical").Bounds);
            _scenePalettePosition = (10, 10);
            Render();
        }

        void VerifySceneFly()
        {
            var pointer = MouseCursor.GetPosition();
            try
            {
                camera.Reset();
                Send(EditorWindow.InputKind.PointerDown, _dockViewport, 1);
                if (_sceneFlyAnchor == null) throw new InvalidOperationException("Right mouse did not start Scene flight.");
                var pivot = camera.Pivot;
                var forward = camera.Pose.Rotation.Forward;
                AdvanceSceneFly(key => key == KeyCode.W, .016);
                double distance = Vector3d.Dot(camera.Pivot - pivot, forward);
                if (distance <= 0) throw new InvalidOperationException("Holding W did not fly forward.");
                pivot = camera.Pivot;
                AdvanceSceneFly(key => key is KeyCode.S or KeyCode.Shift, .016);
                if (Vector3d.Dot(camera.Pivot - pivot, forward) >= -distance * 3.9)
                    throw new InvalidOperationException("Holding S and Shift did not fly backward at boosted speed.");
                pivot = camera.Pivot;
                AdvanceSceneFly(key => key == KeyCode.D, .016);
                if (Vector3d.Dot(camera.Pivot - pivot, camera.Pose.Rotation.Right) <= 0)
                    throw new InvalidOperationException("Holding D did not strafe right.");
                HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.W, 0, 0, 0));
                Send(EditorWindow.InputKind.PointerUp, _dockViewport, 1);
                if (_sceneFlyAnchor != null || _gizmoMode != SceneGizmoMode.Rotate || !MouseCursor.GetState(_window.Handle).Visible)
                    throw new InvalidOperationException("Scene flight leaked a hotkey, cursor state, or capture.");
            }
            finally
            {
                StopSceneFly();
                MouseCursor.SetPosition(pointer);
            }
        }

        void Type(string value)
        {
            foreach (char character in value) HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, character, 0, 0));
            HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Enter, 0, 0, 0));
        }

        void ClickTool(string label)
        {
            Render();
            Click(_viewportButtons.Single(button => button.Label == label).Bounds);
        }

        void ClickMenu(string label, bool prefix = false)
        {
            Render();
            string path = ViewportMenuPath + "/" + label;
            Click(_menuHits.Single(item => prefix ? item.Path.StartsWith(path, StringComparison.Ordinal) : item.Path == path).Bounds);
        }

        void Click(DockRect bounds)
        {
            Send(EditorWindow.InputKind.PointerDown, bounds);
            Send(EditorWindow.InputKind.PointerUp, bounds);
        }

        void Send(EditorWindow.InputKind kind, DockRect bounds, uint button = 0)
        {
            int x = (int)((bounds.X + bounds.W / 2) * _bounds.Scale);
            int y = (int)((bounds.Y + bounds.H / 2) * _bounds.Scale);
            HandleInput(new(kind, x, y, default, 0, 0, button));
        }
    }

    private void VerifyMultipleDockWindows()
    {
        OpenDockPanel("scene");
        Render();
        var mainBounds = _mainSurface.Bounds;
        VerifyInteractiveResize(_mainSurface, mainBounds.Width - 72, mainBounds.Height - 48);
        VerifyInteractiveResize(_mainSurface, mainBounds.Width, mainBounds.Height);
        var divider = _splitters.First(item => item.Split.Direction == SplitDirection.Horizontal);
        float scale = mainBounds.Scale;
        var gripPoint = ((int)MathF.Round((divider.Grip.X - 2) * scale),
            (int)MathF.Round((divider.Grip.Y + divider.Grip.H / 2) * scale));
        double originalRatio = divider.Split.Ratio;
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerDown, gripPoint);
        var movedGrip = (gripPoint.Item1 + (int)MathF.Round(16 * scale), gripPoint.Item2);
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerMove, movedGrip);
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerUp, movedGrip);
        if (Math.Abs(divider.Grip.W - 1) > 0.001f || divider.Split.Ratio <= originalRatio)
            throw new InvalidOperationException("The thin dock divider could not be dragged from its wider hit area.");
        divider.Split.Ratio = originalRatio;
        Render();
        var gameTab = _dockTabs.Single(tab => tab.Id == "game");
        var start = TabPoint(gameTab, _mainSurface);
        var outside = (X: (int)_bounds.Width + 38, Y: (int)(125 * _bounds.Scale));
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerDown, start);
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerMove, outside);
        if (_dockDrag is not { Started: true })
            throw new InvalidOperationException("The native tab press did not start a captured drag.");
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerUp, outside);
        Render();
        var gamePanel = FindDockPanel("game") ?? throw new InvalidOperationException("Floating the Game tab lost it.");
        var child = SurfaceFor(gamePanel.Tree) ?? throw new InvalidOperationException("The Game tab did not create a native surface.");
        if (child.IsMain || !child.Window.IsOwnedBy(_mainSurface.Window) || child.Window.Handle == _mainSurface.Window.Handle ||
            _mainSurface.Game || !child.Game || _mainSurface.ViewportWidth == 0 || child.ViewportWidth == 0)
            throw new InvalidOperationException("Main Scene and the owned Game window were not laid out independently.");
        ulong mainThread = EditorNativeServices.PresentationThread(_mainSurface.RenderingService);
        ulong childThread = EditorNativeServices.PresentationThread(child.RenderingService);
        if (mainThread == 0 || childThread == 0 || mainThread == childThread || _native.AttachedViewports != 2)
            throw new InvalidOperationException("Main and child did not receive different native render workers.");
        var previousMain = EditorNativeServices.PresentedFrames(_mainSurface.RenderingService);
        WaitUntil(() => EditorNativeServices.PresentedFrames(child.RenderingService) > 0 &&
            EditorNativeServices.PresentedFrames(_mainSurface.RenderingService) > previousMain,
            "Main Scene and Game did not both present frames.");

        var childBounds = child.Bounds;
        VerifyInteractiveResize(child, childBounds.Width + 32, childBounds.Height + 20);

        if (!EditorNativeServices.SetWindowWorkerVisible(child.RenderingService, child.Viewport, false))
            throw new InvalidOperationException("The floating worker could not suspend its surface.");
        previousMain = EditorNativeServices.PresentedFrames(_mainSurface.RenderingService);
        ulong previousChild = EditorNativeServices.PresentedFrames(child.RenderingService);
        WaitUntil(() => EditorNativeServices.PresentedFrames(_mainSurface.RenderingService) >= previousMain + 2,
            "The primary renderer stopped while the child surface was hidden.");
        if (EditorNativeServices.PresentedFrames(child.RenderingService) != previousChild)
            throw new InvalidOperationException("The hidden floating surface presented unexpectedly.");

        var originalBounds = child.Bounds;
        child.Window.Resize(originalBounds.Width + 64, originalBounds.Height + 40);
        if (!EditorNativeServices.SetWindowWorkerVisible(child.RenderingService, child.Viewport, true))
            throw new InvalidOperationException("The child surface could not resume.");
        PollFloatingWindows(_mainSurface.Window.UiScale);
        Render();
        WaitUntil(() => EditorNativeServices.PresentedFrames(child.RenderingService) > previousChild,
            "The resized floating Game window did not resume presenting.");
        if (child.Bounds == originalBounds || !_dockLayout.Floating.Single().Bounds.ScreenPixels)
            throw new InvalidOperationException("The owned window resize was not persisted in screen coordinates.");

        StartPlay();
        WaitUntil(() => _play.State == EditorPlayState.Playing, "Play could not start with Game in an owned window.");
        UpdateGameWindowInput();
        if (child.Window.IsForeground && _renderer.GameInputBinding != child.Viewport)
            throw new InvalidOperationException("Play input did not follow the focused owned Game viewport.");
        _livePlay!.AdvanceFrame();
        Render();
        WaitUntil(() => child.LastTiming is { RuntimeActive: true },
            "The owned renderer did not receive the shared Play frame and timing.");
        FinishOnUi(_play.StopAsync());
        Render();

        var floatingTab = child.DockTabs.Single(tab => tab.Id == "game");
        _mainSurface.Window.Activate();
        var mainPoint = FindVisibleMainTab();
        if (mainPoint == default)
        {
            child.Window.Resize(360, 260);
            PollFloatingWindows(_mainSurface.Window.UiScale);
            Render();
            floatingTab = child.DockTabs.Single(tab => tab.Id == "game");
            mainPoint = FindVisibleMainTab();
        }
        if (mainPoint == default)
            throw new InvalidOperationException($"No visible tab beside the owned test window. Main={_mainSurface.Window.WindowPlacement}, floating={child.Window.WindowPlacement}.");
        var end = child.Window.ToClient(mainPoint.X, mainPoint.Y);
        SendPointer(child, EditorWindow.InputKind.PointerDown, TabPoint(floatingTab, child));
        SendPointer(child, EditorWindow.InputKind.PointerMove, end);
        if (_dockDrag?.Target is not { Position: DockPosition.Tab } target || target.Surface != _mainSurface)
            throw new InvalidOperationException("The floating window drag did not preview a tab insertion in the main window.");
        SendPointer(child, EditorWindow.InputKind.PointerUp, end);
        Render();
        if (_floatingSurfaces.Count != 0 || _native.AttachedViewports != 1 ||
            FindDockPanel("game")?.Tree != _dockLayout.Main || _mainSurface.Window.Handle == 0)
            throw new InvalidOperationException("Redocking Game did not close only its owned window and renderer.");
        OpenDockPanel("scene");
        Render();

        var locked = _dockTabs.Single(tab => tab.Id == "game");
        locked.Area.Group.SetLocked("game", true);
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerDown, TabPoint(locked, _mainSurface));
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerMove, outside);
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerUp, outside);
        if (FindDockPanel("game")?.Group != locked.Area.Group || _floatingSurfaces.Count != 0)
            throw new InvalidOperationException("Dragging a locked tab changed its position.");
        locked.Area.Group.SetLocked("game", false);

        var sceneArea = _dockAreas.Single(area => area.Group.IndexOf("scene") >= 0);
        var guide = GuideButton(DockGuideBounds(sceneArea.Bounds), DockPosition.Bottom);
        var splitPoint = ((int)((guide.X + guide.W / 2) * _bounds.Scale), (int)((guide.Y + guide.H / 2) * _bounds.Scale));
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerDown, TabPoint(locked, _mainSurface));
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerMove, splitPoint);
        if (_dockDrag?.Target is not { Position: DockPosition.Bottom } split || split.Group != sceneArea.Group)
            throw new InvalidOperationException("The native docking guide did not preview a split below the target pane.");
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerUp, splitPoint);
        if (FindDockPanel("game")?.Group == sceneArea.Group || FindDockPanel("game")?.Tree != _dockLayout.Main)
            throw new InvalidOperationException("Releasing on a side guide did not split the target pane.");
        Render();

        var splitTab = _dockTabs.Single(tab => tab.Id == "game");
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerDown, TabPoint(splitTab, _mainSurface));
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerMove, outside);
        SendPointer(_mainSurface, EditorWindow.InputKind.PointerUp, outside);
        Render();
        var pinWindow = _floatingSurfaces.Values.Single();
        var pinTab = pinWindow.DockTabs.Single(tab => tab.Id == "game");
        var pin = ((int)((pinTab.Area.Bounds.Right - 68) * pinWindow.Bounds.Scale),
            (int)((pinTab.Bounds.Y + 15) * pinWindow.Bounds.Scale));
        SendPointer(pinWindow, EditorWindow.InputKind.PointerDown, pin);
        SendPointer(pinWindow, EditorWindow.InputKind.PointerUp, pin);
        Render();
        if (_floatingSurfaces.Count != 0 || FindDockPanel("game")?.Tree != _dockLayout.Main)
            throw new InvalidOperationException("The pin button did not return the floating tab to the main window.");
        OpenDockPanel("scene");
        Render();

        void VerifyInteractiveResize(DockSurface surface, uint width, uint height)
        {
            const uint enterSizeMove = 0x0231, exitSizeMove = 0x0232;
            var before = surface.Bounds;
            float tabHeight = surface.DockTabs.First().Bounds.H;
            ulong presented = EditorNativeServices.PresentedFrames(surface.RenderingService);
            SendWindowMessage(surface.Window.Handle, enterSizeMove, 0, 0);
            try
            {
                surface.Window.Resize(width, height);
                if (surface.Bounds == before || surface.Bounds.Scale != before.Scale ||
                    surface.DockTabs.First().Bounds.H != tabHeight)
                    throw new InvalidOperationException("Interactive resizing did not reflow the dock at the existing UI scale.");
                WaitUntil(() =>
                {
                    surface.Window.Update(out _, out _);
                    return EditorNativeServices.PresentedFrames(surface.RenderingService) > presented;
                }, "The resized dock did not present during interactive resizing.");
            }
            finally { SendWindowMessage(surface.Window.Handle, exitSizeMove, 0, 0); }
        }

        (int X, int Y) FindVisibleMainTab() =>
            _mainSurface.DockTabs.OrderByDescending(tab => tab.Id == "scene")
                .Where(tab => !tab.Bounds.IsEmpty)
                .SelectMany(tab => new[] { 0.15f, 0.5f, 0.85f }.Select(fraction => _mainSurface.Window.ToScreen(
                    (int)((tab.Bounds.X + tab.Bounds.W * fraction) * _mainSurface.Bounds.Scale),
                    (int)((tab.Bounds.Y + tab.Bounds.H / 2) * _mainSurface.Bounds.Scale))))
                .FirstOrDefault(point => DockSurfaceAt(point) == _mainSurface);

        static (int X, int Y) TabPoint(DockTab tab, DockSurface surface) =>
            ((int)((tab.Bounds.X + tab.Bounds.W / 2) * surface.Bounds.Scale),
             (int)((tab.Bounds.Y + tab.Bounds.H / 2) * surface.Bounds.Scale));

        void SendPointer(DockSurface surface, EditorWindow.InputKind kind, (int X, int Y) point)
        {
            surface.Window.InjectPointer(kind, point.X, point.Y);
            var previous = _surface;
            try
            {
                _surface = surface;
                if (!surface.Window.Update(out var bounds, out bool expose))
                    throw new InvalidOperationException("A docking test surface closed while handling input.");
                UpdateSurfaceBounds(bounds, expose);
                while (surface.Window.Read(out var input)) HandleInput(input);
            }
            finally { _surface = previous; }
        }

        void WaitUntil(Func<bool> done, string error)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException(error);
                _native.DrainWindowEvents();
                while (_posted.TryDequeue(out var action)) action();
                _renderer.SendRedraw(_mainSurface.Viewport);
                _mainSurface.Window.Wait(16);
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendWindowMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow", ExactSpelling = true)]
    private static extern uint GetWindowDpi(nint window);

    private void VerifyNativeInspectors()
    {
        using var scope = _document.EnterScope();
        var editor = _document.Editor;
        var camera = _document.Scene.Objects.Select(owner => owner.GetComponent<Camera>()).OfType<Camera>().First();
        var owner = camera.gameObject;
        editor.Select(owner);
        OpenDockPanel("inspector");
        Render();
        var view = _objectInspectorView ?? throw new InvalidOperationException("The selected camera did not get an Inspector.");
        var rows = view.Fields.Visible().Select(item => item.Row).ToArray();
        if (!rows.Any(row => row is { Title: "Local Rotation (°)", Kind: InspectorKind.Tuple }) ||
            !rows.Any(row => row is { Title: "Culling Mask", Kind: InspectorKind.Choice }) ||
            !rows.Any(row => row is { Title: "Background", Kind: InspectorKind.Color }))
            throw new InvalidOperationException("The Transform and Camera did not use their registered Inspector layouts.");

        var projection = rows.Single(row => row is { Title: "Projection", Kind: InspectorKind.Choice });
        var options = projection.Options!();
        string originalProjection = projection.Read!();
        options.Single(option => option.Name.Contains("Orthographic", StringComparison.Ordinal)).Apply();
        if (!camera.IsOrthographic || !view.Fields.Visible().Any(item => item.Row.Title == "Orthographic Size") ||
            view.Fields.Visible().Any(item => item.Row.Title == "Field of View (°)"))
            throw new InvalidOperationException("Changing camera projection did not update the visible Inspector fields.");
        options.Single(option => option.Name == originalProjection).Apply();

        var area = _dockAreas.Single(item => item.Group.SelectedTab == "inspector");
        string originalName = owner.Name;
        int x = (int)((area.Bounds.X + 50) * _bounds.Scale);
        int y = (int)((area.Bounds.Y + DockTabHeight + 14) * _bounds.Scale);
        HandleInput(new(EditorWindow.InputKind.PointerDown, x, y, default, 0, 0, 0));
        HandleInput(new(EditorWindow.InputKind.PointerUp, x, y, default, 0, 0, 0));
        if (_edit == null || _surface.InlineInspectorEdit == null)
            throw new InvalidOperationException("The Inspector object name did not focus its inline editor.");
        foreach (char character in "Inspector Smoke Camera")
            HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, character, 0, 0));
        HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Enter, 0, 0, 0));
        if (owner.Name != "Inspector Smoke Camera" || _edit != null)
            throw new InvalidOperationException("The Inspector inline editor did not write the object name.");
        editor.Rename(owner, originalName);

        var script = SceneComponentRegistry.ComponentMenuEntries.FirstOrDefault(entry => entry.ComponentType.Name == "NativeSmokeBehaviour")?.Registration;
        if (script == null) throw new InvalidOperationException("The Inspector fixture component was not registered.");
        editor.AddComponent(owner, script);
        var component = owner.Components.Single(item => item.GetType() == script.ComponentType);
        Render();
        var extensionRows = _objectInspectorView!.Fields.Visible().Select(item => item.Row).ToArray();
        if (!extensionRows.Any(row => row.Title == "Project Smoke Component") ||
            !extensionRows.Any(row => row.Title == "Project Inspector Fields") ||
            extensionRows.SingleOrDefault(row => row.Title == "Component Active")?.Action is not { } toggle)
            throw new InvalidOperationException("The project Inspector registration did not render its nested fields.");
        bool originalEnabled = component.enabled;
        toggle();
        if (component.enabled == originalEnabled)
            throw new InvalidOperationException("The registered component Inspector could not update its fields.");
        editor.RemoveComponent(owner, component);
        editor.Select(null);
        OpenDockPanel("scene");
        Render();
    }

    private void HoverContextRow(string path, string expectedGroup)
    {
        var row = _menuHits.Single(hit => hit.IsSubmenuItem && hit.Path == path).Bounds;
        HandleInput(new(EditorWindow.InputKind.PointerMove,
            (int)((row.X + row.W / 2) * _bounds.Scale), (int)((row.Y + row.H / 2) * _bounds.Scale), default, 0, 0, 0));
        Render();
        if (_openMenuPath != expectedGroup || _menuPopups.Count == 0 || _menuPopups[^1].Path != expectedGroup)
            throw new InvalidOperationException($"Hovering '{path}' should leave '{expectedGroup}' open, got '{_openMenuPath}'.");
    }

    private void VerifyHierarchyMenu()
    {
        using var scope = _document.EnterScope();
        var editor = _document.Editor;
        var parent = editor.CreateObject();
        var child = editor.CreateObject(parent);
        OpenDockPanel("hierarchy");
        Render();
        var foldout = _hierarchyRows.Single(item => item.Owner == parent).Foldout;
        if (foldout.IsEmpty) throw new InvalidOperationException("The Hierarchy parent has no foldout hit target.");
        Click(foldout);
        Render();
        if (_hierarchyRows.Any(item => item.Owner == child))
            throw new InvalidOperationException("Collapsing the parent did not hide its child.");
        Click(foldout);
        Render();

        var row = _hierarchyRows.Single(item => item.Owner == child).Bounds;
        Click(row, button: 1);
        if (editor.Selection != child || _openMenuPath != HierarchyMenuRoot ||
            _contextMenu?.Entries.Any(item => item.Path == HierarchyMenuRoot + "/Smoke/Fixture Object") != true)
            throw new InvalidOperationException("The Hierarchy right-click did not select its object or include registered creation commands.");
        ClickCommand("Move to Scene Root");
        if (child.Parent != null)
            throw new InvalidOperationException("The Hierarchy context menu did not move the chosen object to the scene root.");

        Render();
        Click(_hierarchyRows.Single(item => item.Owner == child).Bounds, button: 1);
        ClickCommand("Delete");
        if (_document.Scene.Objects.Contains(child))
            throw new InvalidOperationException("The Hierarchy context menu did not delete the chosen object.");
        editor.Delete(parent);
        Render();
        Click(new(_hierarchyContent.X + 20, _hierarchyContent.Bottom - 18, 4, 4), button: 1);
        if (editor.Selection != null || _openMenuPath != HierarchyMenuRoot ||
            _contextMenu?.Entries.Single(item => item.Path == HierarchyMenuRoot + "/Delete").CanExecute != false)
            throw new InvalidOperationException("Right-clicking empty Hierarchy space did not expose the creation menu with object actions disabled.");
        Render();
        HoverContextRow(HierarchyMenuRoot + "/Smoke", HierarchyMenuRoot + "/Smoke");
        HoverContextRow(HierarchyMenuRoot + "/Delete", HierarchyMenuRoot);
        CloseMenus();

        void ClickCommand(string command)
        {
            Render();
            var target = _menuHits.Single(item => item.Path == HierarchyMenuRoot + "/" + command);
            Click(target.Bounds);
        }

        void Click(DockRect target, uint button = 0)
        {
            int x = (int)((target.X + target.W / 2) * _bounds.Scale);
            int y = (int)((target.Y + target.H / 2) * _bounds.Scale);
            HandleInput(new(EditorWindow.InputKind.PointerDown, x, y, default, 0, 0, button));
            HandleInput(new(EditorWindow.InputKind.PointerUp, x, y, default, 0, 0, button));
        }
    }

    private void VerifyDirectSceneSave()
    {
        using var scope = _document.EnterScope();
        var workspace = _document.Workspace;
        var assets = workspace.Project!.Assets;
        var original = workspace.ActiveScene ?? throw new InvalidOperationException("The save test needs an existing scene.");
        var command = _editorMenus.Entries.Single(item => item.Path == "File/Save Scene");
        string occupied = Path.Combine(assets.AssetsDirectory, "Untitled" + AssetCatalog.SceneExtension);
        File.Copy(original.FullPath, occupied);
        try
        {
            workspace.NewScene();
            command.TryExecute();
            var saved = workspace.ActiveScene ?? throw new InvalidOperationException("Save Scene did not register the new scene.");
            if (!File.Exists(saved.FullPath) || !ProjectFiles.PathComparer.Equals(assets.AssetsDirectory, Path.GetDirectoryName(saved.FullPath)) ||
                ProjectFiles.PathComparer.Equals(saved.FullPath, occupied) || !File.ReadAllBytes(original.FullPath).SequenceEqual(File.ReadAllBytes(occupied)))
                throw new InvalidOperationException("Save Scene did not create a uniquely named file under Assets.");

            var added = _document.Editor.CreateObject();
            _document.Editor.Rename(added, "Saved through File menu");
            command.TryExecute();
            if (workspace.ActiveScene?.Id != saved.Id || workspace.HasUnsavedChanges ||
                assets.LoadScene(saved.Id).Find(added.Name) == null)
                throw new InvalidOperationException("Save Scene did not update the active scene in place.");

            var folder = assets.CreateFolder(Guid.Empty, "Moved Scenes");
            assets.Move(saved.Id, folder);
            command.TryExecute();
            var moved = workspace.ActiveScene ?? throw new InvalidOperationException("Save Scene lost its moved scene.");
            if (moved.Id != saved.Id || moved.ParentId != folder || !File.Exists(moved.FullPath))
                throw new InvalidOperationException("Save Scene did not follow the active scene after it moved.");

            File.Move(moved.FullPath, Path.Combine(workspace.Project!.RootDirectory, ".blade", "removed-scene.bladescene"));
            command.TryExecute();
            var recreated = workspace.ActiveScene ?? throw new InvalidOperationException("Save Scene did not replace its missing scene.");
            if (recreated.Id == moved.Id || !File.Exists(recreated.FullPath) || recreated.ParentId != Guid.Empty)
                throw new InvalidOperationException("Save Scene did not create a new asset after the active scene file went missing.");
        }
        finally
        {
            workspace.OpenScene(original.Id);
            OpenDockPanel("scene");
            Render();
        }
    }

    private void VerifyConsolePanel()
    {
        var preferences = _console.Preferences.Copy();
        preferences.CaptureStackTraces();
        ClearConsole();
        try
        {
            EditorDebug.Write("Console fixture log", stackTrace: "");
            EditorDebug.Write("Console fixture warning", EditorLogLevel.Warning, "");
            const string marker = "fixture-stack-only";
            int backgroundThread = Task.Run(() =>
            {
                EditorDebug.Write("Console fixture error", EditorLogLevel.Error,
                    marker + "\n" + string.Join("\n", Enumerable.Range(0, 45).Select(index => $"at Fixture.Frame{index}")));
                return Environment.CurrentManagedThreadId;
            }).GetAwaiter().GetResult();
            OpenDockPanel("console");
            Render();
            if (_console.Counts.Any(count => count != 1) || _surface.Console is not { Search.IsEmpty: false } view ||
                _console.Shown.Length != 3)
                throw new InvalidOperationException("The Console did not lay out its search field and count all levels.");
            var buttons = ToolbarButtons(view);
            Click(buttons[2]);
            Render();
            if (_console.Shown.Any(entry => entry.Level == EditorLogLevel.Warning) || _console.Counts[(int)EditorLogLevel.Warning] != 1)
                throw new InvalidOperationException("The Console warning toggle changed the counters or failed to filter the list.");

            view = _surface.Console!;
            Click(view.Search);
            foreach (char character in marker)
                HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, character, 0, 0));
            Render();
            view = _surface.Console!;
            if (_console.Shown is not [{ Level: EditorLogLevel.Error } error] || error.ThreadId != backgroundThread)
                throw new InvalidOperationException("The Console did not search stack traces or preserve the producer thread.");
            Click(new(view.List.X + 8, view.List.Y + 4, 10, 12));
            Render();
            view = _surface.Console!;
            if (!_console.CopyDetails(false).Contains(marker) || !_console.DetailText.Contains("Console fixture error"))
                throw new InvalidOperationException("Selecting a Console row did not expose its full message and stack trace.");
            Wheel(view.Detail, -1);
            Render();
            if (_console.DetailOffset <= 0)
                throw new InvalidOperationException("The Console detail area did not scroll independently of the list.");
            var splitter = _surface.Console!.Splitter;
            float ratio = _console.ListRatio;
            Pointer(EditorWindow.InputKind.PointerDown, splitter.X + 8, splitter.Y + splitter.H / 2);
            Pointer(EditorWindow.InputKind.PointerMove, splitter.X + 8, splitter.Y - 50);
            Pointer(EditorWindow.InputKind.PointerUp, splitter.X + 8, splitter.Y - 50);
            Render();
            if (_console.ListRatio >= ratio)
                throw new InvalidOperationException("The Console list/detail divider did not resize the panes.");

            buttons = ToolbarButtons(_surface.Console!);
            Click(buttons[^1]);
            Render();
            var settings = _consoleSettings ?? throw new InvalidOperationException("Console Settings did not open.");
            const uint blue = 0xff3a74c2;
            var hexField = _hit[0];
            Click(new(hexField.X, hexField.Y, hexField.W, hexField.H));
            foreach (char character in "#3A74C2")
                HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, character, 0, 0));
            HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Enter, 0, 0, 0));
            Render();
            var stackField = _hit[1];
            Click(new(stackField.X, stackField.Y, stackField.W, stackField.H));
            Render();
            Click(_menuHits.Single(hit => hit.Path == "InspectorOptions/None").Bounds);
            Render();
            if (settings.Draft.Colors[(int)EditorLogLevel.Log] != blue ||
                settings.Draft.StackTraces[(int)EditorLogLevel.Log] != EditorStackTraceMode.None)
                throw new InvalidOperationException("The Console color and stack trace inputs did not update the settings draft.");
            var save = _hit.Last();
            Click(new(save.X, save.Y, save.W, save.H));
            var persisted = ConsolePreferences.Load(_console.SettingsPath);
            if (_consoleSettings != null || persisted.Colors[(int)EditorLogLevel.Log] != blue ||
                EditorDebug.GetStackTraceMode(EditorLogLevel.Log) != EditorStackTraceMode.None ||
                persisted.StackTraces[(int)EditorLogLevel.Log] != EditorStackTraceMode.None)
                throw new InvalidOperationException("Saving Console Settings did not apply and persist per-level preferences.");

            long selected = _console.Selected!.Sequence;
            EditorDebug.Write("Console newer fixture", EditorLogLevel.Error, marker);
            _consolePoll = 0;
            PollConsole();
            Render();
            if (_console.Selected?.Sequence != selected || _console.Shown.Length != 2)
                throw new InvalidOperationException("The Console did not refresh incoming rows while preserving the selected entry.");
            for (int index = 0; index < 60; index++)
                EditorDebug.Write($"Console scrolling fixture {index}", EditorLogLevel.Error, marker);
            _consolePoll = 0;
            PollConsole();
            Render();
            view = _surface.Console!;
            if (_console.ListOffset != _console.Shown.Length - view.VisibleRows)
                throw new InvalidOperationException("Auto scroll did not move to the newest Console row.");
            buttons = ToolbarButtons(view);
            Click(buttons[^2]);
            Render();
            int offset = _console.ListOffset;
            EditorDebug.Write("Console final scrolling fixture", EditorLogLevel.Error, marker);
            _consolePoll = 0;
            PollConsole();
            Render();
            if (_console.AutoScroll || _console.ListOffset != offset)
                throw new InvalidOperationException("Disabling auto scroll did not preserve the Console position.");
            buttons = ToolbarButtons(_surface.Console!);
            Click(buttons[0]);
            Render();
            if (_console.Entries.Length != 0 || _console.Selected != null)
                throw new InvalidOperationException("Clear did not clear the Console list and details together.");
        }
        finally
        {
            CloseConsoleSettings();
            _console.Preferences = preferences;
            preferences.ApplyStackTraces();
            preferences.Save(_console.SettingsPath);
            Array.Fill(_console.VisibleLevels, true);
            _console.AutoScroll = _console.FollowTail = true;
            ResetConsoleSearch();
            InvalidateConsoleFilter();
            OpenDockPanel("scene");
            Render();
        }

        DockRect[] ToolbarButtons(ConsoleLayout view) => _hit
            .Where(hit => view.Content.Contains(hit.X, hit.Y) && hit.Y < view.List.Y)
            .Select(hit => new DockRect(hit.X, hit.Y, hit.W, hit.H)).ToArray();

        void Click(DockRect bounds)
        {
            float x = bounds.X + bounds.W / 2, y = bounds.Y + bounds.H / 2;
            Pointer(EditorWindow.InputKind.PointerDown, x, y);
            Pointer(EditorWindow.InputKind.PointerUp, x, y);
        }
        void Wheel(DockRect bounds, float delta) => HandleInput(new(EditorWindow.InputKind.Wheel,
            (int)((bounds.X + 4) * _bounds.Scale), (int)((bounds.Y + 4) * _bounds.Scale), default, 0, delta, 0));
        void Pointer(EditorWindow.InputKind kind, float x, float y) => HandleInput(new(kind,
            (int)(x * _bounds.Scale), (int)(y * _bounds.Scale), default, 0, 0, 0));
    }

    private void VerifySettingsBrowser()
    {
        var before = _dockLayout.Copy();
        var project = _document.Workspace.Project!;
        var originalApis = ProjectGraphicsApis.Read(project.RootDirectory);
        var originalSettings = project.Settings;
        var browser = _projectSettings;
        var original = _surface;
        try
        {
            Execute("Edit/Project Settings…");
            var place = FindDockPanel(browser.Panel) ?? throw new InvalidOperationException("Project Settings did not open.");
            _surface = SurfaceFor(place.Tree) ?? throw new InvalidOperationException("Missing settings surface.");
            if (browser.Path != "Project/Player" || SettingsNavigation(SettingsScope.Project, "").Any(row => row.Page?.scope == SettingsScope.User) ||
                !SettingsNavigation(SettingsScope.Project, "fixture").Any(row => row.Label == "Extension Page"))
                throw new InvalidOperationException("Settings categories or project search failed.");

            Field("Scripting Backend").Options!().Single(option => option.Name == "AOT").Apply();
            if (EditorProject.Open(project.ManifestPath).Settings.ScriptingBackend != PlayerScriptingBackend.AOT)
                throw new InvalidOperationException("Player scripting backend did not persist.");
            Field("Scripting Backend").Options!().Single(option => option.Name == "JIT").Apply();
            var rate = Field("Target Frame Rate");
            int oldRate = project.Settings.TargetFrameRate;
            if (rate.Write!("1.5") || !rate.Write("73") || EditorProject.Open(project.ManifestPath).Settings.TargetFrameRate != 73)
                throw new InvalidOperationException("Player settings validation or persistence failed.");
            rate.Write(oldRate.ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (!Field("Project Name").Write!(" 星光 Project ") || !Field("Company Name").Write!("Studio & 伙伴") ||
                Field("Version").Write!("1.65536") || Field("Version").Write!("1..2") || !Field("Version").Write!("2.3.4") ||
                Field("Duration (seconds)").Write!("0") || !Field("Duration (seconds)").Write!("1.25"))
                throw new InvalidOperationException("Player identity or startup logo validation failed.");
            var saved = EditorProject.Open(project.ManifestPath).Settings;
            using (var scope = _document.Scene.World!.EnterScope())
                if (saved.ProductName != "星光 Project" || saved.CompanyName != "Studio & 伙伴" ||
                    saved.Version != "2.3.4" || saved.StartupLogoSeconds != 1.25 ||
                    Application.productName != saved.ProductName || Application.companyName != saved.CompanyName ||
                    Application.version != saved.Version)
                    throw new InvalidOperationException("Player settings were not available to the active World.");
            if (!Field("Project Name").Write!("") || project.Settings.DisplayName(project.Name) != project.Name)
                throw new InvalidOperationException("Cannot reset the Player display name.");
            string previewIcon = Path.Combine(project.RootDirectory, ".blade", "preview.ico");
            using (var icon = System.Drawing.Icon.ExtractAssociatedIcon(Path.Combine(AppContext.BaseDirectory, "BladeEditor.exe")))
            using (var stream = File.Create(previewIcon))
                icon!.Save(stream);
            PlayerBranding.Import(project.RootDirectory, previewIcon, true);
            PlayerBranding.Import(project.RootDirectory, Path.Combine(AppContext.BaseDirectory, "Resources", "ProjectIcons", "Image.png"), false);
            SaveEditorProjectSettings(project, project.Settings with { UsePlayerIcon = true, ShowStartupLogo = true });
            if (BuildSettingsFields(browser, browser.Active!, "").Visible().Count(i => i.Row.Preview != null) != 2 ||
                ProjectManagerWindow.ProjectIcon(project.RootDirectory) == null)
                throw new InvalidOperationException("Player icon or startup logo preview is missing.");
            Field("Preview").Action!();
            Field("Show Startup Logo").Action!();
            Field("Remove Icon").Action!();
            if (project.Settings.UsePlayerIcon || project.Settings.ShowStartupLogo ||
                ProjectManagerWindow.ProjectIcon(project.RootDirectory) != null)
                throw new InvalidOperationException("Cannot turn off Player images.");

            var width = Field("Window Width");
            var height = Field("Window Height");
            if (width.Write!("0") || width.Write("100.5") || height.Write!("-1") || height.Write("16385") ||
                !width.Write("1440") || !height.Write("810"))
                throw new InvalidOperationException("Initial window dimension validation failed.");
            Field("Borderless").Action!();
            var savedWindow = EditorProject.Open(project.ManifestPath).Settings.InitialWindow;
            if (savedWindow.Width != 1440 || savedWindow.Height != 810 ||
                savedWindow.Borderless == originalSettings.InitialWindow.Borderless)
                throw new InvalidOperationException("Initial Player window settings did not round-trip.");
            SaveEditorProjectSettings(project, originalSettings);

            Select("Project/Tags and Layers");
            if (!Field("Layer 31").Write!("Settings Smoke") || EditorProject.Open(project.ManifestPath).Settings.LayerNames[31] != "Settings Smoke")
                throw new InvalidOperationException("Layer changes did not reach the project.");
            Select("Project/Graphics APIs");
            if (!Field("Auto Graphics API").Selected!()) Field("Auto Graphics API").Action!();
            Field("Auto Graphics API").Action!();
            Field("Move Down").Action!();
            if (ProjectGraphicsApis.Read(project.RootDirectory)?.First() != ProjectGraphicsApis.Available[1])
                throw new InvalidOperationException("Graphics API buttons did not save the selected order.");
            Field("Auto Graphics API").Action!();

            Select(GraphicsSettingsPath);
            Field("Bloom").Action!();
            if (!Field("Bloom Intensity").Write!("0.6") ||
                BladeEngine.Rendering.RenderPipelineAsset.Load(PipelinePath).Features.OfType<BladeEngine.Rendering.BloomFeature>()
                    .Single().Intensity != 0.6f)
                throw new InvalidOperationException("Graphics did not save its Bloom configuration.");
            Field("Bloom").Action!();
            Field("Extension Page").Action!();
            Render();
            if (Field("Jump").Host == null) throw new InvalidOperationException("Missing settings extension host.");
            var button = _hit.Single(hit => hit.X > browser.Navigation.Right && hit.H == 21);
            Click(button.X + 4, button.Y + 4);
            if (browser.Path != "Project/Player") throw new InvalidOperationException("The settings callback lost its extension context.");
            Select(FsrSettingsPath);
            Field("FSR mode").Options!().Single(option => option.Name == "Quality").Apply();
            if (BladeEngine.Rendering.RenderPipelineAsset.Load(PipelinePath).Settings.FsrMode != BladeEngine.Rendering.RenderPipelineFsrMode.Quality)
                throw new InvalidOperationException("AMD FSR did not persist the new mode.");
            Field("FSR mode").Options!().Single(option => option.Name == "Disabled").Apply();
            Select("Project/Graphics/Global Illumination");
            _ = Field("Viewport Diagnostics");
            Field("Probe Spacing (m)").Write!("3");
            Field("Save Global Illumination settings").Action!();
            if (GlobalIlluminationSettings.Load(GiPath).ProbeSpacing != 3)
                throw new InvalidOperationException("Failed to save Global Illumination. " + _giStatus);
            Execute("Edit/Settings/Smoke/General");
            if (browser.Path != "Smoke/General" || FindDockPanel("settings/Smoke/General") != null)
                throw new InvalidOperationException("An extension settings shortcut opened the wrong panel.");
            _ = Field("Smoke settings");
            Select("Smoke/General/Child");
            _ = Field("Nested settings");

            Click(browser.SearchBox.X + 10, browser.SearchBox.Y + 10);
            foreach (char character in "native aa")
                HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, character, 0, 0));
            Render();
            if (browser.Active?.settingsPath != FsrSettingsPath)
                throw new InvalidOperationException("Live settings search did not select the matching page.");
            HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Enter, 0, 0, 0));
            Click(browser.SearchBox.Right + 12, browser.SearchBox.Y + 12);
            if (browser.Search.Length != 0) throw new InvalidOperationException("Settings search did not clear.");

            int opened = 0, closed = 0;
            using (var scope = _editorSettings.CreateScope())
            {
                scope.Register(new SettingsProvider("Project/Temporary", SettingsScope.Project)
                {
                    activateHandler = _ => opened++, deactivateHandler = () => closed++
                });
                scope.OpenProjectSettings("Project/Temporary");
                Render();
            }
            Render();
            if (opened != 1 || closed != 1 || browser.Active == null || browser.Path == "Project/Temporary")
                throw new InvalidOperationException("An unloaded settings page did not release its callbacks.");
            _window.Resize((uint)(390 * _bounds.Scale), _bounds.Height);
            PollFloatingWindows(_mainSurface.Window.UiScale);
            Render();
            if (!browser.Navigation.IsEmpty) throw new InvalidOperationException("The settings browser did not collapse.");
            var categories = _hit.Single(hit => hit.X == 8 && hit.H == 26 && hit.W > 200);
            Click(categories.X + 8, categories.Y + 12);
            Select("Project/Player");
            if (!browser.Navigation.IsEmpty) throw new InvalidOperationException("A narrow settings window did not return to its form.");
            Execute("Edit/Preferences…");
            if (_preferences.Active?.settingsPath != "Preferences/General" || _preferences.Active.scope != SettingsScope.User)
                throw new InvalidOperationException("User preferences did not open separately.");
            string preferencesPath = Path.Combine(project.RootDirectory, ".blade", "font-test.json");
            using (EditorPrefs.UseStorage(preferencesPath))
            {
                ShowSettings(SettingsScope.User, "Preferences/Appearance");
                Render();
                var size = BuildSettingsFields(_preferences, _preferences.Active!, "").Visible()
                    .Single(item => item.Row.Title == "Font Size (pt)").Row;
                float beforeWidth = _window.MeasureTextWidth("Inspector", EditorUI.Theme.Font);
                if (size.Read!() != "10.0" || size.Write!("NaN") || size.Write("12.1") || size.Write("7.4") ||
                    !size.Write("10.1") || size.Read() != "10.1")
                    throw new InvalidOperationException("Editor point size validation failed.");
                Render();
                if (_window.MeasureTextWidth("Inspector", EditorUI.Theme.Font) <= beforeWidth)
                    throw new InvalidOperationException("Editor text did not resize at a tenth of a point.");
                if (!size.Write("10.25") || size.Read() != "10.3")
                    throw new InvalidOperationException("Editor point size rounding failed.");
            }
            using (EditorPrefs.UseStorage(preferencesPath))
                if (EditorFontSize.Points != 10.3f) throw new InvalidOperationException("Editor point size did not persist.");
        }
        finally
        {
            _surface = original;
            ProjectGraphicsApis.Save(project.RootDirectory, originalApis);
            _document.Workspace.SaveProjectSettings(originalSettings);
            ApplyDockLayout(before);
            Render();
        }

        void Execute(string path)
        {
            if (!_editorMenus.Entries.Single(entry => entry.Path == path).TryExecute())
                throw new InvalidOperationException($"Menu did not execute: {path}");
            Render();
        }

        InspectorFields.Row Field(string title) => BuildSettingsFields(browser, browser.Active!, browser.Search)
            .Visible().SingleOrDefault(item => item.Row.Title == title).Row ??
            throw new InvalidOperationException($"Missing settings field '{title}' on '{browser.Path}'.");

        void Select(string path)
        {
            var rows = SettingsNavigation(SettingsScope.Project, "");
            int index = rows.FindIndex(row => row.Path == path && row.Page != null);
            if (index < 0) throw new InvalidOperationException($"Missing settings button: {path}");
            Click(browser.Navigation.X + 80, browser.Navigation.Y + (index - browser.Top) * 28 + 12);
            if (browser.Active?.settingsPath != path) throw new InvalidOperationException($"Settings button did not activate: {path}");
        }

        void Click(float x, float y)
        {
            HandleInput(new(EditorWindow.InputKind.PointerUp, (int)(x * _bounds.Scale), (int)(y * _bounds.Scale), default, 0, 0, 0));
            Render();
        }
    }

    private void VerifyNativeMenus()
    {
        var paths = _editorMenus.Entries.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        string[] expected =
        [
            "File/Project Manager…", "File/Build…", "Edit/Project Settings…", "Edit/Settings/Smoke/General",
            "GameObject/Terrain/Edit Terrain", "Assets/Create/Rendering/Material…",
            "Assets/Create/C#/Assembly Definition…", "Assets/Lock Assembly Reload",
            "Assets/Create/Smoke/Fixture", "Assets/Compile C# Scripts", "Scene/Transform Precision/Double", "Window/Native Smoke",
            "Window/Analysis/Rendering Stats", "Layout/Save Layout…", "Smoke/Nested/Open Native Panel"
        ];
        string[] invalid = ["Window/Build", "Window/Settings", "Window/Create Asset", "Window/Save Layout…",
            "Window/General", "Window/Projects", "File/Open Project…", "File/New Project…"];
        if (expected.Any(path => !paths.Contains(path)) || invalid.Any(paths.Contains) || _dockPanels.ContainsKey("launcher"))
            throw new InvalidOperationException("A native top-level command was registered in the wrong menu.");

        const float narrowWidth = 220;
        var narrow = LayoutMenuBar(narrowWidth);
        var window = narrow.Headings.Single(item => item.Item.Path == "Window");
        int rootCount = paths.Select(path => path.Split('/')[0]).Distinct(StringComparer.Ordinal).Count();
        if (narrow.Headings.Count != rootCount || window.Bounds.Y == 0 || window.Lines is not ["Window"] ||
            window.Bounds.W < MeasureMenuText("Window") + MenuHeadingPadding * 2 ||
            narrow.Headings.Any(item => item.Bounds.Right > narrowWidth))
            throw new InvalidOperationException("The native menu bar did not keep full-size entries at narrow widths.");

        ClickMenu("Window");
        Render();
        var analysis = _menuHits.Single(item => item.Path == "Window/Analysis" && item.IsSubmenuItem);
        HandleInput(new(EditorWindow.InputKind.PointerMove,
            (int)((analysis.Bounds.X + analysis.Bounds.W / 2) * _bounds.Scale),
            (int)((analysis.Bounds.Y + analysis.Bounds.H / 2) * _bounds.Scale), default, 0, 0, 0));
        if (_hoveredSubmenuPath != analysis.Path || !_dirty)
            throw new InvalidOperationException("The native submenu did not redraw the hovered item.");
        HandleInput(new(EditorWindow.InputKind.PointerLeave, 0, 0, default, 0, 0, 0));
        if (_hoveredSubmenuPath != null)
            throw new InvalidOperationException("A submenu item stayed hovered after the pointer left.");

        ClickMenu("Window/Analysis");
        ClickMenu("Window/Analysis/Rendering Stats");
        if (MenuOpen || FindDockPanel("stats")?.Group.SelectedTab != "stats")
            throw new InvalidOperationException("The Window menu did not open its registered panel.");

        ClickMenu("Smoke");
        ClickMenu("Smoke/Nested");
        ClickMenu("Smoke/Nested/Open Native Panel");
        if (MenuOpen || FindDockPanel("native-smoke")?.Group.SelectedTab != "native-smoke")
            throw new InvalidOperationException("The native menu did not execute the project extension command.");

        var layout = _dockLayout;
        int attached = _native.AttachedViewports;
        string testRoot = _document.Workspace.Project!.RootDirectory;
        _projectTablePath = Path.Combine(testRoot, ".blade", "project-manager-smoke.json");
        var table = new EditorProjectTable(_projectTablePath);
        table.FinishScan(testRoot, []);
        try
        {
            ClickMenu("File");
            ClickMenu("File/Project Manager…");
            if (_projectManager is not { } manager || !manager.Poll() ||
                _native.AttachedViewports != attached + 1 || !ReferenceEquals(layout, _dockLayout))
                throw new InvalidOperationException("The project manager did not open separately from the Editor layout.");
            manager.VerifyProjectList(_document.Workspace.Project.ManifestPath);
            table.Load();
            if (table.NeedsScan(testRoot) || table.Projects.Count != 0)
                throw new InvalidOperationException("Project Manager failed to persist an empty list.");
        }
        finally { CloseProjectManager(); _projectTablePath = null; }
        if (_native.AttachedViewports != attached)
            throw new InvalidOperationException("Closing the project manager did not release its rendering window.");

        void ClickMenu(string path)
        {
            Render();
            var hit = _menuHits.Single(item => item.Path == path && item.Activate != null);
            int x = (int)((hit.Bounds.X + hit.Bounds.W / 2) * _bounds.Scale);
            int y = (int)((hit.Bounds.Y + hit.Bounds.H / 2) * _bounds.Scale);
            HandleInput(new(EditorWindow.InputKind.PointerUp, x, y, default, 0, 0, 0));
        }
    }

    private void VerifyEditorUI()
    {
        Click(control => ReferenceEquals(control.Element, _handlesLayer));
        using var persisted = new EditorLayerRegistry(Path.Combine(_document.Workspace.Project!.RootDirectory,
            ".blade", "editor-layers.json"));
        if (persisted.IsVisible(EditorLayers.Handles))
            throw new InvalidOperationException("The EditorUI toggle did not save Scene handle visibility.");
        Click(control => ReferenceEquals(control.Element, _handlesLayer));
        Click(control => ReferenceEquals(control.Element, _runtimeLayerControls[0].Visible));
        if (_document.Editor.IsLayerVisible(0))
            throw new InvalidOperationException("The EditorUI toggle did not change runtime layer visibility in Scene.");
        Click(control => ReferenceEquals(control.Element, _runtimeLayerControls[0].Visible));
        Click(control => ReferenceEquals(control.Element, _runtimeLayerControls[0].Name));
        foreach (char character in "Smoke Layer")
            HandleInput(new(EditorWindow.InputKind.Text, 0, 0, default, character, 0, 0));
        HandleInput(new(EditorWindow.InputKind.KeyDown, 0, 0, EditorWindow.Key.Enter, 0, 0, 0));
        if (_document.Workspace.LayerNames[0] != "Smoke Layer" || _edit != null)
            throw new InvalidOperationException("The EditorUI text field did not save the edited layer name.");

        var bounds = _controlHits.First(item => item.Panel == "layers").Bounds;
        HandleInput(new(EditorWindow.InputKind.Wheel, (int)((bounds.X + 4) * _bounds.Scale),
            (int)((bounds.Y + 4) * _bounds.Scale), default, 0, -120, 0));
        if (_controlScroll.GetValueOrDefault("layers") <= 0)
            throw new InvalidOperationException("The Layers panel did not consume the native scroll event.");

        void Click(Func<ControlHit, bool> select)
        {
            var target = _controlHits.Single(select).Bounds;
            int x = (int)((target.X + target.W / 2) * _bounds.Scale);
            int y = (int)((target.Y + target.H / 2) * _bounds.Scale);
            HandleInput(new(EditorWindow.InputKind.PointerDown, x, y, default, 0, 0, 0));
            HandleInput(new(EditorWindow.InputKind.PointerUp, x, y, default, 0, 0, 0));
        }
    }
}

internal sealed partial class ProjectManagerWindow
{
    internal void VerifyProjectList(string manifest)
    {
        if (_scan != null || _projects.Length != 0)
            throw new InvalidOperationException("A saved empty list triggered automatic discovery.");
        AddPaths([manifest, Path.GetDirectoryName(manifest)!]);
        if (_projects.Length != 1 || _selected?.ManifestPath != manifest)
            throw new InvalidOperationException("Adding a manifest and its folder created duplicate entries.");
        Favorite(_selected);
        ShowLibrary(true);
        if (_projects is not [{ Favorite: true }]) throw new InvalidOperationException("Favorites filter failed.");
        _searching = true;
        EditText('!');
        if (_projects.Length != 0) throw new InvalidOperationException("Project search failed.");
        ClearSearch();
        _window.Resize(580, 476);
        if (!Poll()) throw new InvalidOperationException("Project manager closed on resize.");
        BeginCreate();
        EditText('测');
        Draw();
        CancelCreate();
        Remove(_selected!);
        if (!File.Exists(manifest)) throw new InvalidOperationException("Removing an entry removed a project file.");
    }
}
