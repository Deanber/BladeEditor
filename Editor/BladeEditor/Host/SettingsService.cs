namespace BladeEditor;

public static class SettingsService
{
    private static IEditorSettingsService Current => EditorContext.CurrentHost?.Settings ??
        throw new InvalidOperationException("No active Editor settings service is available.");
    public static void OpenProjectSettings(string? settingsPath = null) => Current.OpenProjectSettings(settingsPath);
    public static void OpenUserPreferences(string? settingsPath = null) => Current.OpenUserPreferences(settingsPath);
    public static bool Exists(string settingsPath) => Current.Exists(settingsPath);
    public static void NotifySettingsProviderChanged() => Current.NotifySettingsProviderChanged();
    public static void RepaintAllSettingsWindow() => Current.RepaintAllSettingsWindows();
}
