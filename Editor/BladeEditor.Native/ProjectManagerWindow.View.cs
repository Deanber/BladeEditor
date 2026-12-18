using BladeEditor.Host;
using BladeEditor.Projects;

namespace BladeEditor;

internal sealed partial class ProjectManagerWindow
{
    private const float RowHeight = 76;
    private const uint Background = 0xff111419, Rail = 0xff161b23, Surface = 0xff1b202a, Hover = 0xff222a36;
    private const uint Border = 0xff333b48, Divider = 0xff282f39, Ink = 0xfff1f5fb, Muted = 0xffabb7c9, Dim = 0xff909db2;
    private const uint Blue = 0xff3479ed, Accent = 0xff78b7ff, Selected = 0xff1c2c43, Gold = 0xffffc773, Error = 0xffff989a;
    private float _listTop, _listBottom, _listLeft, _listRight;
    private sealed record Preview(ulong Id, VirtualTextureImageSource? Pixels, bool Missing, string Version);
    private readonly Dictionary<string, Preview> _projectIcons = new(ProjectFiles.PathComparer);
    private static readonly (uint Tile, uint Cube)[] Palette =
    [
        (0xff203a57, 0xff68baff), (0xff322854, 0xffac93ff), (0xff173e40, 0xff51d5c5),
        (0xff483326, 0xffffb06f), (0xff392c43, 0xffef9cca), (0xff253d34, 0xff7bda9a)
    ];

    private void Draw()
    {
        _dirty = false;
        _hits.Clear();
        _window.Begin(Background);
        float width = _bounds.Width / _bounds.Scale, height = _bounds.Height / _bounds.Scale;
        bool wide = width >= 760 && height >= 415;
        float rail = wide ? Math.Clamp(width * .224f, 202, 248) : 0;
        float margin = wide ? Math.Clamp(width * .036f, 24, 56) : 16;
        if (width < 340 || height < 345)
            Text(16, 15, width - 32, 28, "Enlarge the window to manage projects.", Muted);
        else
        {
            if (wide) DrawSidebar(rail, height);
            if (_creating) DrawCreate(rail + margin, width - margin, height);
            else DrawProjects(rail + margin, width - margin, height, wide);
            if (_menu != Menu.None) DrawMenu(width, height);
        }
        _window.Commit(_worker, _binding, 0, 0, 0, 0, 0, 0, false);
    }

    private void DrawSidebar(float width, float height)
    {
        _window.Paint(0, 0, width, height, Rail);
        _window.Paint(width - 1, 0, 1, height, Divider);
        Icon(Glyph.Logo, 16, 26, 44);
        Text(69, 25, width - 75, 26, "BladeEngine", Ink, 15, true);
        Text(70, 50, width - 76, 18, "Project Manager", Muted, 9.8f);
        Text(25, 106, width - 42, 20, "LIBRARY", Dim, 8.7f, true);
        Tab(135, false, "All projects", Glyph.Library, _table.Projects.Count);
        Tab(181, true, "Favorites", Glyph.Star, _table.Projects.Count(p => p.Favorite));

        float bottom = height - 90;
        if (bottom > 306)
        {
            _window.SetClip(0, 224, width - 1, bottom - 224);
            Icon(Glyph.Landscape, 0, bottom - width, width);
            _window.ClearClip();
        }
        _window.Paint(18, bottom, width - 36, 1, Border);
        var folder = new Hit(12, bottom + 13, width - 24, 62, ChangeRoot);
        _hits.Add(folder);
        if (Over(folder)) Box(folder.X, folder.Y, folder.Width, folder.Height, 8, Hover);
        Icon(Glyph.Folder, 24, bottom + 23, 17, Muted);
        Text(49, bottom + 19, width - 84, 24, "Project folder", Ink, 10.4f, true);
        Icon(Glyph.Edit, width - 39, bottom + 24, 15, Accent);
        Text(24, bottom + 44, width - 42, 21, _table.Root, Muted, 9.6f);

        void Tab(float y, bool favorite, string title, Glyph glyph, int count)
        {
            bool active = !_creating && _favorites == favorite;
            var hit = new Hit(13, y, width - 26, 40, () => ShowLibrary(favorite));
            _hits.Add(hit);
            if (active || Over(hit)) Box(hit.X, y, hit.Width, 40, 8, active ? Selected : Hover);
            Icon(glyph, 26, y + 11, 18, active ? Accent : Muted);
            Text(55, y, width - 104, 40, title, active ? Accent : Ink, 10.8f, active);
            Center(width - 50, y, 28, 40, count.ToString(), active ? Accent : Muted, 10);
        }
    }

