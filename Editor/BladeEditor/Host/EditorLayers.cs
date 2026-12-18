using System.Diagnostics;
using System.IO;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace BladeEditor;

/// <summary>A native-rendered, screen-facing triangle icon in normalized [-1, 1] coordinates.</summary>
public sealed class EditorGizmoIcon
{
    private readonly Vector2[] _vertices;
    private readonly uint[] _indices;
    public Vector2[] Vertices => (Vector2[])_vertices.Clone();
    public uint[] Indices => (uint[])_indices.Clone();
    public uint Color { get; }
    public float SizePixels { get; }

    /// <param name="color">Packed ABGR: red in the low byte, alpha in the high byte.</param>
    public EditorGizmoIcon(Vector2[] vertices, uint[] indices, uint color = 0xFFFFFFFF, float sizePixels = 24f)
    {
        ArgumentNullException.ThrowIfNull(vertices); ArgumentNullException.ThrowIfNull(indices);
        if (vertices.Length < 3 || vertices.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
            point.X < -1 || point.X > 1 || point.Y < -1 || point.Y > 1))
            throw new ArgumentException("Icons require at least three finite vertices in [-1, 1].", nameof(vertices));
        if (indices.Length == 0 || indices.Length % 3 != 0 || indices.Any(index => index >= vertices.Length))
            throw new ArgumentException("Icon indices must contain complete triangles within the vertex array.", nameof(indices));
        if (!float.IsFinite(sizePixels) || sizePixels <= 0) throw new ArgumentOutOfRangeException(nameof(sizePixels));
        _vertices = (Vector2[])vertices.Clone(); _indices = (uint[])indices.Clone(); Color = color; SizePixels = sizePixels;
    }
}

/// <summary>Editor visualization metadata, independent of GameObject layers and runtime layer masks.</summary>
public sealed record EditorLayer(string Id, string DisplayName, bool IsBuiltIn, bool IsVisible,
    Type? ComponentType = null, EditorGizmoIcon? Icon = null)
{
    public bool HasIcon { get; init; } = true;
    public IReadOnlyList<EditorGizmoDrawer> Drawers { get; init; } = Array.Empty<EditorGizmoDrawer>();
}

public interface IEditorLayerService : IDisposable
{
    event EventHandler? Changed;
    IReadOnlyList<string> Ids { get; }
    IReadOnlyList<EditorLayer> GetLayers();
    IDisposable Register(string id, string displayName);
    IDisposable RegisterComponent(Type componentType, string displayName, EditorGizmoIcon? icon = null);
    IDisposable RegisterComponent(Type componentType, string displayName, Action<object, EditorGizmoContext> drawer,
        GizmoType gizmoType, EditorGizmoIcon? icon = null);
    IDisposable RegisterAttributed(Assembly assembly);
    bool IsVisible(string id);
    void SetVisible(string id, bool visible);
    IEditorLayerService CreateScope();
    IDisposable RegisterAssembly(Assembly assembly);
}

internal interface IEditorLayerRegistrationOwner
{
    IDisposable RegisterOwned(string id, string displayName, Type? componentType, EditorGizmoIcon? icon, Assembly source);
    IDisposable RegisterDrawerOwned(Type componentType, string displayName, EditorGizmoDrawer drawer, EditorGizmoIcon? icon, Assembly source);
}

