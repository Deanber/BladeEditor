using BladeEditor.Projects;
using BladeEngine;
using BladeEngine.App;

namespace BladeEditor;

internal sealed partial class Program
{
    private CancellationTokenSource? _pagePreviews;
    private PagePlaySession? _pagePlay;

    private sealed class PagePlaySession(AppPage page, Task<AppPageWindowOptions> options) : IRuntimeLaunchSession
    {
        private AppPageWindow? _window;
        internal DesktopWindow Window => _window?.Window ?? default;

        public async Task StartAsync(CancellationToken cancellationToken) =>
            _window = await AppPageWindow.OpenAsync(page, await options.WaitAsync(cancellationToken), cancellationToken);

        public Task SendAsync(RuntimeFrameCommand command, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            var window = _window!;
            await foreach (string action in window.Actions.ReadAllAsync(cancellationToken))
                if (action == "close") window.Dispose();
            await window.Completion;
        }

        public ValueTask DisposeAsync() => _window?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private async Task<AppPageWindowOptions> PageOptionsAsync(AppPage page)
    {
        var options = new AppPageWindowOptions { GraphicsApi = _native.GraphicsApi };
        if (!page.HasScripts) return options;
        var workspace = _document.Workspace;
        var project = workspace.Project ?? throw new InvalidOperationException("A scripted Page needs an open project.");
        if (workspace.NeedsScriptCompilation) CompileScripts();
        if (_compileTask != null) await _compileTask;
        if (workspace.Project != project || workspace.NeedsScriptCompilation || workspace.ScriptAssemblyPath is not { } path)
            throw new InvalidOperationException(workspace.ReloadPending ? "Unlock assembly reload before running this Page." :
                "Compile the project's C# scripts before running this Page. Check the Console for errors.");
        return options.WithScripts(path, project.CreateAssetFiles());
    }

    private async void PreviewPage(ProjectAsset asset)
    {
        var catalog = _document.Workspace.Project?.Assets;
        if (catalog?.Find(asset.Id)?.Kind != AssetKind.Page) return;
        var previews = _pagePreviews ??= new();
        try
        {
            var token = previews.Token;
            var page = catalog.LoadPage(asset.Id);
            await using var preview = await AppPageWindow.OpenAsync(page, await PageOptionsAsync(page), token);
            await foreach (string action in preview.Actions.ReadAllAsync())
                if (action == "close") preview.Dispose();
        }
        catch (OperationCanceledException) when (previews.IsCancellationRequested) { }
        catch (Exception error) { Log(error.Message); }
    }

    private void ClosePagePreviews()
    {
        var previews = _pagePreviews;
        _pagePreviews = null;
        previews?.Cancel();
        previews?.Dispose();
    }

    private void DrawPageAsset(ProjectAsset asset, AssetCatalog catalog, float x, float y, float width)
    {
        var fields = new InspectorFields(this);
        if (_document.Workspace.Project is { } project)
        {
            if (project.StartupPage == asset.Id) fields.Message("Startup Page");
            else if (_play.State == EditorPlayState.Stopped)
                fields.Button("Startup", "Set as Startup Page", () =>
                {
                    if (_play.State != EditorPlayState.Stopped || project != _document.Workspace.Project) return;
                    project.SetStartupPage(asset.Id);
                    _dirty = true;
                });
        }
        fields.Button("Page", "Run Page", () => PreviewPage(asset));
        try
        {
            var page = catalog.LoadPage(asset.Id);
            string?[] scripts = [null, .. _document.Workspace.PageScriptNames];
            fields.Choice("Page script", scripts, () => page.Script, script => Save(current => current with { Script = script }));
            fields.Text("Window title", () => page.Title, text => Save(current => current with { Title = text }), "Title");
            fields.Number("Width", () => page.Width, value => Save(current => current with { Width = checked((int)value) }));
            fields.Number("Height", () => page.Height, value => Save(current => current with { Height = checked((int)value) }));
            for (int index = 0; index < page.Elements.Length; index++)
            {
                int position = index;
                var element = page.Elements[position];
                fields.Header(element.Kind.ToString());
                fields.Choice("Script", scripts, () => element.Script,
                    script => EditElement(position, value => value with { Script = script }));
                fields.Text("Text", () => element.Text, text => EditElement(position, value => value with { Text = text }), "Label");
                if (element.Kind == AppPageElementKind.Button)
                    fields.Text("Action", () => element.Action ?? "",
                        text => EditElement(position, value => value with { Action = text }), "Action ID");
                var transform = element.Transform ?? AppTransform2D.Identity;
                fields.Number("Position X", () => transform.X, ChangeTransform((t, value) => t with { X = value }));
                fields.Number("Position Y", () => transform.Y, ChangeTransform((t, value) => t with { Y = value }));
                fields.Number("Rotation", () => transform.RotationDegrees, ChangeTransform((t, value) => t with { RotationDegrees = value }));
                fields.Number("Scale X", () => transform.ScaleX, ChangeTransform((t, value) => t with { ScaleX = value }));
                fields.Number("Scale Y", () => transform.ScaleY, ChangeTransform((t, value) => t with { ScaleY = value }));
                fields.Number("Origin X", () => transform.OriginX, ChangeTransform((t, value) => t with { OriginX = value }));
                fields.Number("Origin Y", () => transform.OriginY, ChangeTransform((t, value) => t with { OriginY = value }));
                fields.Button("Remove", "Remove Element", () => Save(current => current with
                {
                    Elements = current.Elements.Where((_, item) => item != position).ToArray()
                }));

                Func<double, bool> ChangeTransform(Func<AppTransform2D, float, AppTransform2D> change) =>
                    number => EditElement(position, value => value with
                    {
                        Transform = change(value.Transform ?? AppTransform2D.Identity, (float)number)
                    });
            }
            if (page.Elements.Length < 64)
            {
                fields.Button("Label", "Add Label", () => Add(new(AppPageElementKind.Label, "Label")));
                fields.Button("Button", "Add Button", () => Add(new(AppPageElementKind.Button, "Button", "button")));
            }
        }
        catch (Exception error) when (ProjectFiles.IsOperationError(error) || error is System.Text.Json.JsonException)
        {
            fields.Message(error.Message);
        }
        DrawFieldRows(fields, x, y, width, 0);

        bool Save(Func<AppPage, AppPage> update)
        {
            if (!CanEditProjectAssets || !ReferenceEquals(catalog, _document.Workspace.Project?.Assets)) return false;
            try
            {
                catalog.SavePage(asset.Id, update(catalog.LoadPage(asset.Id)));
                _dirty = true;
                return true;
            }
            catch (Exception error) { Log(error.Message); return false; }
        }

        void Add(AppPageElement element) =>
            Save(current => current with { Elements = [.. current.Elements, element] });

        bool EditElement(int position, Func<AppPageElement, AppPageElement> edit) => Save(current =>
        {
            current.Elements[position] = edit(current.Elements[position]);
            return current;
        });
    }
}