    private void DrawProjects(float left, float right, float height, bool wide)
    {
        float width = right - left;
        bool small = width < 490;
        float top = wide ? 32 : 16;
        if (!small) Text(left, top - 7, width - 286, 50, _favorites ? "Favorites" : "Projects", Ink, 23, true);
        float add = small ? left : right - 290;
        Button(add, top, small ? width * .5f - 5 : 145, "Add existing", () => ShowMenu(Menu.Add, add + 145, top + 43),
            icon: Glyph.Folder, chevron: true);
        Button(small ? left + width * .5f + 5 : right - 134, top, small ? width * .5f - 5 : 134,
            "New project", BeginCreate, primary: true, icon: Glyph.Plus);

        float tools = top + (wide ? 68 : 52);
        float sortWidth = small ? 40 : 138;
        float searchWidth = width - sortWidth - 10 - (wide ? 0 : 48);
        var search = new Hit(left, tools, searchWidth, 38, () => _searching = true);
        _hits.Add(search);
        Field(left, tools, searchWidth, 38, _query, "Search projects", _searching, true);
        if (_query.Length > 0)
            IconButton(left + searchWidth - 35, tools + 3, Glyph.Close, ClearSearch);
        else if (!_searching && searchWidth >= 226)
            Text(left + searchWidth - 53, tools, 49, 38, "Ctrl F", Dim, 9);
        Button(right - sortWidth, tools, sortWidth, small ? "" : _byName ? "Name" : "Last opened",
            () => ShowMenu(Menu.Sort, right, tools + 43), chevron: true);
        if (!wide) IconButton(right - sortWidth - 41, tools + 3, _favorites ? Glyph.Favorite : Glyph.Star,
            () => ShowLibrary(!_favorites), _favorites ? Gold : Muted);

        _listLeft = left;
        _listRight = right;
        _listTop = tools + (wide ? 93 : 80);
        _listBottom = height - (wide ? 84 : 76);
        DrawProjectList(left, right);

        float bottom = height - (wide ? 63 : 57);
        _window.Paint(left, _listBottom + 4, width, 1, Divider);
        string status = _scan != null ? "Finding projects…" : _status;
        if (!wide)
        {
            if (status.Length == 0)
                Button(left, bottom, Math.Min(width - 157, 150), "Change folder", ChangeRoot, icon: Glyph.Folder);
            else
            {
                IconButton(left, bottom + 3, Glyph.Folder, ChangeRoot);
                Text(left + 36, bottom, width - 194, 38, status, _hasError ? Error : Muted, 10);
            }
        }
        else if (status.Length > 0)
            Text(left, bottom, width - 165, 38, status, _hasError ? Error : Muted, 10);
        else
            Text(left, bottom, width - 165, 38, "Drop project files or folders here to add them", Dim, 9.8f);
        Button(right - 147, bottom, 147, "Open project", OpenSelected, primary: true, enabled: _selected != null, icon: Glyph.Open);
    }

