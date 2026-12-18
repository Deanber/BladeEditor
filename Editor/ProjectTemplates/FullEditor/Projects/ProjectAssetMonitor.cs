using System.IO;

namespace BladeEditor.Projects;

internal sealed class ProjectAssetMonitor : IDisposable
{
    private readonly Action<Action> _post;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _timer;
    private readonly Action _refresh;
    private readonly Action<string> _log;
    private bool _disposed;

    internal ProjectAssetMonitor(string assetsDirectory, Action<Action> post, Action refresh, Action<string> log)
    {
        _post = post;
        _refresh = refresh;
        _log = log;
        _timer = new Timer(_ => _post(Refresh));
        _watcher = new FileSystemWatcher(assetsDirectory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        _watcher.Created += OnChange;
        _watcher.Changed += OnChange;
        _watcher.Deleted += OnChange;
        _watcher.Renamed += OnRename;
        _watcher.Error += (_, _) => QueueRefresh();
        try { _watcher.EnableRaisingEvents = true; }
        catch { _watcher.Dispose(); _timer.Dispose(); throw; }
    }

    private void OnChange(object sender, FileSystemEventArgs args)
    {
        if (IsAssetChange(args.Name)) QueueRefresh();
    }

    private void OnRename(object sender, RenamedEventArgs args)
    {
        if (IsAssetChange(args.OldName) || IsAssetChange(args.Name)) QueueRefresh();
    }

    private static bool IsAssetChange(string? path)
    {
        if (string.IsNullOrEmpty(path) || ProjectFiles.IsMetadata(path) || ProjectFiles.IsTemporary(path))
            return false;
        foreach (string part in path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            // StreamingAssets is a raw file tree; names such as obj are data there.
            if (part.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase)) return true;
            if (ProjectAssetRules.IsGeneratedDirectory(part)) return false;
        }
        return true;
    }

    private void QueueRefresh() => _post(() =>
    {
        if (_disposed) return;
        _timer.Change(220, Timeout.Infinite);
    });

    private void Refresh()
    {
        if (_disposed) return;
        try { _refresh(); }
        catch (Exception error) when (ProjectFiles.IsOperationError(error)) { _log(error.ToString()); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        _watcher.Dispose();
    }
}
