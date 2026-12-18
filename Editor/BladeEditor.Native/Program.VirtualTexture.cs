using BladeEditor.Projects;

namespace BladeEditor;

internal sealed partial class Program
{
    private VirtualTextureImportOptions _vtOptions = VirtualTextureImportOptions.Default;
    private VirtualTextureProjectSettings _vtSettings = new();
    private VirtualTextureImportResult? _vtResult;
    private VirtualTextureDiagnostics? _vtDiagnostics;
    private bool _showVtResidency;
    private string? _vtSource, _vtDestination;
    private ulong _vtImageId, _vtAssetId;
    private uint _vtMip;
    private string _vtStatus = "";
    private CancellationTokenSource? _vtImport;
    private Task? _vtTask;

    private void LoadVirtualTextureSettings(string projectDirectory)
    {
        _vtSource = _vtDestination = null;
        _vtDiagnostics = null;
        _vtResult = null;
        _vtAssetId = 0;
        _vtMip = 0;
        _vtStatus = "";
        string path = ProjectSettingsPath("VirtualTextureImport.json");
        _vtOptions = File.Exists(path)
            ? ProjectFiles.ReadJson<VirtualTextureImportOptions>(path) ?? VirtualTextureImportOptions.Default
            : VirtualTextureImportOptions.Default;
        _vtOptions.Validate();
        _vtSettings = VirtualTextureProjectSettings.Load(projectDirectory);
        if (!_vtSettings.Apply(_native))
            _vtStatus = "The renderer did not accept the virtual texture configuration.";
    }

    private void DrawVirtualTexture(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        fields.Toggle("Residency", () => _showVtResidency, value =>
        {
            _showVtResidency = value;
            _panelScroll.Remove("virtual-texture");
            if (value) QueryVt();
        });
        if (_document.Workspace.Project is not { } project)
            fields.Message("Open a project to work with virtual textures.");
        else if (_showVtResidency)
            DrawVtResidency(fields, project.RootDirectory);
        else
        {
            if (_vtStatus.Length != 0) fields.Message(_vtStatus);
            if (_vtImport is { } importing)
                fields.Button("Cancel", "Cancel Import", importing.Cancel);
            else
            {
                fields.Button("Source", "Choose Source Image…", () =>
                {
                    if (WindowsDialogs.Pick(_window.Handle, "Image Files\0*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff\0\0") is not { } source)
                        return;
                    _vtSource = source;
                    _vtDestination ??= Path.Combine(project.Assets.FolderPath(_packages ? Guid.Empty : _assetFolder),
                        Path.GetFileNameWithoutExtension(source) + VirtualTextureImporter.Extension);
                    _vtResult = null;
                });
                if (_vtSource != null) fields.ReadOnlyText("Source", Path.GetFileName(_vtSource));
                fields.Button("Destination", "Choose Asset Destination…", () =>
                {
                    if (WindowsDialogs.Pick(_window.Handle, "Blade Virtual Texture (*.bevt)\0*.bevt\0\0",
                        _vtDestination == null ? project.Assets.AssetsDirectory : Path.GetDirectoryName(_vtDestination), "bevt", save: true) is not { } path)
                        return;
                    if (!ProjectFiles.Contains(project.Assets.AssetsDirectory, path))
                        throw new IOException("Choose an asset destination inside the project Assets folder.");
                    _vtDestination = path;
                });
                if (_vtDestination != null)
                    fields.ReadOnlyText("Destination", Path.GetRelativePath(project.RootDirectory, _vtDestination));
                fields.Choice("Encoding", Enum.GetValues<VirtualTextureEncoding>(), () => _vtOptions.Encoding,
                    value => _vtOptions = _vtOptions with { Encoding = value });
                fields.Choice("Tile Size", new[] { 4, 8, 16, 32, 64, 128, 256, 512 }, () => _vtOptions.TileSize,
                    value => _vtOptions = _vtOptions with { TileSize = value, Gutter = Math.Min(_vtOptions.Gutter, value / 2) });
                fields.Number("Gutter", () => _vtOptions.Gutter, value =>
                {
                    if (value != Math.Truncate(value) || value < 1 || value > Math.Min(16, _vtOptions.TileSize / 2)) return false;
                    _vtOptions = _vtOptions with { Gutter = (int)value };
                    return true;
                });
                if (!_document.Workspace.IsPlaying && _vtSource is { } source && _vtDestination is { } destination)
                    fields.Button("Import", "Import Virtual Texture", () => BeginVirtualTextureImport(project, source, destination));
            }
            if (_vtResult is { } result)
            {
                fields.ReadOnlyText("Texture", $"{result.Width} × {result.Height}, {result.MipCount} mips");
                fields.ReadOnlyText("Pages", $"{result.PageCount:N0}, {result.FileBytes:N0} bytes");
                fields.ReadOnlyText("Mip Tail", $"Start {result.TailFirstMip}, {result.TailBytes:N0} bytes");
            }
        }
        float next = DrawFieldRows(fields, x, y, width, offset);
        if (!_showVtResidency && _vtResult is { PreviewWidth: > 0, PreviewHeight: > 0 } preview)
        {
            float w = Math.Min(width, preview.PreviewWidth);
            float h = w * preview.PreviewHeight / preview.PreviewWidth;
            if (ClipRow(x, next, ref w, h))
                _window.PaintImage(_vtImageId, x, next, w, h,
                    new VirtualTextureImageSource(preview.PreviewWidth, preview.PreviewHeight, preview.PreviewRgba));
        }
    }

