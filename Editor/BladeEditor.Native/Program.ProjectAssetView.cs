using BladeEditor.EditorUI;
using BladeEditor.Projects;

namespace BladeEditor;

internal sealed partial class Program
{
    private const float ProjectListRowHeight = 21, ProjectTileWidth = 72, ProjectTileMargin = 2;
    private const float ProjectPreviewHeight = 48, ProjectTileTextHeight = 17;
    private const float ProjectTileRowHeight = ProjectPreviewHeight + ProjectTileTextHeight + 2 + ProjectTileMargin * 2;
    private const float ProjectTileStride = ProjectTileWidth + ProjectTileMargin * 2;
    private const uint ProjectTileBackground = 0xff262d37;
    private const int ProjectThumbnailMaxPixels = 160, ProjectThumbnailCacheCapacity = 2048;
    private const int ProjectThumbnailCacheBytes = 48 * 1024 * 1024;
    private bool _projectGrid;
    private Guid? _projectScrollIntoView;
    private readonly Dictionary<string, ProjectImage> _projectIcons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProjectImage?> _projectThumbnails = new(ProjectFiles.PathComparer);
    private readonly Queue<string> _thumbnailOrder = new();
    private int _projectThumbnailPixels = ProjectThumbnailMaxPixels, _projectThumbnailBytes;
    private sealed record ProjectImage(ulong Id, VirtualTextureImageSource Pixels);

    private float DrawProjectAssetToolbar(DockRect content, AssetCatalog? catalog)
    {
        const float rowHeight = 26, buttonHeight = 22, spacing = 4;
        float left = content.X + 5, right = content.Right - 5;
        float x = left, y = content.Y;
        StartRow();
        var workspace = _document.Workspace;
        if (!_packages && !workspace.IsPlaying && catalog != null)
        {
            DrawTool(Place(71), "Create", () => OpenDockPanel("create-assets"), dropdown: true);
            Tool("Import…", 67, ImportProjectAsset);
            Tool("New Folder", 86, () => EditText("Folder name", "New Folder",
                name => { catalog.CreateFolder(_assetFolder, name); workspace.RefreshAssets(); }));
        }
        Tool(_assetSearch.Length == 0 ? "Search assets" : _assetSearch, 112,
            () => EditText("Search assets", _assetSearch, value =>
            {
                _assetSearch = value;
                _panelScroll.Remove("project");
            }, selectAll: true));
        Tool("↻", 24, workspace.RefreshAssets);

        const float toggleGroupWidth = 70, toggleGap = 2;
        var group = Place(toggleGroupWidth);
        float toggleWidth = (group.W - toggleGap) / 2;
        _projectListToggle = group with { W = toggleWidth };
        _projectGridToggle = group with { X = group.X + toggleWidth + toggleGap, W = toggleWidth };
        DrawTool(_projectListToggle, "List", () => SetProjectGrid(false), !_projectGrid, centered: true);
        DrawTool(_projectGridToggle, "Grid", () => SetProjectGrid(true), _projectGrid, centered: true);

        float bottom = y + rowHeight;
        if (bottom <= content.Bottom)
            Fill(content.X, bottom - 1, content.W, 1, Theme.Divider);
        return bottom;

        void StartRow()
        {
            Fill(content.X, y, content.W, Math.Clamp(content.Bottom - y, 0, rowHeight), Theme.Control);
        }

        DockRect Place(float width)
        {
            width = Math.Min(width, Math.Max(0, right - left));
            if (x > left && x + width > right)
            {
                x = left;
                y += rowHeight;
                StartRow();
            }
            var bounds = new DockRect(x, y + 2, width, buttonHeight);
            x += width + spacing;
            return bounds;
        }

        void Tool(string label, float width, Action action) => DrawTool(Place(width), label, action);

        void DrawTool(DockRect bounds, string label, Action action, bool selected = false, bool centered = false, bool dropdown = false)
        {
            if (bounds.IsEmpty || bounds.Bottom > content.Bottom) return;
            DrawBox(bounds, selected ? 0xff85bdf5 : Theme.Control, selected ? 0xff85bdf5 : Theme.Divider);
            float padding = centered ? Math.Max(3, (bounds.W - _window.MeasureTextWidth(label, Theme.Font)) / 2) : 6;
            Text(bounds.X + padding, bounds.Y, bounds.W - padding - (dropdown ? 17 : 3), bounds.H, label,
                selected ? 0xff101923 : Ink, Theme.Font);
            if (dropdown) DrawDisclosureTriangle(new(bounds.Right - 18, bounds.Y, 16, bounds.H), down: true, Ink);
            _hit.Add((bounds.X, bounds.Y, bounds.W, bounds.H, action));
            _buttonCursorBounds.Add(bounds);
        }
    }

