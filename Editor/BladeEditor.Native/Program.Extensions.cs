using System.Reflection;
using BladeEditor.Extensibility;

namespace BladeEditor;

internal sealed partial class Program
{
    private readonly EditorMenuRegistry _editorMenus = new();
    private readonly Dictionary<string, ExtensionPanel> _extensionPanels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (EditorUI.Element Root, ProjectExtensionHost Host)> _editorUIPanels = new(StringComparer.Ordinal);

    private sealed record ExtensionPanel(Action<IInspectorFields> Draw, ProjectExtensionHost Host);

    private IDisposable RegisterProjectEditorExtensions(IReadOnlyList<Assembly> assemblies)
    {
        var host = new ProjectExtensionHost(this);
        try
        {
            using var context = EditorContext.Use(host);
            foreach (var assembly in assemblies)
            {
                host.MenuScope.RegisterAttributed(assembly, host);
                host.Layers.RegisterAttributed(assembly);
                host.Settings.RegisterAttributed(assembly);
                foreach (var type in assembly.GetTypes().Where(type => type is { IsAbstract: false, IsClass: true } &&
                    typeof(IEditorModule).IsAssignableFrom(type)).OrderBy(type => type.FullName, StringComparer.Ordinal))
                {
                    var module = (IEditorModule)Activator.CreateInstance(type)!;
                    host.Track(module);
                    module.Initialize(host);
                }
            }
            return host;
        }
        catch { host.Dispose(); throw; }
    }

    private void DrawExtensionPanel(string panel, float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        if (panel == "extensions")
        {
            var entries = _editorMenus.Entries;
            if (entries.Count == 0) fields.Message("No project commands are registered.");
            foreach (var entry in entries)
            {
                if (entry.CanExecute) fields.Button(entry.Path, entry.Path, () => entry.TryExecute());
                else fields.ReadOnlyText(entry.Path, "Unavailable");
            }
        }
        else if (_extensionPanels.TryGetValue(panel, out var extension))
        {
            using var context = EditorContext.Use(extension.Host);
            try
            {
                extension.Draw(fields);
                DrawFieldRows(fields, x, y, width, offset);
            }
            catch (Exception error) { Text(x, y, width, 26, error.Message, Secondary); }
            return;
        }
        DrawFieldRows(fields, x, y, width, offset);
    }

    private sealed class ProjectExtensionHost : IEditorHost, IDisposable
    {
        private readonly Program _owner;
        private readonly List<IDisposable> _leases = [];
        private bool _disposed;
        public string ProjectDirectory { get; }
        public string ProjectManifestPath { get; }
        public IEditorNativeServices Native => _owner._native;
        public IEditorMenuRegistry Menus => MenuScope;
        public IEditorLayerService Layers { get; }
        public IEditorSettingsService Settings { get; }
        public IEditorWebOverlay CreateWebOverlay(EditorWebOverlayInsets insets = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var overlay = _owner._webOverlays.Create(insets);
            Track(overlay);
            return overlay;
        }
        internal EditorMenuScope MenuScope { get; }

        internal ProjectExtensionHost(Program owner)
        {
            _owner = owner;
            ProjectManifestPath = owner._document.Manifest ?? throw new InvalidOperationException("A project is required.");
            ProjectDirectory = Path.GetDirectoryName(ProjectManifestPath)!;
            MenuScope = owner._editorMenus.CreateScope();
            MenuScope.SetHost(this);
            Track(MenuScope);
            Layers = owner._editorLayers.CreateScope();
            Track(Layers);
            Settings = new EditorSettingsScope(owner._editorSettings, this);
            Track(Settings);
        }

        public IDisposable RegisterPanel(string id, string title, Action<IInspectorFields> draw)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrWhiteSpace(title);
            ArgumentNullException.ThrowIfNull(draw);
            if (_owner._dockPanels.ContainsKey(id)) throw new ArgumentException($"Panel '{id}' is already registered.");
            var menu = _owner.RegisterPanelMenu(MenuScope, id, "Window", title);
            _owner._dockPanels.Add(id, title);
            _owner._extensionPanels.Add(id, new(draw, this));
            _owner._dirty = true;
            return Track(new Registration(() =>
            {
                menu.Dispose();
                ClosePanel(id);
                _owner._extensionPanels.Remove(id);
                _owner._dockPanels.Remove(id);
                _owner._dirty = true;
            }));
        }

