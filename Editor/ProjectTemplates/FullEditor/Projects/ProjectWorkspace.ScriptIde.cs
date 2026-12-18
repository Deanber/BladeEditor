using System.Diagnostics;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    internal string EnsureScriptWorkspace()
    {
        var project = RequireProject();
        return ScriptIdeWorkspace.Update(project.RootDirectory, ScriptIdeWorkspace.ListSources(project).Select(source => source.RelativePath));
    }

    internal void OpenScriptWorkspace() => _ = ScriptIdeWorkspace.OpenAsync(EnsureScriptWorkspace());

    internal Task OpenScriptInEditorAsync(ProjectAsset script)
    {
        var project = RequireProject();
        if (script.IsBuiltIn)
        {
            if (Packages.Find(script.Id) is not { Kind: AssetKind.Script } package ||
                !ProjectFiles.PathComparer.Equals(package.FullPath, script.FullPath) ||
                !ScriptIdeWorkspace.IsAuthoredSource(package.RelativePath) || !System.IO.File.Exists(package.FullPath))
                throw new InvalidOperationException("Select an available C# source in Packages.");
            return ScriptIdeWorkspace.OpenAsync(EnsureScriptWorkspace(), package.FullPath);
        }
        var sources = ScriptIdeWorkspace.ListSources(project);
        var source = sources.FirstOrDefault(source => ProjectFiles.PathComparer.Equals(source.FullPath, script.FullPath));
        if (script.IsBuiltIn || source.FullPath == null)
            throw new InvalidOperationException("Select an authored C# file in this project's Assets folder.");
        return ScriptIdeWorkspace.OpenAsync(
            ScriptIdeWorkspace.Update(project.RootDirectory, sources.Select(item => item.RelativePath)), source.FullPath);
    }

    internal static void RefreshScriptWorkspace(EditorProject project)
    {
        try { ScriptIdeWorkspace.Update(project.RootDirectory, ScriptIdeWorkspace.AuthoredAssets(project).Select(source => source.RelativePath)); }
        catch (Exception error) when (ProjectFiles.IsOperationError(error)) { Debug.WriteLine(error); }
    }
}
