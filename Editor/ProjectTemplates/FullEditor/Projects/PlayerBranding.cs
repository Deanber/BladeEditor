using System.Drawing;
using System.Drawing.Imaging;
using BladeEngine.Packaging;

namespace BladeEditor.Projects;

// Keep the originals out of the asset catalog and generated Player project.
internal sealed class PlayerBranding
{
    internal PlayerMetadata Metadata { get; }
    internal byte[]? Icon { get; }
    internal byte[] Logo { get; } = [];

    internal PlayerBranding(string root, string projectName, ProjectSettings settings)
    {
        if (settings.UsePlayerIcon) Icon = Read(root, icon: true);
        if (settings.ShowStartupLogo) Logo = Read(root, icon: false);
        Metadata = new(settings.DisplayName(projectName), settings.CompanyName, settings.Version,
            settings.ProductName.Length != 0, Icon != null, Logo.Length, (int)Math.Round(settings.StartupLogoSeconds * 1000));
    }

    internal static string ImagePath(string root, bool icon) =>
        Path.Combine(root, "ProjectSettings", "Branding", icon ? "PlayerIcon.ico" : "StartupLogo.png");

    internal static void Import(string root, string source, bool icon)
    {
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (icon ? extension != ".ico" : extension is not (".png" or ".jpg" or ".jpeg"))
            throw new InvalidDataException(icon ? "Choose a Windows .ico file." : "Choose a PNG or JPEG image.");
        var bytes = Load(source, icon, importing: true);
        var destination = ImagePath(root, icon);
        CheckFolders(root);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        ProjectFiles.Write(destination, stream => stream.Write(bytes), overwrite: true);
    }

    internal static void CheckFolders(string root)
    {
        string settings = Path.Combine(root, "ProjectSettings");
        foreach (string path in new[] { settings, Path.Combine(settings, "Branding") })
            if (Directory.Exists(path) && ProjectFiles.IsLink(path))
                throw new IOException("Player images cannot be stored in linked folders.");
    }

    private static byte[] Read(string root, bool icon)
    {
        CheckFolders(root);
        string path = ImagePath(root, icon);
        if (!File.Exists(path) || ProjectFiles.IsLink(path))
            throw new InvalidDataException($"Missing or linked {Path.GetFileName(path)}. Select it again in Player Settings.");
        return Load(path, icon, importing: false);
    }

    private static byte[] Load(string path, bool icon, bool importing)
    {
        using var input = ProjectFiles.OpenRead(path);
        if (input.Length is <= 0 or > PlayerMetadata.MaxImageBytes)
            throw new InvalidDataException("Player images must be between 1 byte and 16 MB.");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        using var data = new MemoryStream(bytes, writable: false);
        try
        {
            if (icon)
            {
                PlayerResources.ValidateIcon(bytes);
                using var preview = new Icon(data);
                using var bitmap = preview.ToBitmap();
                return bytes;
            }
            using var image = Image.FromStream(data, useEmbeddedColorManagement: false, validateImageData: false);
            if (image.Width > 4096 || image.Height > 4096 ||
                image.RawFormat.Guid != ImageFormat.Png.Guid && !(importing && image.RawFormat.Guid == ImageFormat.Jpeg.Guid))
                throw new InvalidDataException("Choose a PNG or JPEG startup logo up to 4096 × 4096 pixels.");
            using var decoded = new Bitmap(image);
            if (!importing) return bytes;
            using var png = new MemoryStream();
            decoded.Save(png, ImageFormat.Png);
            if (png.Length > PlayerMetadata.MaxImageBytes)
                throw new InvalidDataException("The startup logo exceeds 16 MB after PNG conversion.");
            return png.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            throw new InvalidDataException($"Cannot read Player image '{Path.GetFileName(path)}'.", ex);
        }
    }
}