/// <summary>Project-local editor visualization categories. It never reads or changes runtime layer data.</summary>
public sealed class EditorLayerRegistry : IEditorLayerService, IEditorLayerRegistrationOwner
{
    private sealed class Entry(string id, string name, bool builtIn, Type? component)
    {
        internal readonly string Id = id, Name = name;
        internal readonly bool BuiltIn = builtIn;
        internal Type? Component = component;
        internal readonly List<Contribution> Parts = [];
        internal void Release() { Component = null; foreach (var part in Parts) part.Release(); Parts.Clear(); }
    }
    private sealed class Contribution(string name, EditorGizmoIcon? icon, bool hasIcon, EditorGizmoDrawer? drawer, Assembly source)
    {
        internal readonly string Name = name;
        internal readonly bool HasIcon = hasIcon;
        internal EditorGizmoIcon? Icon = icon;
        internal EditorGizmoDrawer? Drawer = drawer;
        internal Assembly? Source = source;
        internal void Release() { Icon = null; Drawer?.Release(); Drawer = null; Source = null; }
    }
    private sealed class Listener(EventHandler handler)
    {
        internal EventHandler? Handler = handler;
        internal Assembly? Source = handler.Method.Module.Assembly;
        internal void Release() { Handler = null; Source = null; }
    }
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _visibility = new(StringComparer.Ordinal);
    private readonly List<Listener> _listeners = [];
    private readonly HashSet<Assembly> _unloading = [];
    private readonly string? _storagePath;
    private Exception? _loadFailure;
    private IReadOnlyList<EditorLayer>? _snapshot;
    private bool _disposed;
    private int _batch;
    private bool _changed;

