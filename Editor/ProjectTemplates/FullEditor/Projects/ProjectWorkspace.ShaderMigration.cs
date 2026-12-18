using System.IO;
using System.Security.Cryptography;
using System.Text;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed record ShaderMigrationResult(int Converted, int Skipped, int Failed, string BackupDirectory);

internal sealed partial class ProjectWorkspace
{
    internal ShaderMigrationResult ConvertLegacyShadersToShaderLab(Action<string>? log = null)
    {
        var project = RequireProject();
        project.Assets.Refresh();
        var result = ShaderAssetMigration.Convert(project.RootDirectory,
            project.Assets.Items.Where(asset => asset.Kind == AssetKind.Shader && !asset.IsBuiltIn), log);
        if (result.Converted > 0) RefreshAssets();
        log?.Invoke($"ShaderLab conversion: {result.Converted} converted, {result.Skipped} already headed, {result.Failed} failed. Backups: {result.BackupDirectory}");
        return result;
    }
}

// Explicit conversion operates only on this project's writable assets. Source
// bytes are backed up before each atomic write; asset metadata and IDs stay put.
internal static class ShaderAssetMigration
{
    internal static ShaderMigrationResult Convert(string projectRoot, IEnumerable<ProjectAsset> assets, Action<string>? log = null)
    {
        string root = Path.GetFullPath(projectRoot);
        string backups = Path.Combine(root, ".blade", "shader-backups");
        int converted = 0, skipped = 0, failed = 0;
        foreach (var asset in assets.ToArray())
        {
            if (asset.IsBuiltIn || asset.Kind != AssetKind.Shader) continue;
            try
            {
                string path = Path.GetFullPath(asset.FullPath);
                if (!ProjectFiles.Contains(Path.Combine(root, "Assets"), path))
                    throw new InvalidOperationException("Shader conversion requires a writable project Assets file.");
                if (ProjectFiles.IsLink(path)) throw new IOException("Linked shader assets cannot be converted.");
                byte[] original = File.ReadAllBytes(path);
                string definition;
                using (var reader = new StreamReader(new MemoryStream(original), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    definition = reader.ReadToEnd();
                if (Shader.IsShaderLabDefinition(definition)) { skipped++; continue; }
                string shaderLab = Shader.Parse(definition, path).ToShaderLab();
                if (!Shader.IsShaderLabDefinition(shaderLab))
                    throw new InvalidDataException("This internal shader marker cannot be exported as a ShaderLab asset.");
                _ = Shader.Parse(shaderLab, path);
                string hash = System.Convert.ToHexString(SHA256.HashData(original));
                string relative = Path.GetRelativePath(root, path);
                string backup = Path.Combine(backups, hash, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                if (File.Exists(backup))
                {
                    if (!File.ReadAllBytes(backup).AsSpan().SequenceEqual(original))
                        throw new IOException("The shader backup already exists with different bytes.");
                }
                else
                {
                    using var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    copy.Write(original);
                }
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
                    throw new IOException("The shader changed while it was being converted; its current contents were retained.");
                ProjectFiles.Write(path, stream =>
                {
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
                    writer.Write(shaderLab);
                }, overwrite: true);
                converted++;
                log?.Invoke($"Converted {relative} to ShaderLab. Backup: {backup}");
            }
            catch (Exception error) when (ProjectFiles.IsOperationError(error))
            {
                failed++;
                log?.Invoke($"Could not convert {asset.RelativePath}: {error.Message}");
            }
        }
        return new(converted, skipped, failed, backups);
    }
}
