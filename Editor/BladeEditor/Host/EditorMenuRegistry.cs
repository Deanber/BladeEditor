using System.Reflection;
using BladeEditor.Extensibility;

namespace BladeEditor;

/// <summary>Editor commands are registered as data; the host decides how to display them.</summary>
public interface IEditorMenuRegistry
{
    event EventHandler? Changed;
    /// <summary>A stable view of all commands in the shared root, including when read through a scope.</summary>
    IReadOnlyList<EditorMenuEntry> Entries { get; }
    IDisposable Register(string path, Action command, int priority = 0,
        Func<bool>? canExecute = null, Func<bool>? isChecked = null);
    IDisposable RegisterAttributed(Assembly assembly, IEditorHost? host = null);
    EditorMenuScope CreateScope();
}

/// <summary>A command snapshot. Removed entries cannot execute or retain module callbacks.</summary>
public sealed class EditorMenuEntry
{
    private readonly Action _verifyAccess;
    private Action? _command;
    private Func<bool>? _canExecute;
    private Func<bool>? _isChecked;

    public string Path { get; }
    public int Priority { get; }
    public long Order { get; }
    public bool IsCheckable { get; }
    public bool CanExecute { get { _verifyAccess(); return _command != null && (_canExecute?.Invoke() ?? true); } }
    public bool IsChecked { get { _verifyAccess(); return _command != null && (_isChecked?.Invoke() ?? false); } }

    internal EditorMenuEntry(string path, Action command, int priority, long order,
        Func<bool>? canExecute, Func<bool>? isChecked, Action verifyAccess)
    {
        Path = path; Priority = priority; Order = order;
        _command = command; _canExecute = canExecute; _isChecked = isChecked;
        IsCheckable = isChecked != null; _verifyAccess = verifyAccess;
    }

    public bool TryExecute()
    {
        _verifyAccess();
        if (_command == null || !(_canExecute?.Invoke() ?? true) || _command is not { } command) return false;
        command();
        return true;
    }

    internal void Deactivate() { _command = null; _canExecute = null; _isChecked = null; }
}

/// <summary>Declares a static Editor command, or its matching boolean validation method.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public class EditorMenuItemAttribute(string path) : Attribute
{
    public string Path { get; } = path;
    public int Priority { get; set; }
    public bool Validate { get; set; }

    public EditorMenuItemAttribute(string path, bool validate, int priority = 0) : this(path)
    {
        Validate = validate; Priority = priority;
    }
}

/// <summary>Unity-style spelling for attributed Editor menu commands.</summary>
public sealed class MenuItemAttribute : EditorMenuItemAttribute
{
    public MenuItemAttribute(string path) : base(path) { }
    public MenuItemAttribute(string path, bool validate, int priority = 0) : base(path, validate, priority) { }
}

/// <summary>UI-thread registry shared by host and project-owned command scopes.</summary>
public sealed class EditorMenuRegistry : IEditorMenuRegistry, IDisposable
{
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly Dictionary<string, EditorMenuEntry> _entries = new(StringComparer.Ordinal);
    private long _nextOrder;
    private int _batchDepth;
    private bool _changed, _disposed;

    public event EventHandler? Changed;
    public IReadOnlyList<EditorMenuEntry> Entries
    {
        get
        {
            VerifyActive();
            return Array.AsReadOnly(_entries.Values.OrderBy(entry => entry.Priority).ThenBy(entry => entry.Order).ToArray());
        }
    }

    public IDisposable Register(string path, Action command, int priority = 0,
        Func<bool>? canExecute = null, Func<bool>? isChecked = null)
    {
        VerifyActive();
        ArgumentNullException.ThrowIfNull(command);
        string normalized = NormalizePath(path);
        ValidateAvailable([normalized]);
        return Add(new(normalized, command, priority, canExecute, isChecked));
    }

    public EditorMenuScope CreateScope() { VerifyActive(); return new(this); }

