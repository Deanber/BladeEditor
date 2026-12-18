using System.Globalization;
using System.IO;
using System.Text.Json;

namespace BladeEditor;

/// <summary>User preferences shared by projects.</summary>
public static class EditorPrefs
{
    private sealed record Value(string Type, string Text);
    private sealed class Store(string path)
    {
        internal readonly string Path = System.IO.Path.GetFullPath(path);
        private Dictionary<string, Value>? values;
        private Exception? loadFailure;
        internal Dictionary<string, Value> Values
        {
            get
            {
                if (values != null) return values;
                try
                {
                    values = File.Exists(Path)
                        ? JsonSerializer.Deserialize<Dictionary<string, Value>>(File.ReadAllText(Path)) ?? new(StringComparer.Ordinal)
                        : new(StringComparer.Ordinal);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    loadFailure = error;
                    values = new(StringComparer.Ordinal);
                }
                return values;
            }
        }
        internal void Save(Dictionary<string, Value> next)
        {
            _ = Values;
            if (loadFailure != null) throw new IOException("The preferences file could not be read. Its contents have been preserved.", loadFailure);
            string directory = System.IO.Path.GetDirectoryName(Path)!;
            Directory.CreateDirectory(directory);
            string temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(next, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, Path, overwrite: true);
                values = next;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
    private sealed class StorageScope(Store value) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                overrides.Remove(value);
            }
        }
    }
    private static readonly object gate = new();
    private static readonly Store user = new(System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BladeEngine", "Editor", "preferences.json"));
    private static readonly List<Store> overrides = [];
    private static Store Current => overrides.Count == 0 ? user : overrides[^1];

    /// <summary>Raised after a preference has been committed. An empty key denotes DeleteAll.</summary>
    public static event Action<string>? Changed;
    public static bool GetBool(string key, bool defaultValue = false) => Read(key, "bool") is { } text && bool.TryParse(text, out bool result) ? result : defaultValue;
    public static int GetInt(string key, int defaultValue = 0) => Read(key, "int") is { } text && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) ? result : defaultValue;
    public static float GetFloat(string key, float defaultValue = 0) => Read(key, "float") is { } text && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float result) && float.IsFinite(result) ? result : defaultValue;
    public static string GetString(string key, string defaultValue = "") => Read(key, "string") ?? defaultValue;
    public static void SetBool(string key, bool value) => Write(key, new("bool", value.ToString(CultureInfo.InvariantCulture)));
    public static void SetInt(string key, int value) => Write(key, new("int", value.ToString(CultureInfo.InvariantCulture)));
    public static void SetFloat(string key, float value)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        Write(key, new("float", value.ToString("R", CultureInfo.InvariantCulture)));
    }
    public static void SetString(string key, string? value) => Write(key, new("string", value ?? ""));
    public static bool HasKey(string key) { ArgumentNullException.ThrowIfNull(key); lock (gate) return Current.Values.ContainsKey(key); }
    public static void DeleteKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate)
        {
            if (!Current.Values.ContainsKey(key)) return;
            var next = new Dictionary<string, Value>(Current.Values, StringComparer.Ordinal);
            next.Remove(key); Current.Save(next);
        }
        PublishChanged(key);
    }
    public static void DeleteAll()
    {
        lock (gate) { if (Current.Values.Count == 0) return; Current.Save(new(StringComparer.Ordinal)); }
        PublishChanged("");
    }
    /// <summary>Use an isolated preferences file for a test or an embedded Editor host. Dispose when the host closes.</summary>
    public static IDisposable UseStorage(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var store = new Store(path);
        lock (gate) overrides.Add(store);
        return new StorageScope(store);
    }
    private static string? Read(string key, string type)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate) return Current.Values.TryGetValue(key, out var value) && value is not null && value.Type == type ? value.Text : null;
    }
    private static void Write(string key, Value value)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (gate)
        {
            if (Current.Values.TryGetValue(key, out var previous) && previous == value) return;
            var next = new Dictionary<string, Value>(Current.Values, StringComparer.Ordinal) { [key] = value };
            Current.Save(next);
        }
        PublishChanged(key);
    }
    private static void PublishChanged(string key)
    {
        if (Changed is not { } listeners) return;
        foreach (Action<string> listener in listeners.GetInvocationList())
            try { listener(key); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine("Editor preference observer failed: " + error); }
    }
}
