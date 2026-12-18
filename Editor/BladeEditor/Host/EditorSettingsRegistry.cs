using System.Diagnostics;
using System.Reflection;
using BladeEditor.Extensibility;

namespace BladeEditor;

public interface IEditorSettingsService : IDisposable
{
    event EventHandler? Changed;
    IReadOnlyList<SettingsProvider> Providers { get; }
    IDisposable Register(SettingsProvider provider);
    IDisposable RegisterAttributed(Assembly assembly);
    IEditorSettingsService CreateScope();
    void OpenProjectSettings(string? path = null);
    void OpenUserPreferences(string? path = null);
    bool Exists(string path, SettingsScope? scope = null);
    void NotifySettingsProviderChanged();
    void RepaintAllSettingsWindows();
}

/// <summary>UI-thread settings registry. Page registrations are owned by disposable module scopes.</summary>
public sealed class EditorSettingsRegistry : IEditorSettingsService
{
    internal sealed class Entry(SettingsProvider provider, IEditorHost? host)
    {
        internal SettingsProvider? Provider = provider;
        internal IEditorHost? Host = host;
        internal Action? Repaint;
    }
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly Dictionary<(SettingsScope Scope, string Path), Entry> _entries = [];
    private bool _disposed;
    private int _batch;
    private bool _changed;
    internal event Action<SettingsScope, string?>? OpenRequested;
    internal event Action? RepaintRequested;
    internal bool IsDisposed => _disposed;
    public event EventHandler? Changed;
    public IReadOnlyList<SettingsProvider> Providers
    {
        get { VerifyActive(); return Array.AsReadOnly(_entries.Values.Select(entry => entry.Provider!).OrderBy(provider => provider.settingsPath, StringComparer.OrdinalIgnoreCase).ToArray()); }
    }
    public IDisposable Register(SettingsProvider provider)
    {
        VerifyActive(); ArgumentNullException.ThrowIfNull(provider);
        var key = (provider.scope, provider.settingsPath);
        if (_entries.ContainsKey(key)) throw new InvalidOperationException($"Settings page already registered: {provider.settingsPath}");
        var entry = new Entry(provider, EditorContext.CurrentHost);
        entry.Repaint = RepaintAllSettingsWindows;
        provider.RepaintRequested += entry.Repaint;
        _entries.Add(key, entry);
        PublishChanged();
        return new Registration(this, key, entry);
    }

