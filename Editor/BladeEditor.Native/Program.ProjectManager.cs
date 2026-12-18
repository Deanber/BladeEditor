using System.Collections.Concurrent;
using BladeEditor.Host;

namespace BladeEditor;

internal sealed partial class Program
{
    private ProjectManagerWindow? _projectManager;
    private string? _projectTablePath;

    private static string? RunStartupProjectManager(string? backend)
    {
        var posted = new ConcurrentQueue<Action>();
        IReadOnlyList<string> backends = backend == null ? ProjectGraphicsApis.Available : [backend];
        using var native = CreateNativeServices(backends, 60, posted.Enqueue);
        native.EnableWindows();
        native.EventHandlerFailed = error => throw error;
        using var manager = new ProjectManagerWindow(native, 1);
        while (manager.Poll())
        {
            native.DrainWindowEvents();
            while (posted.TryDequeue(out var action)) action();
            manager.Wait();
        }
        return manager.Selection;
    }

    private void ShowProjectManager()
    {
        _projectManager ??= new ProjectManagerWindow(_native, ++_nextWindowBinding, _mainSurface.Window,
            canLaunch: CanChangeDocument, tablePath: _projectTablePath);
        _projectManager.Activate();
    }

    private void PollProjectManager()
    {
        if (_projectManager is not { } manager || manager.Poll()) return;
        string? selection = manager.Selection;
        CloseProjectManager();
        if (selection != null && !string.Equals(selection, _document.Manifest, StringComparison.OrdinalIgnoreCase))
        {
            try { OpenProject(selection); }
            catch (Exception error) { Log(error.Message); }
        }
    }

    private void CloseProjectManager()
    {
        var manager = _projectManager;
        _projectManager = null;
        manager?.Dispose();
    }
}
