using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BladeEditor.Projects;

/// <summary>Create-menu templates are editor resources, separate from the package asset catalog.</summary>
internal static class AssetTemplates
{
    internal static ProjectAsset Require(string name, string? editorDirectory = null)
    {
        ProjectFiles.ValidateName(name);
        editorDirectory ??= AppContext.BaseDirectory;
        string path = Path.Combine(editorDirectory, "ProjectTemplates", "AssetTemplates", name);
        // Existing installations may still carry the previous template location.
        if (!File.Exists(path)) path = Path.Combine(editorDirectory, "Packages", "dev.blade.core", "Templates", name);
        if (!File.Exists(path) || ProjectFiles.IsLink(path)) throw new FileNotFoundException($"The asset template '{name}' is unavailable.", path);
        string relative = "ProjectTemplates/AssetTemplates/" + name;
        Guid id = new(SHA256.HashData(Encoding.UTF8.GetBytes(relative.ToUpperInvariant())).AsSpan(0, 16));
        return new(id, Guid.Empty, name, path, relative, AssetKind.Other, new FileInfo(path).Length) { IsBuiltIn = true };
    }
}