    private void SetProjectGrid(bool grid)
    {
        if (_projectGrid == grid) return;
        _projectGrid = grid;
        _projectScrollIntoView = _document.Workspace.Selection?.Id;
        _panelScroll.Remove("project");
        _dirty = true;
    }

    private void DrawProjectAssetView(ProjectAsset[] assets, DockRect bounds, int offset)
    {
        _projectResults = bounds;
        if (bounds.IsEmpty) return;
        float rowHeight = _projectGrid ? ProjectTileRowHeight : ProjectListRowHeight;
        int columns = _projectGrid ? Math.Max(1, (int)(bounds.W / ProjectTileStride)) : 1;
        int visibleRows = Math.Max(1, (int)(bounds.H / rowHeight));
        if (_projectGrid)
        {
            int slots = Math.Max(1, Math.Min(assets.Length, columns * (visibleRows + 2)));
            int budget = (int)MathF.Sqrt((32 * 1024 * 1024) / (4f * slots));
            int displayed = (int)MathF.Ceiling((ProjectTileWidth - 2) * _bounds.Scale);
            int pixels = Math.Clamp(Math.Min(budget, displayed), 1, ProjectThumbnailMaxPixels);
            if (_projectThumbnailPixels != pixels)
            {
                _projectThumbnailPixels = pixels;
                InvalidateProjectThumbnails();
            }
        }
        int totalRows = (assets.Length + columns - 1) / columns;
        if (_projectScrollIntoView is { } id)
        {
            int index = Array.FindIndex(assets, asset => asset.Id == id);
            if (index >= 0)
            {
                int row = index / columns;
                if (_projectGrid)
                {
                    int start = (int)(row * rowHeight);
                    int last = Math.Min(start, (int)MathF.Ceiling(start + rowHeight - bounds.H));
                    offset = Math.Clamp(offset, Math.Max(0, last), start);
                }
                else offset = Math.Clamp(offset, Math.Max(0, row - visibleRows + 1), row);
            }
            _projectScrollIntoView = null;
        }
        int maxOffset = _projectGrid ? (int)MathF.Ceiling(totalRows * rowHeight - bounds.H) : totalRows - visibleRows;
        _panelScroll["project"] = offset = Math.Clamp(offset, 0, Math.Max(0, maxOffset));
        if (assets.Length == 0)
        {
            Text(bounds.X + 4, bounds.Y, bounds.W - 4, Math.Min(ProjectListRowHeight, bounds.H),
                _assetSearch.Length == 0 ? "This folder is empty" : "No matching assets", Secondary, Theme.Font);
            return;
        }
        Guid? selected = _document.Workspace.Selection?.Id;
        float scrollPixels = _projectGrid ? offset : offset * rowHeight;
        int first = (int)(scrollPixels / rowHeight) * columns;
        _window.SetClip(bounds.X, bounds.Y, bounds.W, bounds.H);
        try
        {
            for (int index = first; index < assets.Length; ++index)
            {
                float y = bounds.Y + index / columns * rowHeight - scrollPixels;
                if (y >= bounds.Bottom) break;
                var asset = assets[index];
                var cell = _projectGrid ? new DockRect(bounds.X + index % columns * ProjectTileStride, y,
                    Math.Min(ProjectTileStride, bounds.W), rowHeight) : new DockRect(bounds.X, y, bounds.W, rowHeight);
                float top = Math.Max(y, bounds.Y);
                var hit = cell with { Y = top, H = Math.Min(cell.Bottom, bounds.Bottom) - top };
                bool hovered = !MenuOpen && _edit == null && _cursorPoint is { } point &&
                    hit.Contains(point.X, point.Y) && IsProjectPanelAt(point.X, point.Y);
                if (asset.Id == selected || hovered)
                    Fill(hit.X, hit.Y, hit.W, hit.H, asset.Id == selected ? Theme.Selected : Theme.Hover);
                if (_projectGrid) DrawProjectAssetTile(asset, cell);
                else DrawProjectAssetListRow(asset, cell);
                _projectHits.Add(new(hit, asset.Id, Breadcrumb: false, Packages: asset.IsBuiltIn));
            }
        }
        finally { _window.ClearClip(); }
    }

    private Guid? ProjectAssetUnderPointer((float X, float Y)? position)
    {
        if (position is not { } point || MenuOpen || _edit != null || !IsProjectPanelAt(point.X, point.Y))
            return null;
        var hit = _projectHits.FindLast(item => !item.Breadcrumb && !item.Tree && item.Bounds.Contains(point.X, point.Y));
        return hit.Bounds.IsEmpty ? null : hit.Id;
    }

