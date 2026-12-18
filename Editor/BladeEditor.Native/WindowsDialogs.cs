using BladeEngine;

namespace BladeEditor;

internal static class WindowsDialogs
{
    internal static string? OpenProject(nint owner, string? directory = null) =>
        Pick(owner, "Blade Projects (*.bladeproject)\0*.bladeproject\0\0", directory);

    internal static string? ImportAsset(nint owner) =>
        Pick(owner, "All files\0*.*\0\0");

    internal static string? SaveScene(nint owner, string directory) =>
        Pick(owner, "Blade Scene (*.bladescene)\0*.bladescene\0\0", directory, "bladescene", true);

    internal static string? Pick(nint owner, string filter, string? directory = null,
        string? extension = null, bool save = false) => WindowsUi.PickFile(owner, filter, directory, extension, save);
    internal static void ShowError(string error) => WindowsUi.ShowError(0, "Blade Editor", error);
    internal static bool Confirm(nint owner, string message) => WindowsUi.Confirm(owner, "Blade Editor", message);
    internal static bool ShiftDown => WindowsUi.ShiftDown;
    internal static bool ControlDown => WindowsUi.ControlDown;
}