    private void DrawProjectList(float left, float right)
    {
        float width = right - left, height = _listBottom - _listTop;
        bool showTime = width >= 475, showVersion = width >= 662;
        float timeX = right - 197, versionX = timeX - 93;
        float titleEnd = showVersion ? versionX : showTime ? timeX : right - 77;
        Text(left + 14, _listTop - 34, 160, 27, "PROJECT", Dim, 8.8f, true);
        if (showVersion) Text(versionX, _listTop - 34, 85, 27, "VERSION", Dim, 8.8f, true);
        if (showTime) Text(timeX, _listTop - 34, 115, 27, "LAST OPENED", Dim, 8.8f, true);
        _window.Paint(left, _listTop - 3, width, 1, Divider);
        _visibleRows = Math.Max(1, (int)(height / RowHeight));
        _offset = Math.Clamp(_offset, 0, Math.Max(0, _projects.Length - _visibleRows));
        if (_projects.Length == 0)
        {
            bool searching = _query.Length > 0;
            string message = _scan != null ? "Finding projects…" : searching ? "No matching projects" :
                _favorites ? "No favorites yet" : "No projects yet";
            float center = _listTop + height / 2;
            if (height > 123) Icon(searching ? Glyph.Search : _favorites ? Glyph.Star : Glyph.Folder, left + width / 2 - 17, center - 55, 34, Accent);
            Center(left, center - 14, width, 28, message, Ink, 13, true);
            if (_scan == null) Center(left, center + 13, width, 23, searching ? "Try a different name or path." :
                _favorites ? "Click the star next to a project." : "Create a project or add an existing one.", Muted, 10);
            return;
        }

        float y = _listTop;
        foreach (var entry in _projects.Skip(_offset).Take(_visibleRows))
        {
            float row = Math.Min(RowHeight, height);
            var hit = new Hit(left, y, width, row, () => Select(entry), () => OpenManifest(entry.ManifestPath));
            _hits.Add(hit);
            bool selected = entry == _selected;
            if (selected || Over(hit))
                Box(left, y + 2, width, row - 4, 8, selected ? Selected : Hover);
            else _window.Paint(left, y + row - 1, width, 1, Divider);
            if (selected) Box(left, y + 17, 3, row - 34, 1.5f, Accent);
            if (!_projectIcons.TryGetValue(entry.ManifestPath, out var preview))
                _projectIcons[entry.ManifestPath] = preview = ReadPreview(entry);
            float mid = y + row * .5f;
            float textX = left + 72;
            var (tile, cube) = Palette[entry.Name.Aggregate(2166136261u,
                (hash, ch) => unchecked((hash ^ ch) * 16777619)) % Palette.Length];
            Box(left + 14, mid - 22, 44, 44, 10, preview.Pixels == null ? tile : Surface);
            if (preview.Pixels != null)
                _window.PaintImage(preview.Id, left + 17, mid - 19, 38, 38, preview.Pixels);
            else Icon(Glyph.Cube, left + 22, mid - 14, 28, cube);
            Text(textX, mid - 22, titleEnd - textX - 12, 24, entry.Name, Ink, 12.2f, true);
            Text(textX, mid + 2, titleEnd - textX - 12, 20, preview.Missing ? "Missing  ·  " + entry.DirectoryPath :
                entry.DirectoryPath, preview.Missing ? Error : Muted, 9.7f);
            if (showVersion) Text(versionX, mid - 12, 87, 24, preview.Version, Muted, 10);
            if (showTime) Text(timeX, mid - 12, 111, 24, OpenedText(entry.LastOpenedUtc), Muted, 10);
            IconButton(right - 76, mid - 16, entry.Favorite ? Glyph.Favorite : Glyph.Star, () => Favorite(entry), entry.Favorite ? Gold : Muted);
            float anchor = mid + 17;
            IconButton(right - 39, mid - 16, Glyph.More, () => { Select(entry); ShowMenu(Menu.Project, right, anchor); });
            y += row;
        }
        if (_projects.Length > _visibleRows)
        {
            float thumb = Math.Max(16, height * _visibleRows / _projects.Length);
            float y0 = _listTop + (height - thumb) * _offset / (_projects.Length - _visibleRows);
            Box(right + 6, y0, 4, thumb, 2, Border);
        }
    }

