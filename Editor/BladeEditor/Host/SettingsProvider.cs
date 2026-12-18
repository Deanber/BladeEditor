using BladeEditor.Extensibility;

namespace BladeEditor;

public enum SettingsScope { User, Project }

/// <summary>A settings page. The editor generates a navigation button from its path and label.</summary>
public class SettingsProvider
{
    private string? _label;
    public string settingsPath { get; }
    public SettingsScope scope { get; }
    public string label { get => string.IsNullOrWhiteSpace(_label) ? settingsPath[(settingsPath.LastIndexOf('/') + 1)..] : _label; set => _label = value; }
    public HashSet<string> keywords { get; set; }
    public Action<string>? activateHandler { get; set; }
    /// <summary>Build the current fields on each repaint. Store state outside the field builder.</summary>
    public Action<IInspectorFields>? drawHandler { get; set; }
    /// <summary>Optional diagnostics shown while project changes are locked.</summary>
    public Action<IInspectorFields>? drawReadOnlyHandler { get; set; }
    public Action? deactivateHandler { get; set; }
    public Func<string, bool>? hasSearchInterestHandler { get; set; }
    internal event Action? RepaintRequested;

    public SettingsProvider(string path, SettingsScope scope, IEnumerable<string>? keywords = null)
    {
        settingsPath = NormalizePath(path);
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        this.scope = scope;
        this.keywords = new HashSet<string>(keywords ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public virtual void OnActivate(string searchContext) { }
    public virtual void OnGUI(IInspectorFields fields) { }
    public virtual void OnDeactivate() { }
    public virtual bool HasSearchInterest(string searchContext)
    {
        if (hasSearchInterestHandler != null) return hasSearchInterestHandler(searchContext);
        var terms = searchContext.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return terms.All(term => settingsPath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            keywords?.Any(keyword => keyword?.Contains(term, StringComparison.OrdinalIgnoreCase) == true) == true);
    }
    public void Repaint() => RepaintRequested?.Invoke();
    internal void Activate(string searchContext) => (activateHandler ?? OnActivate)(searchContext);
    internal void Draw(IInspectorFields fields) => (drawHandler ?? OnGUI)(fields);
    internal void Deactivate() => (deactivateHandler ?? OnDeactivate)();

    internal static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var parts = path.Split('/').Select(part => part.Trim()).ToArray();
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.Contains('\\')))
            throw new ArgumentException("Settings paths require nonempty segments separated by '/'.", nameof(path));
        return string.Join('/', parts);
    }
}

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class SettingsProviderAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class SettingsProviderGroupAttribute : Attribute { }
