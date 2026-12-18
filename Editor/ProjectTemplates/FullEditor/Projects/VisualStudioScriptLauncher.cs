using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.CSharp.RuntimeBinder;

namespace BladeEditor.Projects;

internal static class VisualStudioScriptLauncher
{
    private static readonly SemaphoreSlim LaunchGate = new(1);
    private const string StudioMonikerPrefix = "!VisualStudio.DTE.";
    private const string PrimaryView = "{00000000-0000-0000-0000-000000000000}";

    [DllImport("ole32.dll")]
    private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(int reserved, out IBindCtx context);

    internal static Task OpenAsync(string solutionPath, string sourcePath, Action launchSolution) => Task.Run(async () =>
    {
        await LaunchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (TryOpenProjectItem(solutionPath, sourcePath, out bool solutionLoaded)) return;
            if (!solutionLoaded) launchSolution();

            var timeout = Stopwatch.StartNew();
            do
            {
                await Task.Delay(350).ConfigureAwait(false);
                if (TryOpenProjectItem(solutionPath, sourcePath, out _)) return;
            } while (timeout.Elapsed < TimeSpan.FromSeconds(30));

            throw new IOException($"Visual Studio did not report '{Path.GetFileName(sourcePath)}' as a loaded item of the Blade project solution.");
        }
        finally { LaunchGate.Release(); }
    });

    private static bool TryOpenProjectItem(string solutionPath, string sourcePath, out bool solutionLoaded)
    {
        solutionLoaded = false;
        Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out var table));
        Marshal.ThrowExceptionForHR(CreateBindCtx(0, out var context));
        table.EnumRunning(out var names);
        var entry = new IMoniker[1];
        while (names.Next(1, entry, IntPtr.Zero) == 0)
        {
            try
            {
                entry[0].GetDisplayName(context, null, out string name);
                if (!name.StartsWith(StudioMonikerPrefix, StringComparison.Ordinal)) continue;
                table.GetObject(entry[0], out object instance);
                dynamic studio = instance;
                dynamic solution = studio.Solution;
                if (solution.FullName is not string current || !ProjectFiles.PathComparer.Equals(current, solutionPath)) continue;
                solutionLoaded = true;

                // The project system may still be loading after the solution has a name.
                // Opening through ProjectItem keeps scripts and shaders in their project hierarchy.
                dynamic? item = solution.FindProjectItem(sourcePath);
                if (item == null) continue;
                item.Open(PrimaryView).Activate();
                return true;
            }
            catch (COMException) { }
            catch (RuntimeBinderException error) { Debug.WriteLine(error); }
        }
        return false;
    }
}