    private void DrawProjectAssetListRow(ProjectAsset asset, DockRect row)
    {
        float iconHeight = Math.Min(13, row.H);
        DrawProjectImage(ProjectIcon(asset.Kind), new(row.X + 2, row.Y + (row.H - iconHeight) / 2, 13, iconHeight));
        string kind = asset.Kind.ToString();
        float kindWidth = row.W >= 230 ? Math.Min(76, _window.MeasureTextWidth(kind, Theme.Font)) : 0;
        float nameWidth = row.W - 24 - (kindWidth > 0 ? kindWidth + 8 : 0);
        Text(row.X + 20, row.Y, nameWidth, row.H, asset.Name, Ink, Theme.Font);
        if (kindWidth > 0) Text(row.Right - kindWidth - 4, row.Y, kindWidth, row.H, kind, Secondary, Theme.Font);
    }

    private void DrawProjectAssetTile(ProjectAsset asset, DockRect cell)
    {
        var tile = new DockRect(cell.X + ProjectTileMargin, cell.Y + ProjectTileMargin,
            cell.W - ProjectTileMargin * 2, ProjectPreviewHeight);
        if (tile.IsEmpty) return;
        // Round the preview corners with a four-pixel radius.
        Fill(tile.X, tile.Y + 4, tile.W, tile.H - 8, ProjectTileBackground);
        Fill(tile.X + 4, tile.Y, tile.W - 8, tile.H, ProjectTileBackground);
        Fill(tile.X + 2, tile.Y + 1, tile.W - 4, 3, ProjectTileBackground);
        Fill(tile.X + 2, tile.Bottom - 4, tile.W - 4, 3, ProjectTileBackground);
        DrawProjectImage(ProjectIcon(asset.Kind), new(tile.X + (tile.W - 24) / 2, tile.Y + 13, 24, 22));
        if (ProjectThumbnail(asset) is { } image)
            DrawProjectImage(image, new(tile.X + 1, tile.Y + 1, tile.W - 2, tile.H - 2));

        float width = Math.Min(tile.W - 4, _window.MeasureTextWidth(asset.Name, Theme.Font));
        Text(tile.X + (tile.W - width) / 2, tile.Bottom + 2, width, ProjectTileTextHeight, asset.Name, Ink, Theme.Font);
    }

    private void DrawProjectImage(ProjectImage image, DockRect destination)
    {
        var pixels = image.Pixels;
        float scale = Math.Min(destination.W / pixels.Width, destination.H / pixels.Height);
        if (scale <= 0) return;
        float width = pixels.Width * scale, height = pixels.Height * scale;
        _window.PaintImage(image.Id, destination.X + (destination.W - width) / 2,
            destination.Y + (destination.H - height) / 2, width, height, pixels);
    }

    private ProjectImage ProjectIcon(AssetKind kind)
    {
        string name = kind switch
        {
            AssetKind.Folder => "Folder",
            AssetKind.Scene or AssetKind.Model or AssetKind.Prefab => "Scene",
            AssetKind.Image => "Image",
            AssetKind.Audio => "Audio",
            AssetKind.Script or AssetKind.Shader or AssetKind.AssemblyDefinition => "Script",
            AssetKind.Material => "Material",
            _ => "File"
        };
        if (!_projectIcons.TryGetValue(name, out var icon))
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Resources", "ProjectIcons", name + ".png");
            _projectIcons.Add(name, icon = new(++_thumbnailId, AssetImages.Decode(path, 96, 96 * 96 * 4, still: true)));
        }
        return icon;
    }

    private ProjectImage? ProjectThumbnail(ProjectAsset asset)
    {
        // Large images and other assets keep their type icons.
        if (asset.Kind != AssetKind.Image || asset.Size > 48 * 1024 * 1024) return null;
        if (_projectThumbnails.TryGetValue(asset.FullPath, out var cached)) return cached;
        ProjectImage? result = null;
        try
        {
            int maxBytes = _projectThumbnailPixels * _projectThumbnailPixels * 4;
            var pixels = AssetImages.Decode(asset.FullPath, _projectThumbnailPixels, maxBytes, still: false);
            result = new(++_thumbnailId, pixels);
        }
        catch (IOException) { }
        int bytes = result?.Pixels.Rgba.Length ?? 0;
        while (_projectThumbnails.Count == ProjectThumbnailCacheCapacity || _projectThumbnailBytes + bytes > ProjectThumbnailCacheBytes)
        {
            string oldest = _thumbnailOrder.Dequeue();
            _projectThumbnails.Remove(oldest, out var image);
            _projectThumbnailBytes -= image?.Pixels.Rgba.Length ?? 0;
        }
        _projectThumbnails.Add(asset.FullPath, result);
        _thumbnailOrder.Enqueue(asset.FullPath);
        _projectThumbnailBytes += bytes;
        return result;
    }

    private void InvalidateProjectThumbnails()
    {
        _projectThumbnails.Clear();
        _thumbnailOrder.Clear();
        _projectThumbnailBytes = 0;
    }
}