    public IDisposable RegisterAttributed(Assembly assembly)
    {
        VerifyActive(); ArgumentNullException.ThrowIfNull(assembly);
        var pending = new List<SettingsProvider>();
        foreach (var type in assembly.GetTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly).OrderBy(method => method.MetadataToken))
            {
                bool single = method.IsDefined(typeof(SettingsProviderAttribute), false);
                bool group = method.IsDefined(typeof(SettingsProviderGroupAttribute), false);
                if (!single && !group) continue;
                if (single == group || !method.IsStatic || method.ContainsGenericParameters || method.GetParameters().Length != 0 ||
                    single && !typeof(SettingsProvider).IsAssignableFrom(method.ReturnType) ||
                    group && !typeof(IEnumerable<SettingsProvider>).IsAssignableFrom(method.ReturnType))
                    throw new InvalidOperationException($"Invalid settings factory: {type.FullName}.{method.Name}");
                object? result;
                try { result = method.Invoke(null, null); }
                catch (TargetInvocationException error) { throw new InvalidOperationException($"Settings factory failed: {type.FullName}.{method.Name}", error.InnerException ?? error); }
                if (single && result is SettingsProvider provider) pending.Add(provider);
                else if (group && result is IEnumerable<SettingsProvider> providers) pending.AddRange(providers.Where(provider => provider != null));
            }
        var keys = new HashSet<(SettingsScope, string)>();
        foreach (var provider in pending)
            if (!keys.Add((provider.scope, provider.settingsPath)) || _entries.ContainsKey((provider.scope, provider.settingsPath)))
                throw new InvalidOperationException($"Settings page already registered: {provider.settingsPath}");
        var registrations = new List<IDisposable>();
        Batch(() =>
        {
            try { foreach (var provider in pending) registrations.Add(Register(provider)); }
            catch { foreach (var registration in registrations) registration.Dispose(); throw; }
        });
        return new RegistrationGroup(this, registrations);
    }
    public IEditorSettingsService CreateScope() { VerifyActive(); return new EditorSettingsScope(this, EditorContext.CurrentHost); }
    public void OpenProjectSettings(string? path = null) => Open(SettingsScope.Project, path);
    public void OpenUserPreferences(string? path = null) => Open(SettingsScope.User, path);
    public bool Exists(string path, SettingsScope? scope = null)
    {
        VerifyActive(); path = SettingsProvider.NormalizePath(path);
        return scope.HasValue ? _entries.ContainsKey((scope.Value, path)) : _entries.Keys.Any(key => key.Path == path);
    }
    public void NotifySettingsProviderChanged() { VerifyActive(); PublishChanged(); }
    public void RepaintAllSettingsWindows()
    {
        VerifyActive(); RepaintRequested?.Invoke();
    }
    internal Entry? Find(SettingsScope scope, string path) => _entries.GetValueOrDefault((scope, path));
    internal void VerifyActive()
    {
        VerifyThread(); ObjectDisposedException.ThrowIf(_disposed, this);
    }
    internal void VerifyThread()
    {
        if (Environment.CurrentManagedThreadId != _thread) throw new InvalidOperationException("Use settings services on their Editor UI thread.");
    }
    private void Open(SettingsScope scope, string? path)
    {
        VerifyActive();
        if (!string.IsNullOrWhiteSpace(path))
        {
            path = SettingsProvider.NormalizePath(path);
            if (!Exists(path, scope)) throw new KeyNotFoundException($"No {scope} settings page is registered at '{path}'.");
        }
        OpenRequested?.Invoke(scope, path);
    }
    internal void Batch(Action action)
    {
        VerifyActive(); ++_batch;
        try { action(); }
        finally { if (--_batch == 0 && _changed) { _changed = false; PublishChanged(); } }
    }
    private void PublishChanged()
    {
        if (_batch != 0) { _changed = true; return; }
        if (Changed == null) return;
        foreach (EventHandler handler in Changed.GetInvocationList())
            try { handler(this, EventArgs.Empty); }
            catch (Exception error) { Debug.WriteLine(error); }
    }
    private void Remove((SettingsScope Scope, string Path) key, Entry entry)
    {
        VerifyThread();
        if (_disposed || !_entries.TryGetValue(key, out var current) || !ReferenceEquals(entry, current)) return;
        _entries.Remove(key);
        if (entry.Provider is { } provider) provider.RepaintRequested -= entry.Repaint;
        entry.Provider = null; entry.Host = null; entry.Repaint = null;
        PublishChanged();
    }
    public void Dispose()
    {
        VerifyThread(); if (_disposed) return;
        _disposed = true;
        OpenRequested = null;
        RepaintRequested = null;
        foreach (var entry in _entries.Values)
        {
            if (entry.Provider is { } provider) provider.RepaintRequested -= entry.Repaint;
            entry.Provider = null; entry.Host = null; entry.Repaint = null;
        }
        _entries.Clear(); Changed = null;
    }
    private sealed class Registration(EditorSettingsRegistry owner, (SettingsScope Scope, string Path) key, Entry entry) : IDisposable
    {
        private EditorSettingsRegistry? _owner = owner;
        public void Dispose() { _owner?.Remove(key, entry); _owner = null; }
    }
    private sealed class RegistrationGroup(EditorSettingsRegistry owner, List<IDisposable> registrations) : IDisposable
    {
        private List<IDisposable>? _registrations = registrations;
        public void Dispose()
        {
            if (_registrations is not { } current) return;
            owner.VerifyThread();
            if (!owner.IsDisposed) owner.Batch(() => { for (int index = current.Count - 1; index >= 0; --index) current[index].Dispose(); });
            _registrations = null;
        }
    }
}

internal sealed class EditorSettingsScope(EditorSettingsRegistry owner, IEditorHost? host) : IEditorSettingsService
{
    private readonly List<IDisposable> _leases = [];
    private EventHandler? _handlers;
    private bool _disposed;
    public event EventHandler? Changed
    {
        add { Verify(); owner.Changed += value; _handlers += value; }
        remove { owner.VerifyThread(); owner.Changed -= value; _handlers -= value; }
    }
    public IReadOnlyList<SettingsProvider> Providers { get { Verify(); return owner.Providers; } }
    private void Verify() { owner.VerifyActive(); ObjectDisposedException.ThrowIf(_disposed, this); }
    public IDisposable Register(SettingsProvider provider) => Track(() => owner.Register(provider));
    public IDisposable RegisterAttributed(Assembly assembly) => Track(() => owner.RegisterAttributed(assembly));
    public IEditorSettingsService CreateScope() => Track(() => new EditorSettingsScope(owner, host));
    private T Track<T>(Func<T> create) where T : IDisposable
    {
        Verify();
        using var context = host == null ? null : EditorContext.Use(host);
        var lease = create();
        _leases.Add(lease);
        return lease;
    }
    public void OpenProjectSettings(string? path = null) { Verify(); owner.OpenProjectSettings(path); }
    public void OpenUserPreferences(string? path = null) { Verify(); owner.OpenUserPreferences(path); }
    public bool Exists(string path, SettingsScope? scope = null) { Verify(); return owner.Exists(path, scope); }
    public void NotifySettingsProviderChanged() { Verify(); owner.NotifySettingsProviderChanged(); }
    public void RepaintAllSettingsWindows() { Verify(); owner.RepaintAllSettingsWindows(); }
    public void Dispose()
    {
        owner.VerifyThread(); if (_disposed) return; _disposed = true;
        if (_handlers != null)
            foreach (EventHandler handler in _handlers.GetInvocationList()) owner.Changed -= handler;
        _handlers = null;
        if (owner.IsDisposed) { _leases.Clear(); return; }
        owner.Batch(() => { for (int index = _leases.Count - 1; index >= 0; --index) _leases[index].Dispose(); _leases.Clear(); });
    }
}