    public IDisposable RegisterAttributed(Assembly assembly, IEditorHost? host = null)
    {
        VerifyActive();
        ArgumentNullException.ThrowIfNull(assembly);
        var commands = new Dictionary<string, (MethodInfo Method, EditorMenuItemAttribute Attribute)>(StringComparer.Ordinal);
        var validators = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                         BindingFlags.Instance | BindingFlags.DeclaredOnly).OrderBy(method => method.MetadataToken))
                foreach (var attribute in method.GetCustomAttributes<EditorMenuItemAttribute>(false))
                {
                    string path = NormalizePath(attribute.Path);
                    ValidateMethod(method, attribute.Validate, host);
                    if (attribute.Validate)
                    {
                        if (!validators.TryAdd(path, method)) throw new InvalidOperationException($"Duplicate menu validation: {path}");
                    }
                    else if (!commands.TryAdd(path, (method, attribute)))
                        throw new InvalidOperationException($"Duplicate attributed menu command: {path}");
                }
        foreach (string path in validators.Keys)
            if (!commands.ContainsKey(path)) throw new InvalidOperationException($"Menu validation has no command: {path}");

        // Discover, validate and bind every callback before changing the registry.
        ValidateAvailable(commands.Keys);
        var pending = commands.Select(pair => new Pending(pair.Key, BindAction(pair.Value.Method, host),
            pair.Value.Attribute.Priority, validators.TryGetValue(pair.Key, out var method) ? BindValidation(method, host) : null, null)).ToArray();
        if (_nextOrder > long.MaxValue - pending.Length) throw new InvalidOperationException("Menu registration order exhausted.");
        var leases = new List<IDisposable>(pending.Length);
        try { using (Batch()) foreach (var command in pending) leases.Add(Add(command)); }
        catch (Exception failure)
        {
            try { using (Batch()) for (int i = leases.Count - 1; i >= 0; i--) leases[i].Dispose(); }
            catch (Exception rollback) { throw new AggregateException(failure, rollback); }
            throw;
        }
        return new LeaseGroup(this, leases);
    }

    internal void VerifyThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("Register and execute Editor menus on the Editor UI thread.");
    }
    private void VerifyActive() { VerifyThread(); ObjectDisposedException.ThrowIf(_disposed, this); }

    private static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var parts = path.Split('/').Select(part => part.Trim()).ToArray();
        if (parts.Any(part => part.Length == 0 || part.Contains('\\')))
            throw new ArgumentException("Menu paths require nonempty segments separated by '/'.", nameof(path));
        return string.Join('/', parts);
    }

    private void ValidateAvailable(IEnumerable<string> pending)
    {
        var paths = new HashSet<string>(_entries.Keys, StringComparer.Ordinal);
        foreach (string path in pending)
        {
            if (!paths.Add(path)) throw new InvalidOperationException($"Menu command is already registered: {path}");
            foreach (string other in paths)
                if (other != path && (other.StartsWith(path + "/", StringComparison.Ordinal) || path.StartsWith(other + "/", StringComparison.Ordinal)))
                    throw new InvalidOperationException($"A menu command cannot also contain child commands: {path}");
        }
    }

    private static void ValidateMethod(MethodInfo method, bool validate, IEditorHost? host)
    {
        var parameters = method.GetParameters();
        if (!method.IsStatic || method.ContainsGenericParameters || method.ReturnType != (validate ? typeof(bool) : typeof(void)) ||
            parameters.Length > 1 || parameters.Length == 1 && parameters[0].ParameterType != typeof(IEditorHost))
            throw new ArgumentException($"Menu method must be static {(validate ? "bool" : "void")} with no parameters or one IEditorHost: {method.DeclaringType?.FullName}.{method.Name}");
        if (parameters.Length == 1 && host == null)
            throw new ArgumentException($"Menu method requires an Editor host: {method.DeclaringType?.FullName}.{method.Name}", nameof(host));
    }

    private static Action BindAction(MethodInfo method, IEditorHost? host)
    {
        Action command;
        if (method.GetParameters().Length == 0) command = method.CreateDelegate<Action>();
        else { var bound = method.CreateDelegate<Action<IEditorHost>>(); command = () => bound(host!); }
        return host == null ? command : () => { using var context = EditorContext.Use(host); command(); };
    }
    private static Func<bool> BindValidation(MethodInfo method, IEditorHost? host)
    {
        Func<bool> validation;
        if (method.GetParameters().Length == 0) validation = method.CreateDelegate<Func<bool>>();
        else { var bound = method.CreateDelegate<Func<IEditorHost, bool>>(); validation = () => bound(host!); }
        return host == null ? validation : () => { using var context = EditorContext.Use(host); return validation(); };
    }

    private IDisposable Add(Pending pending)
    {
        if (_nextOrder == long.MaxValue) throw new InvalidOperationException("Menu registration order exhausted.");
        var entry = new EditorMenuEntry(pending.Path, pending.Command, pending.Priority, ++_nextOrder,
            pending.CanExecute, pending.IsChecked, VerifyThread);
        _entries.Add(entry.Path, entry);
        try { NotifyChanged(); }
        catch { _entries.Remove(entry.Path); entry.Deactivate(); throw; }
        return new Registration(this, entry);
    }

    private void Remove(EditorMenuEntry entry)
    {
        VerifyThread();
        if (_disposed || !_entries.TryGetValue(entry.Path, out var current) || !ReferenceEquals(current, entry)) return;
        _entries.Remove(entry.Path);
        entry.Deactivate();
        NotifyChanged();
    }

    internal IDisposable Batch() { VerifyThread(); _batchDepth++; return new NotificationBatch(this); }
    private void NotifyChanged()
    {
        if (_batchDepth != 0) { _changed = true; return; }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private void EndBatch()
    {
        if (--_batchDepth == 0 && _changed) { _changed = false; Changed?.Invoke(this, EventArgs.Empty); }
    }

    public void Dispose()
    {
        VerifyThread();
        if (_disposed) return;
        foreach (var entry in _entries.Values) entry.Deactivate();
        bool changed = _entries.Count != 0;
        _entries.Clear();
        try { if (changed) NotifyChanged(); }
        finally { Changed = null; _disposed = true; }
    }

    private readonly record struct Pending(string Path, Action Command, int Priority, Func<bool>? CanExecute, Func<bool>? IsChecked);
    private sealed class Registration(EditorMenuRegistry owner, EditorMenuEntry entry) : IDisposable
    {
        private EditorMenuRegistry? _owner = owner;
        public void Dispose() { if (_owner is not { } registry) return; registry.Remove(entry); _owner = null; }
    }
    private sealed class NotificationBatch(EditorMenuRegistry owner) : IDisposable
    {
        private EditorMenuRegistry? _owner = owner;
        public void Dispose() { if (_owner is not { } registry) return; registry.VerifyThread(); _owner = null; registry.EndBatch(); }
    }
    private sealed class LeaseGroup(EditorMenuRegistry owner, List<IDisposable> leases) : IDisposable
    {
        private List<IDisposable>? _leases = leases;
        public void Dispose()
        {
            owner.VerifyThread();
            if (_leases is not { } owned) return;
            try { using (owner.Batch()) for (int i = owned.Count - 1; i >= 0; i--) owned[i].Dispose(); }
            finally { owned.Clear(); _leases = null; }
        }
    }
}

