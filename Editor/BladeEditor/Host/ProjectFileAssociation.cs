using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace BladeEditor.Host;

[SupportedOSPlatform("windows")]
internal static class ProjectFileAssociation
{
    private const string Extension = ".bladeproject";
    private const string ProgId = "BladeEngine.Project";
    private const string ClassesPath = @"Software\Classes";
    private const string ExtensionPath = ClassesPath + @"\" + Extension;
    private const string UserChoicePath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\" + Extension + @"\UserChoice";
    private const string ExecutableName = "BladeEditor.exe";
    private const uint AssociationChanged = 0x08000000;
    private const uint IdList = 0;

    internal static void Register()
    {
        string? executable = Environment.ProcessPath;
        if (executable == null || !string.Equals(Path.GetFileName(executable), ExecutableName, StringComparison.OrdinalIgnoreCase))
            return;

        string command = $"\"{executable}\" --project \"%1\"";
        using var classes = Registry.CurrentUser.CreateSubKey(ClassesPath);
        using var project = classes.CreateSubKey(ProgId);
        using var projectCommand = project.CreateSubKey(@"shell\open\command");
        using var icon = project.CreateSubKey("DefaultIcon");

        bool changed = SetString(project, null, "Blade Engine Project");
        changed |= SetString(projectCommand, null, command);
        changed |= SetString(icon, null, $"\"{executable}\",0");

        // Offer Open With even when a machine-wide extension is already registered.
        using var application = classes.CreateSubKey(@"Applications\" + ExecutableName);
        using var applicationCommand = application.CreateSubKey(@"shell\open\command");
        using var supportedTypes = application.CreateSubKey("SupportedTypes");
        changed |= SetString(application, "FriendlyAppName", "Blade Editor");
        changed |= SetString(applicationCommand, null, command);
        changed |= SetString(supportedTypes, Extension, "");

        using var machineExtension = Registry.LocalMachine.OpenSubKey(ExtensionPath);
        // A new per-user extension key can shadow an existing machine-wide key.
        using var extension = machineExtension == null
            ? classes.CreateSubKey(Extension)
            : classes.OpenSubKey(Extension, writable: true);
        if (extension != null)
        {
            using var openWith = extension.CreateSubKey("OpenWithProgids");
            if (!Array.Exists(openWith.GetValueNames(), name => string.Equals(name, ProgId, StringComparison.OrdinalIgnoreCase)))
            {
                openWith.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
                changed = true;
            }

            using var userChoice = Registry.CurrentUser.OpenSubKey(UserChoicePath);
            if ((userChoice == null || IsOurProgram(userChoice.GetValue("ProgId"))) &&
                HasAvailableFallback(extension) && (machineExtension == null || HasAvailableFallback(machineExtension)))
            {
                changed |= SetString(extension, null, ProgId);
            }
        }

        if (changed)
            SHChangeNotify(AssociationChanged, IdList, IntPtr.Zero, IntPtr.Zero);
    }

    private static bool HasAvailableFallback(RegistryKey extension)
    {
        object? value = extension.GetValue(null);
        if (IsOurProgram(value))
            return true;
        if (value != null && !Equals(value, string.Empty))
            return false;

        using var shell = extension.OpenSubKey("shell");
        return shell == null;
    }

    private static bool IsOurProgram(object? value) =>
        value is string progId && string.Equals(progId, ProgId, StringComparison.OrdinalIgnoreCase);

    private static bool SetString(RegistryKey key, string? name, string value)
    {
        if (string.Equals(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string, value, StringComparison.Ordinal))
            return false;

        key.SetValue(name, value, RegistryValueKind.String);
        return true;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
