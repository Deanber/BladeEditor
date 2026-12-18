using System.IO;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    internal string EnsureShaderWorkspace()
    {
        var project = RequireProject();
        string solution = EnsureScriptWorkspace();
        // Older/custom script workspace generators may not know about shaders.
        // Keep shader authoring available without replacing their C# policy.
        ShaderIdeWorkspace.Update(project.RootDirectory, Path.Combine(project.RootDirectory, ".blade", "ide"));
        ShaderIdeWorkspace.EnsureSolutionProject(solution);
        return solution;
    }

    internal void OpenShaderWorkspace() => _ = ScriptIdeWorkspace.OpenAsync(EnsureShaderWorkspace());

    internal Task OpenShaderInEditorAsync(ProjectAsset shader)
    {
        var project = RequireProject();
        var source = ShaderIdeWorkspace.ListSources(project.RootDirectory)
            .FirstOrDefault(source => ProjectFiles.PathComparer.Equals(source.FullPath, shader.FullPath));
        if (shader.IsBuiltIn || source.FullPath == null)
            throw new InvalidOperationException("Select an authored shader or HLSL include in this project's Assets or Packages folder.");
        return ScriptIdeWorkspace.OpenAsync(EnsureShaderWorkspace(), source.FullPath);
    }

    internal Task<bool> ValidateShadersAsync(Action<string>? log = null, CancellationToken cancellationToken = default) =>
        ShaderIdeWorkspace.ValidateAsync(RequireProject().RootDirectory, log, cancellationToken);
}