    /// <param name="storagePath">Optional project sidecar; only visibility states are saved.</param>
    public EditorLayerRegistry(string? storagePath = null)
    {
        if (storagePath != null)
        {
            _storagePath = Path.GetFullPath(storagePath);
            try
            {
                if (File.Exists(_storagePath))
                {
                    var document = JsonSerializer.Deserialize<VisibilityDocument>(File.ReadAllText(_storagePath)) ??
                        throw new InvalidDataException("Empty editor layer visibility document.");
                    if (document.Version != 1 || document.Visibility == null) throw new InvalidDataException("Unsupported editor layer visibility document.");
                    foreach (var pair in document.Visibility) { ValidateId(pair.Key); _visibility.Add(pair.Key, pair.Value); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { _visibility.Clear(); _loadFailure = error; Debug.WriteLine(error); }
        }
        _entries.Add(EditorLayers.Handles, new Entry(EditorLayers.Handles, "Transform Handles", true, null));
    }
    public event EventHandler? Changed
    {
        add { Verify(); if (value != null) foreach (EventHandler handler in value.GetInvocationList()) Subscribe(handler); }
        remove { VerifyThread(); if (value != null) foreach (EventHandler handler in value.GetInvocationList()) RemoveLastListener(handler); }
    }
    public IReadOnlyList<string> Ids { get { Verify(); return Array.AsReadOnly(_entries.Keys.ToArray()); } }
    public IReadOnlyList<EditorLayer> GetLayers()
    {
        Verify(); return _snapshot ??= Array.AsReadOnly(_entries.Values.Select(entry =>
        {
            var icon = entry.Parts.FirstOrDefault(part => part.HasIcon);
            return new EditorLayer(entry.Id, icon?.Name ?? entry.Parts.FirstOrDefault()?.Name ?? entry.Name,
                entry.BuiltIn, !_visibility.TryGetValue(entry.Id, out bool visible) || visible, entry.Component, icon?.Icon)
            { HasIcon = icon != null, Drawers = Array.AsReadOnly(entry.Parts.Where(part => part.Drawer != null).Select(part => part.Drawer!).ToArray()) };
        }).ToArray());
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IDisposable Register(string id, string displayName) => RegisterOwned(id, displayName, null, null, Assembly.GetCallingAssembly());
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IDisposable RegisterComponent(Type componentType, string displayName, EditorGizmoIcon? icon = null) =>
        RegisterOwned(EditorLayers.GetComponentId(componentType), displayName, componentType, icon, Assembly.GetCallingAssembly());
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IDisposable RegisterComponent<T>(string displayName, EditorGizmoIcon? icon = null) =>
        RegisterOwned(EditorLayers.GetComponentId(typeof(T)), displayName, typeof(T), icon, Assembly.GetCallingAssembly());
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IDisposable RegisterComponent(Type componentType, string displayName, Action<object, EditorGizmoContext> drawer,
        GizmoType gizmoType, EditorGizmoIcon? icon = null) =>
        RegisterDrawerOwned(componentType, displayName, new EditorGizmoDrawer(componentType, drawer, gizmoType, drawer), icon, Assembly.GetCallingAssembly());
    IDisposable IEditorLayerRegistrationOwner.RegisterOwned(string id, string name, Type? component, EditorGizmoIcon? icon, Assembly source) =>
        RegisterOwned(id, name, component, icon, source);
    IDisposable IEditorLayerRegistrationOwner.RegisterDrawerOwned(Type type, string name, EditorGizmoDrawer drawer, EditorGizmoIcon? icon, Assembly source) =>
        RegisterDrawerOwned(type, name, drawer, icon, source);
    private IDisposable RegisterOwned(string id, string name, Type? component, EditorGizmoIcon? icon, Assembly source)
        => RegisterPart(id, name, component, icon, true, null, source);
    private IDisposable RegisterDrawerOwned(Type type, string name, EditorGizmoDrawer drawer, EditorGizmoIcon? icon, Assembly source)
        => RegisterPart(EditorLayers.GetComponentId(type), name, type, icon, icon != null, drawer, source);
    private IDisposable RegisterPart(string id, string name, Type? component, EditorGizmoIcon? icon, bool hasIcon, EditorGizmoDrawer? drawer, Assembly source)
    {
        Verify(); ValidateId(id); ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_unloading.Contains(source) || component != null && _unloading.Contains(component.Assembly))
            throw new InvalidOperationException("Cannot register editor layers while their assembly is unloading.");
        if (_entries.TryGetValue(id, out var entry))
        {
            if (entry.BuiltIn || component == null || entry.Component != component || hasIcon && entry.Parts.Any(part => part.HasIcon) ||
                drawer != null && entry.Parts.Any(part => part.Drawer?.SameRegistration(drawer) == true))
                throw new InvalidOperationException($"Editor layer '{id}' or its icon/drawer is already registered; built-in layers cannot be replaced.");
        }
        else { entry = new Entry(id, name, false, component); _entries.Add(id, entry); }
        var contribution = new Contribution(name, icon, hasIcon, drawer, source); entry.Parts.Add(contribution);
        PublishChanged(); return new Registration(this, entry, contribution);
    }
    public IDisposable RegisterAttributed(Assembly assembly)
    {
        Verify(); ArgumentNullException.ThrowIfNull(assembly);
        var pending = new List<(Type Type, string Name, EditorGizmoDrawer Drawer)>();
        foreach (var type in assembly.GetTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).OrderBy(method => method.MetadataToken))
                foreach (var attribute in method.GetCustomAttributes<DrawGizmoAttribute>(false))
                {
                    var parameters = method.GetParameters();
                    if (!method.IsStatic || method.ReturnType != typeof(void) || method.ContainsGenericParameters || parameters.Length != 2 ||
                        parameters[0].ParameterType.IsByRef || parameters[0].ParameterType.IsValueType ||
                        parameters[1].ParameterType != typeof(EditorGizmoContext) && parameters[1].ParameterType != typeof(GizmoType) ||
                        method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                        throw new InvalidOperationException($"Invalid gizmo drawer '{type.FullName}.{method.Name}': use synchronous static void Draw(T, EditorGizmoContext) or Draw(T, GizmoType).");
                    Type component = attribute.DrawnType ?? parameters[0].ParameterType;
                    if (!parameters[0].ParameterType.IsAssignableFrom(component) || component.ContainsGenericParameters || component.IsValueType)
                        throw new InvalidOperationException($"Gizmo drawer '{type.FullName}.{method.Name}' cannot draw '{component}'.");
                    EditorLayers.GetComponentId(component);
                    var value = Expression.Parameter(typeof(object), "component"); var context = Expression.Parameter(typeof(EditorGizmoContext), "context");
                    Expression second = parameters[1].ParameterType == typeof(EditorGizmoContext) ? context : Expression.Property(context, "SelectionFlags");
                    var callback = Expression.Lambda<Action<object, EditorGizmoContext>>(Expression.Call(method, Expression.Convert(value, parameters[0].ParameterType), second), value, context).Compile();
                    var drawer = new EditorGizmoDrawer(component, callback, attribute.GizmoType, method);
                    if (_unloading.Contains(assembly) || _unloading.Contains(component.Assembly))
                        throw new InvalidOperationException("Cannot register gizmo drawers while their assembly is unloading.");
                    if (_entries.TryGetValue(EditorLayers.GetComponentId(component), out var category) && (category.BuiltIn || category.Component != component))
                        throw new InvalidOperationException($"Editor layer '{EditorLayers.GetComponentId(component)}' is already registered for another category.");
                    if (pending.Any(item => item.Type == component && item.Drawer.SameRegistration(drawer)) ||
                        _entries.TryGetValue(EditorLayers.GetComponentId(component), out var existing) && existing.Parts.Any(part => part.Drawer?.SameRegistration(drawer) == true))
                        throw new InvalidOperationException($"Gizmo drawer '{type.FullName}.{method.Name}' is already registered for '{component.FullName}'.");
                    pending.Add((component, component.Name, drawer));
                }
        var registrations = new List<IDisposable>();
        Batch(() =>
        {
            try { foreach (var item in pending) registrations.Add(RegisterDrawerOwned(item.Type, item.Name, item.Drawer, null, assembly)); }
            catch { for (int index = registrations.Count - 1; index >= 0; --index) registrations[index].Dispose(); throw; }
        });
        return new RegistrationGroup(this, registrations);
    }
    public bool IsVisible(string id) { Verify(); ValidateId(id); return !_visibility.TryGetValue(id, out bool visible) || visible; }
    public void SetVisible(string id, bool visible)
    {
        Verify(); ValidateId(id);
        if ((!_visibility.TryGetValue(id, out bool previous) || previous) == visible) return;
        var next = new Dictionary<string, bool>(_visibility, StringComparer.Ordinal) { [id] = visible };
        Save(next); _visibility[id] = visible; PublishChanged();
    }
    public IEditorLayerService CreateScope() { Verify(); return new EditorLayerScope(this); }
    public IDisposable RegisterAssembly(Assembly assembly) { Verify(); ArgumentNullException.ThrowIfNull(assembly); return new AssemblyLease(this, assembly); }
    private void Save(Dictionary<string, bool> visibility)
    {
        if (_storagePath == null) return;
        if (_loadFailure != null) throw new IOException($"Cannot replace unreadable editor layer visibility file '{_storagePath}'.", _loadFailure);
        Directory.CreateDirectory(Path.GetDirectoryName(_storagePath)!);
        string temporary = _storagePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new VisibilityDocument { Visibility = visibility }, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, _storagePath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private sealed class VisibilityDocument
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, bool>? Visibility { get; set; } = new(StringComparer.Ordinal);
    }
    private void Remove(Entry entry, Contribution contribution)
    {
        VerifyThread();
        if (_disposed || !_entries.TryGetValue(entry.Id, out var current) || !ReferenceEquals(entry, current)) return;
        if (!entry.Parts.Remove(contribution)) return;
        contribution.Release();
        if (entry.Parts.Count == 0) { _entries.Remove(entry.Id); entry.Release(); }
        PublishChanged();
    }
    private void RemoveAssembly(Assembly assembly)
    {
        VerifyThread(); if (_disposed) return;
        bool guard = _unloading.Add(assembly), changed = false;
        try
        {
            foreach (var listener in _listeners.Where(listener => listener.Source == assembly).ToArray()) RemoveListener(listener);
            foreach (var entry in _entries.Values.Where(entry => !entry.BuiltIn).ToArray())
            {
                foreach (var part in entry.Parts.Where(part => part.Source == assembly || entry.Component?.Assembly == assembly).ToArray())
                { entry.Parts.Remove(part); part.Release(); changed = true; }
                if (entry.Parts.Count == 0) { _entries.Remove(entry.Id); entry.Release(); }
            }
            if (changed) PublishChanged();
        }
        finally { if (guard) _unloading.Remove(assembly); }
    }
    internal IDisposable Subscribe(EventHandler handler)
    {
        Verify();
        if (_unloading.Contains(handler.Method.Module.Assembly)) throw new InvalidOperationException("Cannot subscribe to editor layers while the assembly is unloading.");
        var listener = new Listener(handler); _listeners.Add(listener); return new ListenerLease(this, listener);
    }
    private void RemoveLastListener(EventHandler handler)
    { var listener = _listeners.LastOrDefault(listener => listener.Handler == handler); if (listener != null) RemoveListener(listener); }
    private void RemoveListener(Listener listener) { VerifyThread(); _listeners.Remove(listener); listener.Release(); }
    private void PublishChanged()
    {
        _snapshot = null;
        if (_batch != 0) { _changed = true; return; }
        foreach (var listener in _listeners.ToArray())
            try { listener.Handler?.Invoke(this, EventArgs.Empty); } catch (Exception error) { Debug.WriteLine(error); }
    }
    private void Batch(Action action)
    { ++_batch; try { action(); } finally { if (--_batch == 0 && _changed) { _changed = false; PublishChanged(); } } }
    internal void Verify() { VerifyThread(); ObjectDisposedException.ThrowIf(_disposed, this); }
    internal void VerifyThread()
    { if (Environment.CurrentManagedThreadId != _thread) throw new InvalidOperationException("Use editor layers on their Editor UI thread."); }
    private static void ValidateId(string id)
    { ArgumentException.ThrowIfNullOrWhiteSpace(id); if (id != id.Trim()) throw new ArgumentException("Editor layer IDs cannot begin or end with whitespace.", nameof(id)); }
    public void Dispose()
    {
        VerifyThread(); if (_disposed) return; _disposed = true;
        foreach (var entry in _entries.Values) entry.Release();
        foreach (var listener in _listeners) listener.Release();
        _entries.Clear(); _listeners.Clear(); _visibility.Clear(); _unloading.Clear(); _snapshot = null;
    }
    private sealed class Registration(EditorLayerRegistry owner, Entry entry, Contribution contribution) : IDisposable
    {
        private EditorLayerRegistry? _owner = owner;
        private Entry? _entry = entry;
        private Contribution? _part = contribution;
        public void Dispose() { if (_owner is not { } current || _entry is not { } item || _part is not { } part) return; current.Remove(item, part); _owner = null; _entry = null; _part = null; }
    }
    private sealed class RegistrationGroup(EditorLayerRegistry owner, List<IDisposable> registrations) : IDisposable
    {
        private List<IDisposable>? _registrations = registrations;
        public void Dispose()
        {
            if (_registrations is not { } current) return; owner.VerifyThread();
            if (!owner._disposed) owner.Batch(() => { for (int i = current.Count - 1; i >= 0; --i) current[i].Dispose(); });
            current.Clear(); _registrations = null;
        }
    }
    private sealed class ListenerLease(EditorLayerRegistry owner, Listener listener) : IDisposable
    {
        private EditorLayerRegistry? _owner = owner;
        private Listener? _listener = listener;
        internal bool Matches(EventHandler handler) => _listener?.Handler == handler;
        public void Dispose() { if (_owner is not { } current || _listener is not { } item) return; current.RemoveListener(item); _owner = null; _listener = null; }
    }
    private sealed class AssemblyLease(EditorLayerRegistry owner, Assembly assembly) : IDisposable
    {
        private EditorLayerRegistry? _owner = owner;
        private Assembly? _assembly = assembly;
        public void Dispose() { if (_owner is not { } current || _assembly is not { } source) return; current.RemoveAssembly(source); _owner = null; _assembly = null; }
    }
    private sealed class EditorLayerScope(EditorLayerRegistry owner) : IEditorLayerService, IEditorLayerRegistrationOwner
    {
        private readonly List<IDisposable> _leases = [];
        private readonly List<ListenerLease> _listeners = [];
        private bool _disposed;
        private void Verify() { owner.Verify(); ObjectDisposedException.ThrowIf(_disposed, this); }
        public event EventHandler? Changed
        {
            add { Verify(); if (value != null) foreach (EventHandler handler in value.GetInvocationList()) _listeners.Add((ListenerLease)owner.Subscribe(handler)); }
            remove
            {
                owner.VerifyThread(); if (value == null) return;
                foreach (EventHandler handler in value.GetInvocationList())
                    if (_listeners.LastOrDefault(listener => listener.Matches(handler)) is { } listener) { listener.Dispose(); _listeners.Remove(listener); }
            }
        }
        public IReadOnlyList<string> Ids { get { Verify(); return owner.Ids; } }
        public IReadOnlyList<EditorLayer> GetLayers() { Verify(); return owner.GetLayers(); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public IDisposable Register(string id, string name) => RegisterOwned(id, name, null, null, Assembly.GetCallingAssembly());
        [MethodImpl(MethodImplOptions.NoInlining)]
        public IDisposable RegisterComponent(Type component, string name, EditorGizmoIcon? icon = null) => RegisterOwned(EditorLayers.GetComponentId(component), name, component, icon, Assembly.GetCallingAssembly());
        [MethodImpl(MethodImplOptions.NoInlining)]
        public IDisposable RegisterComponent(Type component, string name, Action<object, EditorGizmoContext> drawer,
            GizmoType gizmoType, EditorGizmoIcon? icon = null) =>
            RegisterDrawerOwned(component, name, new EditorGizmoDrawer(component, drawer, gizmoType, drawer), icon, Assembly.GetCallingAssembly());
        public IDisposable RegisterOwned(string id, string name, Type? component, EditorGizmoIcon? icon, Assembly source)
        { Verify(); var lease = owner.RegisterOwned(id, name, component, icon, source); _leases.Add(lease); return lease; }
        public IDisposable RegisterDrawerOwned(Type component, string name, EditorGizmoDrawer drawer, EditorGizmoIcon? icon, Assembly source)
        { Verify(); var lease = owner.RegisterDrawerOwned(component, name, drawer, icon, source); _leases.Add(lease); return lease; }
        public IDisposable RegisterAttributed(Assembly assembly) { Verify(); var lease = owner.RegisterAttributed(assembly); _leases.Add(lease); return lease; }
        public bool IsVisible(string id) { Verify(); return owner.IsVisible(id); }
        public void SetVisible(string id, bool visible) { Verify(); owner.SetVisible(id, visible); }
        public IEditorLayerService CreateScope() { Verify(); var scope = new EditorLayerScope(owner); _leases.Add(scope); return scope; }
        public IDisposable RegisterAssembly(Assembly assembly) { Verify(); var lease = owner.RegisterAssembly(assembly); _leases.Add(lease); return lease; }
        public void Dispose()
        {
            owner.VerifyThread(); if (_disposed) return; _disposed = true;
            foreach (var listener in _listeners) listener.Dispose(); _listeners.Clear();
            for (int index = _leases.Count - 1; index >= 0; --index) _leases[index].Dispose(); _leases.Clear();
        }
    }
}

/// <summary>Editor-context facade for project-local component visualization and transform handles.</summary>
public static class EditorLayers
{
    public const string Handles = "Handles";
    private static IEditorLayerService Current => EditorContext.CurrentHost?.Layers ?? throw new InvalidOperationException("The current Editor host has no layer service.");
    public static event EventHandler? Changed { add => Current.Changed += value; remove => Current.Changed -= value; }
    public static IReadOnlyList<string> Ids => Current.Ids;
    public static IReadOnlyList<EditorLayer> GetLayers() => Current.GetLayers();
    public static bool IsVisible(string id) => Current.IsVisible(id);
    public static void SetVisible(string id, bool visible) => Current.SetVisible(id, visible);
    public static IDisposable RegisterAssembly(Assembly assembly) => Current.RegisterAssembly(assembly);
    public static IDisposable RegisterAttributed(Assembly assembly) => Current.RegisterAttributed(assembly);
    public static string GetComponentId(Type componentType)
    {
        ArgumentNullException.ThrowIfNull(componentType);
        if (componentType.FullName is not { Length: > 0 } name) throw new ArgumentException("A named component type is required.", nameof(componentType));
        return "component:" + name;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable Register(string id, string displayName) => RegisterOwned(id, displayName, null, null, Assembly.GetCallingAssembly());
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable RegisterComponent(Type componentType, string displayName, EditorGizmoIcon? icon = null) =>
        RegisterOwned(GetComponentId(componentType), displayName, componentType, icon, Assembly.GetCallingAssembly());
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable RegisterComponent<T>(string displayName, EditorGizmoIcon? icon = null) =>
        RegisterOwned(GetComponentId(typeof(T)), displayName, typeof(T), icon, Assembly.GetCallingAssembly());
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable RegisterComponent(Type componentType, string displayName, Action<object, EditorGizmoContext> drawer,
        GizmoType gizmoType, EditorGizmoIcon? icon = null) =>
        RegisterDrawerOwned(componentType, displayName, new EditorGizmoDrawer(componentType, drawer, gizmoType, drawer), icon, Assembly.GetCallingAssembly());
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable RegisterComponent<T>(string displayName, Action<T, EditorGizmoContext> drawer, GizmoType gizmoType, EditorGizmoIcon? icon = null)
    {
        ArgumentNullException.ThrowIfNull(drawer);
        return RegisterDrawerOwned(typeof(T), displayName, new EditorGizmoDrawer(typeof(T), (value, context) => drawer((T)value, context), gizmoType, drawer), icon, Assembly.GetCallingAssembly());
    }
    private static IDisposable RegisterDrawerOwned(Type component, string name, EditorGizmoDrawer drawer, EditorGizmoIcon? icon, Assembly source)
    {
        var service = Current;
        return service is IEditorLayerRegistrationOwner owner ? owner.RegisterDrawerOwned(component, name, drawer, icon, source) :
            service.RegisterComponent(component, name, (value, context) => { if (!drawer.TryDraw(value, context, out var error) && error != null) throw error; }, drawer.GizmoType, icon);
    }
    private static IDisposable RegisterOwned(string id, string name, Type? component, EditorGizmoIcon? icon, Assembly source)
    {
        var service = Current;
        return service is IEditorLayerRegistrationOwner owner ? owner.RegisterOwned(id, name, component, icon, source) :
            component != null ? service.RegisterComponent(component, name, icon) : service.Register(id, name);
    }
}

public static class EditorLayerServiceExtensions
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable RegisterComponent<T>(this IEditorLayerService service, string displayName, EditorGizmoIcon? icon = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        return service is IEditorLayerRegistrationOwner owner ? owner.RegisterOwned(EditorLayers.GetComponentId(typeof(T)),
            displayName, typeof(T), icon, Assembly.GetCallingAssembly()) : service.RegisterComponent(typeof(T), displayName, icon);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static IDisposable RegisterComponent<T>(this IEditorLayerService service, string displayName, Action<T, EditorGizmoContext> drawer,
        GizmoType gizmoType, EditorGizmoIcon? icon = null)
    {
        ArgumentNullException.ThrowIfNull(service); ArgumentNullException.ThrowIfNull(drawer);
        var binding = new EditorGizmoDrawer(typeof(T), (value, context) => drawer((T)value, context), gizmoType, drawer);
        return service is IEditorLayerRegistrationOwner owner ? owner.RegisterDrawerOwned(typeof(T), displayName, binding, icon, Assembly.GetCallingAssembly()) :
            service.RegisterComponent(typeof(T), displayName, (value, context) => drawer((T)value, context), gizmoType, icon);
    }
}
