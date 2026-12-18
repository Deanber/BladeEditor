using System.IO;

namespace BladeEditor;

/// <summary>Seeds editable project-owned native Player sources without replacing user files.</summary>
internal static class ProjectPlayerGenerator
{
    private const string ResourcePrefix = "BladeEditor.ProjectTemplates.Player.";
    private static readonly string[] TemplateNames =
        ["main.cpp", "PlayerHost.h", "PlayerHost.win.cpp", "PlayerHost.linux.cpp", "CookedMaterialTextures.h", "CMakeLists.txt", "DeployAssets.cmake", "README.md"];

    internal static void CreateFromManifest(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        string projectRoot = Path.GetDirectoryName(Path.GetFullPath(manifestPath))
            ?? throw new ArgumentException("The project manifest requires a parent directory.", nameof(manifestPath));

        // A packaging error must be detected before creating any project files.
        var templates = ReadTemplates();
        if (!Directory.Exists(projectRoot))
            throw new DirectoryNotFoundException($"The project directory does not exist: {projectRoot}");

        string playerDirectory = Path.Combine(projectRoot, "Player");
        RefuseLinkedDirectory(playerDirectory);
        Directory.CreateDirectory(playerDirectory);
        RefuseLinkedDirectory(playerDirectory);

        foreach (var (name, contents) in templates)
        {
            string destination = Path.Combine(playerDirectory, name);
            if (File.Exists(destination))
                continue;

            // Publish a complete file atomically; a competing creator or edited file always wins.
            string temporary = Path.Combine(playerDirectory, $".blade-player-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(contents);
                try
                {
                    File.Move(temporary, destination, overwrite: false);
                }
                catch (IOException) when (File.Exists(destination))
                {
                    // Never overwrite a source file that appeared while the template was copied.
                }
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }

    private static (string Name, byte[] Contents)[] ReadTemplates()
    {
        var templates = new (string Name, byte[] Contents)[TemplateNames.Length];
        for (int index = 0; index < TemplateNames.Length; index++)
        {
            string name = TemplateNames[index];
            string file = Path.Combine(AppContext.BaseDirectory, "ProjectTemplates", "Player", name);
            using var source = File.Exists(file) ? ProjectFilesOpen(file) : typeof(ProjectPlayerGenerator).Assembly.GetManifestResourceStream(ResourcePrefix + name)
                ?? throw new InvalidOperationException($"The Player template is unavailable: {name}");
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            templates[index] = (name, buffer.ToArray());
        }
        return templates;
    }

    private static Stream ProjectFilesOpen(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    private static void RefuseLinkedDirectory(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"The Player directory must not be a symbolic link or junction: {path}");
        if ((attributes & FileAttributes.Directory) == 0)
            throw new IOException($"A file already occupies the Player directory: {path}");
    }
}