        public IDisposable RegisterEditorPanel(string id, string title, EditorUI.Element root)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrWhiteSpace(title);
            ArgumentNullException.ThrowIfNull(root);
            if (root.Parent != null || root.Mounted)
                throw new ArgumentException("The control is already mounted.", nameof(root));
            if (_owner._dockPanels.ContainsKey(id)) throw new ArgumentException($"Panel '{id}' is already registered.");
            var menu = _owner.RegisterPanelMenu(MenuScope, id, "Window", title);
            _owner._dockPanels.Add(id, title);
            _owner._editorUIPanels.Add(id, (root, this));
            root.Mounted = true;
            void Invalidate() => _owner._dirty = true;
            root.Invalidated += Invalidate;
            Invalidate();
            return Track(new Registration(() =>
            {
                menu.Dispose();
                root.Invalidated -= Invalidate;
                root.Mounted = false;
                ClosePanel(id);
                _owner._editorUIPanels.Remove(id);
                _owner._dockPanels.Remove(id);
                _owner._controlScroll.Remove(id);
                if (_owner._controlFocus?.Panel == id) _owner._controlFocus = null;
                if (_owner._controlPressed?.Panel == id) _owner._controlPressed = null;
                _owner._controlHits.RemoveAll(hit => hit.Panel == id);
                Invalidate();
            }));
        }

        public IDisposable RegisterSettings(string path, Action<IInspectorFields> draw)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(draw);
            path = SettingsProvider.NormalizePath(path);
            var scope = path.StartsWith("Preferences/", StringComparison.Ordinal) || path.StartsWith("User/", StringComparison.Ordinal)
                ? SettingsScope.User : SettingsScope.Project;
            var page = Settings.Register(new SettingsProvider(path, scope) { drawHandler = draw });
            try
            {
                // Settings nodes can be both a page and a group. Menu commands cannot.
                string command = "Edit/Settings/" + path;
                if (MenuScope.Entries.Any(item => item.Path == command ||
                    command.StartsWith(item.Path + "/", StringComparison.Ordinal) ||
                    item.Path.StartsWith(command + "/", StringComparison.Ordinal)))
                    return page;
                var shortcut = MenuScope.Register(command, () => _owner.ShowSettings(scope, path), 840,
                    isChecked: () => _owner.IsSettingsPageVisible(path, scope));
                return Track(new Registration(() => { shortcut.Dispose(); page.Dispose(); }));
            }
            catch { page.Dispose(); throw; }
        }

        public IDisposable RegisterImporter(IAssetImporter importer) =>
            Track(_owner._document.Workspace.AssetImporters!.RegisterImporter(importer));

        public IDisposable RegisterImporterInspector(IAssetImporterInspector inspector)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(inspector);
            var registration = _owner._document.Workspace.AssetImporters!.RegisterInspector(new ScopedImporterInspector(this, inspector));
            _owner._importerView = null;
            _owner._dirty = true;
            return Track(new Registration(() =>
            {
                registration.Dispose();
                _owner._importerView = null;
                _owner._dirty = true;
            }));
        }

        private sealed class ScopedImporterInspector(ProjectExtensionHost host, IAssetImporterInspector inspector) : IAssetImporterInspector
        {
            public string ImporterId => inspector.ImporterId;
            public void Draw(AssetInspectorContext context)
            {
                using var lease = EditorContext.Use(host);
                inspector.Draw(context);
            }
        }

        public IDisposable RegisterComponentInspector<T>(string title, Action<T, IInspectorFields> draw) where T : BladeEngine.Component
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _owner._editorMenus.VerifyThread();
            ArgumentException.ThrowIfNullOrWhiteSpace(title);
            ArgumentNullException.ThrowIfNull(draw);
            if (!_owner._componentInspectors.TryAdd(typeof(T), new(title, (component, fields) => draw((T)component, fields), this)))
                throw new InvalidOperationException($"An Inspector is already registered for '{typeof(T).FullName}'.");
            _owner.InvalidateObjectInspector();
            return Track(new Registration(() =>
            {
                _owner._editorMenus.VerifyThread();
                _owner._componentInspectors.Remove(typeof(T));
                _owner.InvalidateObjectInspector();
            }));
        }

        public bool ShowPanel(string id)
        {
            if (!_owner._dockPanels.ContainsKey(id)) return false;
            _owner.OpenDockPanel(id);
            return true;
        }

        public bool ClosePanel(string id)
        {
            if (_owner.FindDockPanel(id) is not { } place) return false;
            _owner.RemoveDockPanel(place.Tree, place.Group, id);
            _owner.SaveDockLayout();
            return true;
        }

        public void AddMenuItem(string path, Action command) => MenuScope.Register(path, command);
        public void Log(string message) => _owner.Log(message);

        internal IDisposable Track(IDisposable lease)
        {
            _leases.Add(lease);
            return lease;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            using var context = EditorContext.Use(this);
            List<Exception> failures = [];
            for (int index = _leases.Count - 1; index >= 0; index--)
                try { _leases[index].Dispose(); }
                catch (Exception error) { failures.Add(error); }
            _leases.Clear();
            if (failures.Count != 0) throw new AggregateException(failures);
        }

        private sealed class Registration(Action dispose) : IDisposable
        {
            private Action? _dispose = dispose;
            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}
