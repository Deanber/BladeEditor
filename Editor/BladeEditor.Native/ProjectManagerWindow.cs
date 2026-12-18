using System.Diagnostics;
using System.Text.Json;
using BladeEditor.Host;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class ProjectManagerWindow : IDisposable
{
    private const string Title = "BladeEngine Project Manager";
    private readonly EditorWindow _window;
    private readonly EditorNativeServices _native;
    private readonly ulong _binding;
    private readonly nint _worker;
    private readonly Func<bool>? _canLaunch;
    private readonly WindowsFileDrop _drop;
    private readonly EditorProjectTable _table;
    private readonly List<Hit> _hits = [];
    private EditorWindow.Bounds _bounds;
    private float _pointerX = -1, _pointerY = -1;
    private bool _dirty = true, _closed, _creating, _hasError, _favorites, _byName, _searching, _selectAll;
    private int _offset, _visibleRows;
    private string _newRoot = "", _newName = "", _status = "", _query = "";
    private EditorProjectEntry[] _projects = [];
    private EditorProjectEntry? _selected;
    private CancellationTokenSource? _scanCancellation;
    private Task<(string Root, IReadOnlyList<EditorProjectEntry> Found)>? _scan;
    private enum Menu { None, Add, Sort, Project }
    private Menu _menu;
    private float _menuRight, _menuY;
    private sealed record Hit(float X, float Y, float Width, float Height, Action Click, Action? DoubleClick = null)
    {
        internal bool Contains(float x, float y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
    }

    internal string? Selection { get; private set; }

    internal ProjectManagerWindow(EditorNativeServices native, ulong binding, EditorWindow? owner = null,
        Func<bool>? canLaunch = null, string? tablePath = null)
    {
        _native = native;
        _binding = binding;
        _canLaunch = canLaunch;
        _table = new(tablePath ?? EditorProjectCatalog.SettingsPath());
        _window = owner?.WindowPlacement is { } position
            ? new EditorWindow(owner, Title, CenterIn(position))
            : new EditorWindow(false, 1190, 744, Title);
        try
        {
            WindowsUi.SetDarkTitleBar(_window.Handle, true);
            _drop = new WindowsFileDrop(_window.Handle);
            _worker = _native.CreateWindow(_binding, _window.Handle, native.GraphicsApi == "dx12");
        }
        catch { _drop?.Dispose(); _window.Dispose(); throw; }
        _window.SetInteractiveResize(bounds =>
        {
            if (_closed || bounds == _bounds) return;
            _bounds = bounds;
            _menu = Menu.None;
            Draw();
        });
        TryProjectAction(() =>
        {
            _table.Load();
            Filter();
            if (_table.NeedsScan(_table.Root)) Scan(_table.Root);
        });
    }

    private static EditorWindow.Placement CenterIn(EditorWindow.Placement parent)
    {
        int width = Math.Clamp(parent.Width - 40, 540, 1190);
        int height = Math.Clamp(parent.Height - 40, 420, 744);
        return new(parent.X + (parent.Width - width) / 2, parent.Y + (parent.Height - height) / 2, width, height);
    }

    internal void Activate() => _window.Activate();
    internal void Wait() => _window.Wait();

    internal bool Poll()
    {
        if (!_window.Update(out var bounds, out bool expose)) return false;
        if (bounds != _bounds) _menu = Menu.None;
        _dirty |= expose || bounds != _bounds || _window.FontPoints != EditorFontSize.Points;
        _bounds = bounds;
        if (_scan is { IsCompleted: true } scan)
        {
            _scan = null;
            _scanCancellation?.Dispose();
            _scanCancellation = null;
            TryProjectAction(() =>
            {
                var result = scan.GetAwaiter().GetResult();
                _table.FinishScan(result.Root, result.Found);
                _projectIcons.Clear();
                _menu = Menu.None;
                Filter();
            });
        }
        while (_drop.TryRead(out var drop))
            if (!_creating && drop.Paths.Length > 0) TryProjectAction(() => AddPaths(drop.Paths));
        if (_dirty && bounds.Width != 0 && bounds.Height != 0) Draw();
        while (!_closed && _window.Read(out var input)) HandleInput(input);
        if (_dirty && !_closed && bounds.Width != 0 && bounds.Height != 0) Draw();
        return !_closed;
    }

    private void HandleInput(EditorWindow.Input input)
    {
        float x = input.X / _bounds.Scale, y = input.Y / _bounds.Scale;
        switch (input.Kind)
        {
            case EditorWindow.InputKind.PointerMove:
                (_pointerX, _pointerY) = (x, y);
                _dirty = true;
                break;
            case EditorWindow.InputKind.PointerLeave:
                (_pointerX, _pointerY) = (-1, -1);
                _dirty = true;
                break;
            case EditorWindow.InputKind.FocusLost:
                _menu = Menu.None;
                _dirty = true;
                break;
            case EditorWindow.InputKind.PointerUp when input.Button == 0:
            case EditorWindow.InputKind.PointerDoubleClick when input.Button == 0:
                var hit = _hits.LastOrDefault(item => item.Contains(x, y));
                _searching = _selectAll = false;
                _menu = Menu.None;
                _dirty = true;
                if (input.Kind == EditorWindow.InputKind.PointerUp) hit?.Click();
                else hit?.DoubleClick?.Invoke();
                break;
            case EditorWindow.InputKind.Wheel when !_creating && _menu == Menu.None && y >= _listTop && y < _listBottom &&
                x >= _listLeft && x < _listRight:
                _offset -= Math.Sign(input.Wheel) * 3;
                _dirty = true;
                break;
            case EditorWindow.InputKind.KeyDown when input.Key == EditorWindow.Key.Escape:
                if (_menu != Menu.None) _menu = Menu.None;
                else if (_creating) CancelCreate();
                else if (_searching || _query.Length > 0) ClearSearch();
                else _closed = true;
                _dirty = true;
                break;
            case EditorWindow.InputKind.KeyDown when _menu == Menu.None:
                if (input.Key == EditorWindow.Key.Enter)
                {
                    if (_creating) CreateProject();
                    else OpenSelected();
                }
                else if (!_creating && input.Key is EditorWindow.Key.Up or EditorWindow.Key.Down && _projects.Length > 0)
                {
                    int i = Array.IndexOf(_projects, _selected) + (input.Key == EditorWindow.Key.Up ? -1 : 1);
                    Select(_projects[Math.Clamp(i, 0, _projects.Length - 1)]);
                }
                break;
            case EditorWindow.InputKind.Text when _menu == Menu.None:
                if (!_creating && input.Character == 6) { _searching = _selectAll = _dirty = true; }
                else if (_creating || _searching) EditText(input.Character);
                break;
        }
    }

    private void EditText(uint character)
    {
        ref string value = ref (_creating ? ref _newName : ref _query);
        _dirty = true;
        if (character == 1) { _selectAll = true; return; }
        if (character == 8)
        {
            if (_selectAll) value = "";
            else if (value.Length > 0) value = value[..System.Globalization.StringInfo.ParseCombiningCharacters(value)[^1]];
        }
        else if (character == 22 || character is >= 32 and <= char.MaxValue)
        {
            string text = character == 22 ? GUIUtility.systemCopyBuffer.ReplaceLineEndings(" ") : ((char)character).ToString();
            if (_selectAll) value = "";
            value += text[..Math.Min(text.Length, 128 - value.Length)];
        }
        else return;
        _selectAll = false;
        if (!_creating) Filter();
        else SetStatus("");
    }

    private void Filter(string? select = null)
    {
        var entries = _table.Projects.Where(p => (!_favorites || p.Favorite) &&
            (p.Name.Contains(_query, StringComparison.OrdinalIgnoreCase) ||
             p.ManifestPath.Contains(_query, StringComparison.OrdinalIgnoreCase)));
        _projects = entries.OrderByDescending(p => _byName ? null : p.LastOpenedUtc)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ManifestPath, StringComparer.OrdinalIgnoreCase).ToArray();
        _offset = 0;
        Select(_projects.FirstOrDefault(p => string.Equals(p.ManifestPath, select, StringComparison.OrdinalIgnoreCase))
            ?? _projects.FirstOrDefault());
    }

    private void Select(EditorProjectEntry? entry)
    {
        _selected = entry;
        int index = Array.IndexOf(_projects, entry);
        if (index >= 0) _offset = Math.Clamp(_offset, Math.Max(0, index - Math.Max(1, _visibleRows) + 1), index);
        SetStatus("");
    }

    private void ClearSearch()
    {
        _query = "";
        _searching = _selectAll = false;
        Filter();
    }

    private void ShowLibrary(bool favorites)
    {
        _creating = false;
        _favorites = favorites;
        ClearSearch();
    }

    private void ShowMenu(Menu menu, float right, float y)
    {
        (_menu, _menuRight, _menuY) = (menu, right, y);
        _dirty = true;
    }

    private void Scan(string root)
    {
        CancelScan();
        _scanCancellation = new();
        var token = _scanCancellation.Token;
        _scan = Task.Run(() => (root, EditorProjectCatalog.Scan(root, token)), token);
        SetStatus("");
    }

    private void ChangeRoot() => TryProjectAction(() =>
    {
        if (WindowsUi.PickFolder(_window.Handle, "Choose a project folder to scan once", _table.Root) is not { } path) return;
        if (_table.NeedsScan(path)) Scan(path);
        else { CancelScan(); SetStatus(""); }
    });

    private void AddFolder() => TryProjectAction(() =>
    {
        if (WindowsUi.PickFolder(_window.Handle, "Add an existing Blade project folder", _table.Root) is { } path)
            AddPaths([path]);
    });

    private void AddFile() => TryProjectAction(() =>
    {
        if (WindowsDialogs.OpenProject(_window.Handle, _table.Root) is { } path) AddPaths([path]);
    });

    private void AddPaths(IEnumerable<string> paths)
    {
        var added = new List<EditorProjectEntry>();
        foreach (string path in paths)
        {
            if (Directory.Exists(path)) added.AddRange(EditorProjectCatalog.ReadProjects(path));
            else if (EditorProjectCatalog.IsManifestPath(path)) added.Add(EditorProjectCatalog.ReadProject(path));
        }
        if (added.Count == 0) throw new InvalidDataException("Choose a .bladeproject file or its containing folder.");
        _table.Add(added);
        foreach (var entry in added) _projectIcons.Remove(entry.ManifestPath);
        _menu = Menu.None;
        _favorites = _searching = false;
        _query = "";
        Filter(added[0].ManifestPath);
    }

    private void Favorite(EditorProjectEntry entry) => TryProjectAction(() =>
    {
        _table.SetFavorite(entry.ManifestPath, !entry.Favorite);
        Filter(entry.ManifestPath);
    });

    private void Remove(EditorProjectEntry entry) => TryProjectAction(() =>
    {
        _table.Remove(entry.ManifestPath);
        _projectIcons.Remove(entry.ManifestPath);
        Filter();
        SetStatus("Removed from list. Files kept on disk.");
    });

    private void OpenSelected()
    {
        if (_selected is { } entry) OpenManifest(entry.ManifestPath);
    }

    private void OpenManifest(string path) => TryProjectAction(() =>
    {
        var entry = EditorProjectCatalog.ReadProject(path);
        if (_canLaunch?.Invoke() == false) return;
        _table.Opened(entry);
        Selection = entry.ManifestPath;
        _closed = true;
    });

    private void BeginCreate()
    {
        _creating = true;
        _newName = "";
        _newRoot = _table.Root;
        SetStatus("");
    }

    private void CancelCreate()
    {
        _creating = false;
        _selectAll = false;
        SetStatus("");
    }

    private void ChooseNewRoot() => TryProjectAction(() =>
    {
        if (WindowsUi.PickFolder(_window.Handle, "Choose where to create the Blade project", _newRoot) is { } path)
            _newRoot = path;
        _dirty = true;
    });

    private void CreateProject() => TryProjectAction(() =>
    {
        if (string.IsNullOrWhiteSpace(_newName) || _canLaunch?.Invoke() == false) return;
        var project = EditorProjectCatalog.CreateFolder(_newRoot, _newName);
        var entry = EditorProjectCatalog.ReadProject(project.ManifestPath!);
        _table.Opened(entry, created: true);
        Selection = entry.ManifestPath;
        _closed = true;
    });

    private void RevealProject() => TryProjectAction(() =>
    {
        if (_selected is not { } entry) return;
        if (!Directory.Exists(entry.DirectoryPath)) throw new DirectoryNotFoundException(entry.DirectoryPath);
        Process.Start(new ProcessStartInfo(entry.DirectoryPath) { UseShellExecute = true })?.Dispose();
    });

    private void SetStatus(string value, bool error = false)
    {
        _status = value;
        _hasError = error;
        _dirty = true;
    }

    private void TryProjectAction(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsProjectError(error)) { SetStatus(error.Message, error: true); }
    }

    private static bool IsProjectError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException
            or System.ComponentModel.Win32Exception;

    private void CancelScan()
    {
        _scanCancellation?.Cancel();
        _scanCancellation?.Dispose();
        _scanCancellation = null;
        _scan = null;
    }

    public void Dispose()
    {
        CancelScan();
        _drop.Dispose();
        try { _native.CloseWindow(_binding, _worker); }
        finally { _window.Dispose(); }
    }
}