    private static string OpenedText(DateTimeOffset? date)
    {
        if (date == null) return "No history";
        var elapsed = DateTimeOffset.UtcNow - date.Value;
        if (elapsed.TotalMinutes < 1) return "Just now";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes} min ago";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours} h ago";
        return date.Value.LocalDateTime.ToString("yyyy-MM-dd");
    }

    private Preview ReadPreview(EditorProjectEntry entry)
    {
        if (!File.Exists(entry.ManifestPath)) return new(0, null, true, "—");
        var settings = ReadSettings(entry.DirectoryPath);
        return new(++_imageId, ProjectIcon(entry.DirectoryPath, settings), false,
            ProjectSettings.ValidVersion(settings.Version) ? settings.Version : "—");
    }

    internal sealed record PlayerPreview(bool UsePlayerIcon = false, string Version = "1.0.0");

    private static PlayerPreview ReadSettings(string root)
    {
        try
        {
            PlayerBranding.CheckFolders(root);
            string path = Path.Combine(root, "ProjectSettings", "Editor.json");
            if (File.Exists(path) && !ProjectFiles.IsLink(path))
                return ProjectFiles.ReadJson<PlayerPreview>(path) ?? new();
        }
        catch (Exception error) when (IsProjectError(error)) { }
        return new();
    }

    internal static VirtualTextureImageSource? ProjectIcon(string root, PlayerPreview? settings = null)
    {
        try
        {
            if (!(settings ?? ReadSettings(root)).UsePlayerIcon) return null;
            string path = PlayerBranding.ImagePath(root, true);
            if (!File.Exists(path) || ProjectFiles.IsLink(path)) return null;
            return AssetImages.Decode(path, 96, 96 * 96 * 4, still: false);
        }
        catch (Exception error) when (IsProjectError(error)) { return null; }
    }

    private void DrawMenu(float width, float height)
    {
        // Consume outside clicks while the menu is open, including clicks over other rows.
        _hits.Clear();
        float w = 205, h = _menu == Menu.Project ? 120 : 84;
        float x = Math.Clamp(_menuRight - w, 8, width - w - 8), y = Math.Min(_menuY, height - h - 8);
        if (_menu == Menu.Project && y < _menuY) y = _menuY - h - 34;
        Box(x - 3, y + 3, w + 6, h + 4, 12, 0x55000000);
        Box(x, y, w, h, 10, Border);
        Box(x + 1, y + 1, w - 2, h - 2, 9, Surface);
        if (_menu == Menu.Add)
        {
            Item(0, "Project file…", AddFile, Glyph.File);
            Item(1, "Project folder…", AddFolder, Glyph.Folder);
        }
        else if (_menu == Menu.Sort)
        {
            Item(0, "Last opened", () => { _byName = false; Filter(); }, _byName ? null : Glyph.Check);
            Item(1, "Name", () => { _byName = true; Filter(); }, _byName ? Glyph.Check : null);
        }
        else if (_selected is { } entry)
        {
            Item(0, "Open project", OpenSelected, Glyph.Open);
            Item(1, "Show in Explorer", RevealProject, Glyph.Folder);
            Item(2, "Remove from list", () => Remove(entry), Glyph.Remove, Error);
        }

        void Item(int slot, string title, Action click, Glyph? icon, uint color = Ink)
        {
            var hit = new Hit(x + 6, y + 6 + slot * 36, w - 12, 36, click);
            _hits.Add(hit);
            if (hit.Contains(_pointerX, _pointerY)) Box(hit.X, hit.Y, hit.Width, hit.Height, 6, Border);
            if (icon != null) Icon(icon.Value, hit.X + 9, hit.Y + 9, 18, color);
            Text(hit.X + 38, hit.Y, hit.Width - 42, 36, title, color, 10.4f);
        }
    }

    private void DrawCreate(float left, float right, float height)
    {
        float width = Math.Min(right - left, 625);
        left += (right - left - width) / 2;
        float top = Math.Clamp((height - 363) / 2, 12, 100);
        bool tall = height >= 435;
        Text(left, top, width, 44, "New project", Ink, 23, true);
        float field = top + (tall ? 85 : 55);
        Text(left, field, width, 22, "Project name", Ink, 10.8f, true);
        Field(left, field + 30, width, 41, _newName, "Enter a name", true);
        Text(left, field + 91, width, 22, "Location", Ink, 10.8f, true);
        Box(left, field + 122, width - 112, 38, 7, Surface);
        Text(left + 13, field + 122, width - 132, 38, _newRoot, Ink, 10.5f);
        Button(left + width - 102, field + 122, 102, "Browse", ChooseNewRoot, icon: Glyph.Folder);
        Text(left, field + 171, width, 25, _hasError ? _status :
            _newName.Length > 0 ? Path.Join(_newRoot, _newName) : "A new folder will be created here.", _hasError ? Error : Muted, 10);
        float actions = field + (tall ? 231 : 205);
        Button(left + width - 269, actions, 90, "Cancel", CancelCreate);
        Button(left + width - 168, actions, 168, "Create and open", CreateProject,
            primary: true, enabled: !string.IsNullOrWhiteSpace(_newName), icon: Glyph.Open);
    }

    private void Field(float x, float y, float width, float height, string value, string placeholder, bool focus, bool search = false)
    {
        Box(x, y, width, height, 7, focus ? Accent : Border);
        Box(x + 1, y + 1, width - 2, height - 2, 6, Surface);
        if (search) Icon(Glyph.Search, x + 12, y + 10, 18, Muted);
        float left = x + (search ? 39 : 12), available = x + width - left - (search ? 39 : 12);
        float measured = _window.MeasureTextWidth(value, 10.6f);
        if (focus && _selectAll && value.Length > 0)
            Box(left, y + 7, Math.Min(measured, available), height - 14, 2, Blue);
        if (focus && (!_selectAll || value.Length == 0))
            _window.Paint(left + Math.Min(measured, available), y + 10, 1, height - 20, Accent);
        float overflow = Math.Max(0, measured - available);
        _window.SetClip(left, y, available + 2, height);
        Text(left - overflow, y, available + overflow + 2, height, value.Length == 0 ? placeholder : value,
            value.Length == 0 ? Dim : Ink, 10.6f);
        _window.ClearClip();
    }

    private void Button(float x, float y, float width, string label, Action click,
        bool primary = false, bool enabled = true, Glyph? icon = null, bool chevron = false)
    {
        const float height = 38;
        var hit = new Hit(x, y, width, height, click);
        if (enabled) _hits.Add(hit);
        bool hover = enabled && Over(hit);
        if (primary) Box(x, y, width, height, 8, !enabled ? Hover : hover ? 0xff498cff : Blue);
        else
        {
            Box(x, y, width, height, 8, hover ? Dim : Border);
            Box(x + 1, y + 1, width - 2, height - 2, 7, hover ? Hover : Surface);
        }
        uint color = !enabled ? Dim : primary ? 0xffffffff : Ink;
        float start = x + (icon != null ? 24 : 0), end = x + width - (chevron ? 18 : 0);
        float natural = _window.MeasureTextWidth(label, 10.4f, 600);
        float text = start + Math.Max(5, (end - start - natural) / 2);
        if (icon != null) Icon(icon.Value, text - 24, y + 10, 18, color);
        Text(text, y, end - text - 4, height, label, color, 10.4f, true);
        if (chevron) Icon(Glyph.Down, x + width - (label.Length == 0 ? 28 : 24), y + 11, 16, Muted);
    }

    private void IconButton(float x, float y, Glyph glyph, Action action, uint color = Muted)
    {
        var hit = new Hit(x, y, 32, 32, action);
        _hits.Add(hit);
        if (Over(hit)) Box(x, y, 32, 32, 6, Border);
        Icon(glyph, x + 7, y + 7, 18, color);
    }

    private bool Over(Hit hit) => _menu == Menu.None && hit.Contains(_pointerX, _pointerY);

    private void Box(float x, float y, float width, float height, float radius, uint color) =>
        _window.PaintRounded(x, y, width, height, radius, color);

    private void Text(float x, float y, float width, float height, string value, uint color, float font = EditorUI.Theme.Body, bool bold = false)
    {
        if (width > 0 && value.Length != 0)
            _window.PaintText(x, y, width, height, color, value, font, bold ? 600 : 400);
    }

    private void Center(float x, float y, float width, float height, string value, uint color, float font, bool bold = false)
    {
        float natural = _window.MeasureTextWidth(value, font, bold ? 600 : 400);
        float inset = Math.Max(0, (width - natural) / 2);
        Text(x + inset, y, width - inset, height, value, color, font, bold);
    }
}
