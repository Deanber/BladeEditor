using System.IO;
using BladeEngine.App;

namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    internal Guid CreatePage(Guid parent, string name)
    {
        RequireWritable();
        ProjectFiles.ValidateName(name);
        string folder = RequireFolder(parent);
        var page = new AppPage
        {
            Title = name,
            Elements = [new(AppPageElementKind.Label, name), new(AppPageElementKind.Button, "Close", "close")]
        };
        string path;
        using (AcquireAssetWriteLock())
            path = ProjectFiles.CreateUnique(folder, name, AppPage.Extension, Exists,
                candidate => ProjectFiles.Write(candidate, page.Save));
        return RegisterNew(path, directory: false);
    }

    internal AppPage LoadPage(Guid id)
    {
        using var input = ProjectFiles.OpenRead(RequirePage(id).FullPath);
        return AppPage.Load(input);
    }

    internal void SavePage(Guid id, AppPage page)
    {
        RequireWritable();
        using var fileLock = AcquireAssetWriteLock();
        ProjectFiles.Write(RequirePage(id).FullPath, page.Save, overwrite: true);
    }

    private ProjectAsset RequirePage(Guid id) => Find(id) is { Kind: AssetKind.Page } page ? page :
        throw new FileNotFoundException($"Page asset '{id}' does not exist.");
}