/// <summary>Owns registrations for one module load; disposal also releases child scopes.</summary>
public sealed class EditorMenuScope : IEditorMenuRegistry, IDisposable
{
    private readonly EditorMenuRegistry _registry;
    private readonly List<IDisposable> _owned = [];
    private EventHandler? _handlers;
    private bool _disposed;
    internal EditorMenuScope(EditorMenuRegistry registry) => _registry = registry;
    private IEditorHost? _host;
    internal void SetHost(IEditorHost host) { VerifyActive(); _host = host; }
    public IReadOnlyList<EditorMenuEntry> Entries { get { VerifyActive(); return _registry.Entries; } }
    public event EventHandler? Changed
    {
        add { VerifyActive(); _registry.Changed += value; _handlers += value; }
        remove { _registry.VerifyThread(); _registry.Changed -= value; _handlers -= value; }
    }
    public IDisposable Register(string path, Action command, int priority = 0, Func<bool>? canExecute = null, Func<bool>? isChecked = null)
    {
        VerifyActive();
        Action execute = _host is not { } host ? command : () => { using var context = EditorContext.Use(host); command(); };
        Func<bool>? Bind(Func<bool>? read) => read == null || _host == null ? read : () => { using var context = EditorContext.Use(_host); return read(); };
        var lease = _registry.Register(path, execute, priority, Bind(canExecute), Bind(isChecked)); _owned.Add(lease); return lease;
    }
    public IDisposable RegisterAttributed(Assembly assembly, IEditorHost? host = null)
    { VerifyActive(); var lease = _registry.RegisterAttributed(assembly, host ?? _host); _owned.Add(lease); return lease; }
    public EditorMenuScope CreateScope()
    { VerifyActive(); var scope = _registry.CreateScope(); if (_host != null) scope.SetHost(_host); _owned.Add(scope); return scope; }
    private void VerifyActive() { _registry.VerifyThread(); ObjectDisposedException.ThrowIf(_disposed, this); }
    public void Dispose()
    {
        _registry.VerifyThread();
        if (_disposed) return;
        _disposed = true;
        if (_handlers != null)
        {
            // Other subscribers may have been inserted between this scope's handlers.
            foreach (EventHandler handler in _handlers.GetInvocationList()) _registry.Changed -= handler;
            _handlers = null;
        }
        try { using (_registry.Batch()) for (int i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose(); }
        finally { _owned.Clear(); _host = null; }
    }
}
