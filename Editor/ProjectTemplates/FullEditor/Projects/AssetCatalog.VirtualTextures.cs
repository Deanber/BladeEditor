using System.IO;
using System.Threading;

namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    internal (Guid Id, VirtualTextureImportResult Result) ImportVirtualTexture(string source, string destination,
        VirtualTextureImportOptions options, bool replace, CancellationToken cancellation)
    {
        RequireWritable();
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        ValidateAssetPath(destination);
        ProjectFiles.ValidateName(Path.GetFileName(destination));
        if (!string.Equals(Path.GetExtension(destination), VirtualTextureImporter.Extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Virtual textures must use {VirtualTextureImporter.Extension}.");
        if (ProjectFiles.PathComparer.Equals(source, destination))
            throw new ArgumentException("Select an image source distinct from the virtual texture destination.");
        options.Validate();

        Guid id = Guid.Empty;
        if (replace)
            id = ReadOrCreateId(destination);
        else
            RequireFree(destination);

        var image = VirtualTextureImageSource.Decode(source, cancellation);
        string temporary = ProjectFiles.TemporaryPath(Path.GetDirectoryName(destination)!);
        try
        {
            VirtualTextureImportResult result;
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                result = VirtualTextureImporter.Write(output, image.Width, image.Height, image.Rgba, options, cancellation);
                output.Flush(flushToDisk: true);
            }
            cancellation.ThrowIfCancellationRequested();
            ValidateAssetPath(destination);
            if (replace)
            {
                if (ReadOrCreateId(destination) != id)
                    throw new IOException("The virtual texture was replaced during import. Select it again to reimport.");
                File.Replace(temporary, destination, destinationBackupFileName: null);
            }
            else
            {
                RequireFree(destination);
                File.Move(temporary, destination, overwrite: false);
                id = RegisterNew(destination, directory: false);
            }
            return (id, result);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
