using BladeEditor.Extensibility;

namespace BladeEditor
{
    /// <summary>The project extension host active on the Editor UI thread.</summary>
    public static class EditorContext
    {
        [ThreadStatic] private static IEditorHost? _current;
        public static IEditorHost? CurrentHost => _current;

        public static IDisposable Use(IEditorHost host)
        {
            ArgumentNullException.ThrowIfNull(host);
            var lease = new RestoreHost(_current);
            _current = host;
            return lease;
        }

        private sealed class RestoreHost(IEditorHost? previous) : IDisposable
        {
            private readonly int _thread = Environment.CurrentManagedThreadId;
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                if (Environment.CurrentManagedThreadId != _thread)
                    throw new InvalidOperationException("Dispose the Editor context on its UI thread.");
                _current = previous;
                _disposed = true;
            }
        }
    }
}

namespace BladeEditor.Extensibility
{
    /// <summary>A project companion with registrations active for its current compile.</summary>
    public interface IEditorModule : IDisposable
    {
        void Initialize(IEditorHost host);
    }

    /// <summary>Project Editor extension services available on the host UI thread.</summary>
    public interface IEditorHost
    {
        string ProjectDirectory { get; }
        string ProjectManifestPath { get; }
        IEditorNativeServices Native { get; }
        IEditorMenuRegistry Menus { get; }
        /// <summary>Scoped page registrations, search metadata and navigation for this extension load.</summary>
        IEditorSettingsService? Settings => null;
        IEditorLayerService? Layers => null;
        /// <summary>Creates a module-owned native Chromium overlay on the Editor UI thread.</summary>
        IEditorWebOverlay CreateWebOverlay(EditorWebOverlayInsets insets = default) => throw new NotSupportedException();
        IDisposable RegisterPanel(string id, string title, Action<IInspectorFields> draw);
        /// <summary>Registers a retained native EditorUI tree for this project extension load.</summary>
        IDisposable RegisterEditorPanel(string id, string title, EditorUI.Element root);
        /// <summary>Adds a Project Settings page or, for Preferences/ and User/ paths, a user preference.</summary>
        IDisposable RegisterSettings(string path, Action<IInspectorFields> draw);
        IDisposable RegisterImporter(IAssetImporter importer);
        IDisposable RegisterImporterInspector(IAssetImporterInspector inspector);
        /// <summary>Overrides the Inspector for this component type until the registration is disposed.</summary>
        IDisposable RegisterComponentInspector<T>(string title, Action<T, IInspectorFields> draw) where T : BladeEngine.Component;
        bool ShowPanel(string id);
        bool ClosePanel(string id);
        void AddMenuItem(string path, Action command);
        void Log(string message);
    }
}