    private void BeginVirtualTextureImport(EditorProject project, string source, string destination)
    {
        if (_vtImport != null) return;
        bool replace = File.Exists(destination);
        if (replace && !WindowsDialogs.Confirm(_window.Handle, $"Reimport '{Path.GetFileName(destination)}' from this image?")) return;
        _vtTask = ImportVirtualTextureAsync(project, source, destination, replace);
    }

    private async Task ImportVirtualTextureAsync(EditorProject project, string source, string destination, bool replace)
    {
        using var job = new CancellationTokenSource();
        _vtImport = job;
        _vtStatus = "Importing virtual texture…";
        _vtResult = null;
        var options = _vtOptions;
        try
        {
            var (id, result) = await Task.Run(() => new AssetCatalog(project.Assets.AssetsDirectory)
                .ImportVirtualTexture(source, destination, options, replace, job.Token), job.Token);
            _vtResult = result;
            _vtImageId = ++_thumbnailId;
            _document.Workspace.RefreshAssets();
            _document.Workspace.Select(id);
            _vtStatus = replace ? "Virtual texture reimported." : "Virtual texture imported.";
            string path = ProjectSettingsPath("VirtualTextureImport.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            ProjectFiles.WriteJson(path, options, overwrite: true);
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { _vtStatus = "Import cancelled."; }
        catch (Exception error) { _vtStatus = error.Message; }
        finally { _vtImport = null; _dirty = true; }
    }

    private void DrawVtResidency(InspectorFields fields, string root)
    {
        var settings = _vtSettings;
        fields.Toggle("Streaming", () => settings.Enabled, enabled => Save(settings with { Enabled = enabled }));
        Edit("Physical Tile Extent", settings.PhysicalExtent, 6, 544, value => settings with { PhysicalExtent = value });
        Edit("Pool Slices", settings.PoolSlices, 1, 2048, value => settings with { PoolSlices = value });
        Edit("Feedback Interval", settings.FeedbackInterval, 1, 60, value => settings with { FeedbackInterval = value });
        Edit("Read Pages per Frame", settings.ReadPages, 0, 2048, value => settings with { ReadPages = value });
        Edit("Read KiB per Frame", settings.ReadKiB, 0, 262144, value => settings with { ReadKiB = value });
        Edit("Upload Pages per Frame", settings.UploadPages, 0, 2048, value => settings with { UploadPages = value });
        Edit("Upload KiB per Frame", settings.UploadKiB, 0, 262144, value => settings with { UploadKiB = value });
        fields.Button("Read Residency", "Refresh Residency", QueryVt);
        if (_vtStatus.Length != 0) fields.Message(_vtStatus);
        if (_vtDiagnostics is not { } stats) return;
        fields.ReadOnlyText("Renderer Path", stats.Path.ToString());
        fields.ReadOnlyText("Pool", $"{stats.ResidentBytes:N0} / {stats.PoolBytes:N0} bytes");
        fields.ReadOnlyText("Pages", $"{stats.ResidentPages:N0} resident ({stats.PinnedPages:N0} pinned), {stats.PendingPages:N0} pending");
        fields.ReadOnlyText("Read / Upload", $"{stats.ReadBytes:N0} / {stats.UploadBytes:N0} bytes");
        fields.ReadOnlyText("GPU Feedback", $"{stats.ReadbackBytes:N0} bytes");
        fields.ReadOnlyText("Evictions", $"{stats.Evictions:N0}");
        fields.ReadOnlyText("Stale work", $"{stats.StaleFeedback:N0} feedback, {stats.StaleReads:N0} reads");
        if (stats.Reason.Length != 0) fields.Message(stats.Reason);
        if (stats.Assets.Length == 0) return;
        var selected = stats.Assets.FirstOrDefault(asset => asset.Id == stats.AssetId);
        fields.Choice("Texture", stats.Assets, () => selected, asset =>
        {
            _vtAssetId = asset.Id;
            _vtMip = 0;
            QueryVt();
        });
        fields.Choice("Mip", Enumerable.Range(0, (int)selected.MipCount).Select(value => (uint)value).ToArray(),
            () => stats.Mip, mip => { _vtAssetId = stats.AssetId; _vtMip = mip; QueryVt(); });
        var (tilesX, tilesY) = selected.Grid(stats.Mip);
        int resident = stats.Pages.Count(page => page.State == VirtualPageState.Resident);
        fields.ReadOnlyText("Selected Mip", $"{resident:N0} / {tilesX * tilesY:N0} resident pages");

        void Save(VirtualTextureProjectSettings value)
        {
            if (_document.Workspace.IsPlaying) throw new InvalidOperationException("Stop Play to change project settings.");
            value.Save(root);
            _vtSettings = value;
            if (value.Apply(_native)) QueryVt();
            else _vtStatus = "The renderer did not accept the virtual texture configuration.";
        }
        void Edit(string label, uint value, uint min, uint max, Func<uint, VirtualTextureProjectSettings> change) =>
            fields.Number(label, () => value, input =>
            {
                if (input != Math.Truncate(input) || input < min || input > max) return false;
                Save(change((uint)input));
                return true;
            });
    }

    private void QueryVt()
    {
        _vtStatus = VirtualTextureDiagnostics.Query(_native, _vtAssetId, _vtMip) ? "Querying residency…" :
            "Virtual texture residency is unavailable on the active renderer.";
    }
}
