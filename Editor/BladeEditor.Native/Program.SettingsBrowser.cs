using BladeEditor.EditorUI;
using BladeEditor.Extensibility;

namespace BladeEditor;

internal sealed partial class Program
{
    private sealed class SettingsBrowser(string panel, SettingsScope scope, string initialPath)
    {
        internal readonly string Panel = panel;
        internal readonly SettingsScope Scope = scope;
        internal string? Path = initialPath;
        internal string Search = "";
        internal int Top, MaxTop;
        internal bool ShowCategories, Reveal, ReadOnly;
        internal readonly HashSet<string> Collapsed = new(StringComparer.Ordinal);
        internal DockRect Navigation, SearchBox, Body;
        internal DockSurface? Surface, NavigationSurface;
        internal SettingsProvider? Active;
        internal IEditorHost? Host;
        internal string? ActivationError;
        internal readonly Dictionary<string, bool> Foldouts = [];
    }

    private readonly SettingsBrowser _projectSettings = new("settings", SettingsScope.Project, "Project/Player");
    private readonly SettingsBrowser _preferences = new("preferences", SettingsScope.User, "Preferences/General");

    private SettingsBrowser BrowserFor(SettingsScope scope) => scope == SettingsScope.Project ? _projectSettings : _preferences;

    private bool IsSettingsPageVisible(string path, SettingsScope scope = SettingsScope.Project)
    {
        var browser = BrowserFor(scope);
        return browser.Path == path && FindDockPanel(browser.Panel)?.Group.SelectedTab == browser.Panel;
    }

    private void ShowSettings(SettingsScope scope, string? path)
    {
        var browser = BrowserFor(scope);
        browser.Search = "";
        SelectSettingsPage(browser, string.IsNullOrWhiteSpace(path) ? browser.Path : path);
        if (FindDockPanel(browser.Panel) != null)
        {
            OpenDockPanel(browser.Panel);
            return;
        }

        // Give a new browser room for both columns. Reopening respects the user's docking layout.
        float scale = _bounds.Scale > 0 ? _bounds.Scale : 1;
        float width = Math.Clamp(_bounds.Width / scale - 56, 540, 880);
        float height = Math.Clamp(_bounds.Height / scale - 56, 380, 680);
        var bounds = FloatingBounds(Math.Max(0, (_bounds.Width / scale - width) / 2),
            Math.Max(0, (_bounds.Height / scale - height) / 2), width, height);
        var floating = new DockFloatingLayout(new DockTree(new DockGroup([browser.Panel])), bounds);
        _dockLayout = _dockLayout with { Floating = [.. _dockLayout.Floating, floating] };
        SaveDockLayout();
    }

    private void SelectSettingsPage(SettingsBrowser browser, string? path)
    {
        if (browser.Path != path)
        {
            ReleaseSettingsPage(browser);
            browser.Path = path;
            _panelScroll.Remove(browser.Panel);
        }
        browser.ShowCategories = false;
        browser.Reveal = true;
        _dirty = true;
    }

    private void ReleaseClosedSettingsPages()
    {
        Check(_projectSettings);
        Check(_preferences);
        void Check(SettingsBrowser browser)
        {
            if (browser.Active == null && browser.NavigationSurface == null) return;
            var dock = FindDockPanel(browser.Panel);
            if (dock?.Group.SelectedTab != browser.Panel) browser.NavigationSurface = null;
            if (browser.Active is { } page && (dock == null ||
                !ReferenceEquals(_editorSettings.Find(browser.Scope, page.settingsPath)?.Provider, page)))
                ReleaseSettingsPage(browser);
        }
    }

    private void ReleaseSettingsPages()
    {
        ReleaseSettingsPage(_projectSettings);
        ReleaseSettingsPage(_preferences);
    }

    private void ReleaseSettingsPage(SettingsBrowser browser)
    {
        if (browser.Active is not { } page) return;
        CancelSettingsInput(browser);
        var host = browser.Host;
        browser.Active = null;
        browser.Host = null;
        browser.ActivationError = null;
        browser.Foldouts.Clear();
        using var context = host == null ? null : EditorContext.Use(host);
        try { page.Deactivate(); }
        catch (Exception error) { Log(error.Message); }
    }

    // An inline editor or an open choice list can otherwise retain a previous module after recompilation.
    private void CancelSettingsInput(SettingsBrowser browser)
    {
        if (browser.Surface is not { } surface) return;
        if (surface.InlineInspectorEdit is { } edit && browser.Body.Contains(edit.X, edit.Y))
        {
            surface.Edit = null;
            surface.InlineInspectorEdit = null;
        }
        if (surface.InspectorSliderDrag is { } drag && browser.Body.Contains(drag.Hit.Bounds.X, drag.Hit.Bounds.Y))
            surface.InspectorSliderDrag = null;
        if (surface.ContextMenu != null && browser.Body.Contains(surface.ContextMenuAnchor.X, surface.ContextMenuAnchor.Y))
        {
            var previous = _surface;
            _surface = surface;
            try { CloseMenus(); }
            finally { _surface = previous; }
        }
        browser.Surface = null;
    }

    private sealed record SettingsRow(string Path, string Label, int Depth, SettingsProvider? Page, bool HasChildren = false);

    private List<SettingsRow> SettingsNavigation(SettingsScope scope, string search)
    {
        var rows = new List<SettingsRow>();
        var groups = new HashSet<string>(StringComparer.Ordinal);
        // Sort by path components so Graphics/… stays adjacent to Graphics, before Graphics APIs.
        foreach (var page in _editorSettings.Providers.Where(page => page.scope == scope)
                     .OrderBy(page => page.settingsPath.Replace('/', '\u0001'), StringComparer.OrdinalIgnoreCase))
        {
            if (search.Length != 0)
            {
                var host = _editorSettings.Find(scope, page.settingsPath)?.Host;
                using var context = host == null ? null : EditorContext.Use(host);
                try { if (!page.HasSearchInterest(search)) continue; }
                catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); continue; }
            }
            string[] parts = page.settingsPath.Split('/');
            int start = parts.Length > 1 && parts[0] is "Project" or "Preferences" or "User" ? 1 : 0;
            for (int i = start; i < parts.Length - 1; ++i)
            {
                string group = string.Join('/', parts, 0, i + 1);
                if (groups.Add(group)) rows.Add(new(group, parts[i], i - start, null));
            }
            groups.Add(page.settingsPath);
            rows.Add(new(page.settingsPath, page.label, parts.Length - 1 - start, page));
        }
        for (int i = 0; i + 1 < rows.Count; i++)
            if (rows[i + 1].Depth > rows[i].Depth) rows[i] = rows[i] with { HasChildren = true };
        return rows;
    }

    private void DrawSettingsPanel(SettingsBrowser browser, DockRect content)
    {
        browser.Navigation = browser.SearchBox = default;
        browser.NavigationSurface = _surface;
        if (content is { W: < 120 } or { H: < 66 }) return;
        bool compact = content.W < 510;
        float left = content.X + 8, top = content.Y + 8;
        float navWidth = compact ? content.W - 16 : Math.Clamp(content.W * .28f, 180, 235);
        bool showNav = !compact || browser.ShowCategories;
        string search = browser.Search;
        if (showNav)
        {
            var box = browser.SearchBox = new(left, top, navWidth - 29, 26);
            if (_edit != null && _surface.InlineInspectorEdit == box) search = _pendingText.Trim();
            DrawBox(box, InspectorInput, InspectorBorder);
            Text(left + 7, top, box.W - 12, 26, search.Length == 0 ? "Search settings…" : search,
                search.Length == 0 ? Secondary : Ink, Theme.Font);
            InspectorHit(box, () => BeginSettingsSearch(browser));
            Button(box.Right + 3, top, 26, "×", () => SetSettingsSearch(browser, ""));
        }

        var rows = SettingsNavigation(browser.Scope, search);
        var page = rows.Find(row => row.Path == browser.Path)?.Page ?? rows.FirstOrDefault(row => row.Page != null)?.Page;
        if (browser.Path != page?.settingsPath)
        {
            bool categories = browser.ShowCategories;
            SelectSettingsPage(browser, page?.settingsPath);
            browser.ShowCategories = categories;
        }
        if (showNav)
        {
            browser.Navigation = new(left, top + 34, navWidth, content.H - 48);
            DrawSettingsNavigation(browser, rows, search.Length > 0);
            if (compact) return;
            Fill(left + navWidth + 8, content.Y, 1, content.H, Theme.Divider);
            left += navWidth + 24;
        }
        float width = content.Right - left - 10;
        if (compact)
        {
            BackButton(left, top, width, "Categories    /    " + (page?.label ?? "Settings"),
                () => browser.ShowCategories = true);
            top += 32;
        }
        if (page == null)
        {
            Text(left, top, width, 26, search.Length == 0 ? "No settings pages registered." : "No matching settings", Secondary);
            return;
        }
        if (!compact)
        {
            _window.PaintText(left + 2, top, width - 4, 25, Ink, page.label, Theme.Title, 600);
            Text(left + 3, top + 24, width - 5, 20, page.settingsPath.Replace("/", "  /  "), Secondary, Theme.Font);
            top += 50;
        }
        var body = new DockRect(left, top, width, content.Bottom - top - 6);
        if (body.H < 32) return;
        bool readOnly = browser.Scope == SettingsScope.Project && !CanEditProjectSettings;
        if (readOnly != browser.ReadOnly) CancelSettingsInput(browser);
        browser.ReadOnly = readOnly;
        browser.Surface = _surface;
        browser.Body = body;
        var previous = _panelClip;
        _panelClip = body;
        try
        {
            var fields = BuildSettingsFields(browser, page, search);
            DrawFieldRows(fields, left, top, width, _panelScroll.GetValueOrDefault(browser.Panel), browser.Panel);
        }
        catch (Exception error)
        {
            Text(left, top, width, 26, error.Message, Theme.Error);
        }
        finally { _panelClip = previous; }
    }

    private InspectorFields BuildSettingsFields(SettingsBrowser browser, SettingsProvider page, string search)
    {
        var fields = new InspectorFields(this, foldouts: browser.Foldouts);
        var entry = _editorSettings.Find(browser.Scope, page.settingsPath);
        if (entry?.Provider != page) return fields;
        using var context = entry.Host == null ? null : EditorContext.Use(entry.Host);
        if (!ReferenceEquals(browser.Active, page))
        {
            ReleaseSettingsPage(browser);
            browser.Active = page;
            browser.Host = entry.Host;
            try { page.Activate(search); }
            catch (Exception error) { browser.ActivationError = error.Message; }
        }
        if (browser.ActivationError != null) fields.Message("Could not open settings. " + browser.ActivationError);
        else if (browser.Scope == SettingsScope.Project && _document.Workspace.Project == null)
            fields.Message("Open a project to edit its settings.");
        else if (browser.Scope == SettingsScope.Project && !CanEditProjectSettings)
        {
            fields.Message("Stop Play and wait for script compilation to change project settings.");
            page.drawReadOnlyHandler?.Invoke(fields);
        }
        else if (browser.Active == page) page.Draw(fields);
        return fields;
    }

    private void DrawSettingsNavigation(SettingsBrowser browser, List<SettingsRow> rows, bool filtering)
    {
        var nav = browser.Navigation;
        if (!filtering && browser.Collapsed.Count > 0)
        {
            if (browser.Reveal && browser.Path != null)
                browser.Collapsed.RemoveWhere(path => browser.Path.StartsWith(path + "/", StringComparison.Ordinal));
            rows.RemoveAll(row => browser.Collapsed.Any(path => row.Path.StartsWith(path + "/", StringComparison.Ordinal)));
        }
        const float step = 28;
        int count = Math.Max(0, (int)(nav.H / step));
        browser.MaxTop = Math.Max(0, rows.Count - count);
        if (browser.Reveal)
        {
            int index = rows.FindIndex(row => row.Path == browser.Path);
            if (index < browser.Top || index >= browser.Top + count) browser.Top = Math.Max(0, index - count + 1);
            browser.Reveal = false;
        }
        browser.Top = Math.Clamp(browser.Top, 0, browser.MaxTop);
        if (rows.Count == 0) Text(nav.X + 4, nav.Y, nav.W - 8, 26, "No matching settings", Secondary, Theme.Font);
        for (int i = browser.Top; i < Math.Min(rows.Count, browser.Top + count); i++)
        {
            var row = rows[i];
            float indent = Math.Min(row.Depth * 14, nav.W * .4f);
            float y = nav.Y + (i - browser.Top) * step;
            bool selected = row.Path == browser.Path;
            var bounds = new DockRect(nav.X, y, nav.W - 5, step - 1);
            if (row.Page != null)
            {
                if (selected)
                {
                    Fill(bounds.X, y, bounds.W, bounds.H, Theme.Selected);
                    Fill(bounds.X, y, 3, bounds.H, Theme.TabAccent);
                }
                else if (_surface.CursorPoint is { } pointer && bounds.Contains(pointer.X, pointer.Y))
                    Fill(bounds.X, y, bounds.W, bounds.H, Theme.Hover);
                InspectorHit(bounds, () => SelectSettingsPage(browser, row.Path));
            }
            if (row.HasChildren)
            {
                var arrow = new DockRect(nav.X + indent + 2, y, 15, 26);
                DrawDisclosureTriangle(arrow, filtering || !browser.Collapsed.Contains(row.Path), Secondary);
                if (!filtering)
                    InspectorHit(row.Page == null ? bounds : arrow, () =>
                    {
                        if (!browser.Collapsed.Add(row.Path)) browser.Collapsed.Remove(row.Path);
                    });
            }
            Text(nav.X + indent + 19, y, bounds.W - indent - 22, 26, row.Label, row.Page == null ? Secondary : Ink, Theme.Font);
        }
        if (browser.MaxTop > 0 && count > 0)
        {
            float thumb = Math.Max(12, nav.H * count / rows.Count);
            Fill(nav.Right - 3, nav.Y + (nav.H - thumb) * browser.Top / browser.MaxTop, 3, thumb, Secondary);
        }
    }

    private void BeginSettingsSearch(SettingsBrowser browser)
    {
        EditText("Search settings", browser.Search, text => SetSettingsSearch(browser, text), selectAll: true);
        _surface.InlineInspectorEdit = browser.SearchBox;
    }

    private void SetSettingsSearch(SettingsBrowser browser, string search)
    {
        browser.Search = search;
        browser.Top = 0;
        browser.Reveal = true;
        _dirty = true;
    }

    private bool HandleSettingsInput(EditorWindow.Input input)
    {
        if (_bounds.Scale > 0 && input.Kind is EditorWindow.InputKind.PointerMove or EditorWindow.InputKind.PointerLeave)
        {
            _dirty |= HoverChanged(_projectSettings) || HoverChanged(_preferences);
            return false;
        }
        if (input.Kind is not (EditorWindow.InputKind.Wheel or EditorWindow.InputKind.KeyDown) ||
            _bounds.Scale <= 0 || _edit != null || MenuOpen) return false;
        foreach (var browser in new[] { _projectSettings, _preferences })
        {
            if (FindDockPanel(browser.Panel) is not { } dock || dock.Tree != SurfaceTree ||
                dock.Group.SelectedTab != browser.Panel || (_maximized != null && dock.Group != _maximized)) continue;
            if (input.Kind == EditorWindow.InputKind.Wheel &&
                browser.Navigation.Contains(input.X / _bounds.Scale, input.Y / _bounds.Scale))
            {
                browser.Top = Math.Clamp(browser.Top - Math.Sign(input.Wheel) * 3, 0, browser.MaxTop);
                _dirty = true;
                return true;
            }
            if (input.Kind != EditorWindow.InputKind.KeyDown) continue;
            if (input.Key == EditorWindow.Key.F && WindowsDialogs.ControlDown)
            {
                if (browser.SearchBox.IsEmpty)
                {
                    var area = _dockAreas.Find(item => item.Group == dock.Group);
                    if (area == null || area.Bounds.W < 120) continue;
                    browser.ShowCategories = true;
                    browser.SearchBox = new(area.Bounds.X + 8, area.Bounds.Y + DockTabHeight + 8, area.Bounds.W - 45, 26);
                }
                BeginSettingsSearch(browser);
                return true;
            }
            if (input.Key == EditorWindow.Key.Escape && (browser.Search.Length > 0 || browser.ShowCategories))
            {
                browser.ShowCategories = false;
                SetSettingsSearch(browser, "");
                return true;
            }
        }
        return false;

        bool HoverChanged(SettingsBrowser browser)
        {
            if (browser.NavigationSurface != _surface || browser.Navigation.IsEmpty) return false;
            var nav = browser.Navigation;
            int Row(float x, float y) => nav.Contains(x, y) ? (int)((y - nav.Y) / 28) : -1;
            int previous = _cursorPoint is { } point ? Row(point.X, point.Y) : -1;
            int current = input.Kind == EditorWindow.InputKind.PointerLeave ? -1 : Row(input.X / _bounds.Scale, input.Y / _bounds.Scale);
            return current != previous;
        }
    }

    private IEnumerable<(InspectorFields.Row Row, int Depth)> WrapSettingsNotes(
        IEnumerable<(InspectorFields.Row Row, int Depth)> rows, float width)
    {
        foreach (var item in rows)
        {
            float available = width - item.Depth * 8;
            if (item.Row.Kind != InspectorKind.Note || available < 50 || MeasureMenuText(item.Row.Title) <= available)
            {
                yield return item;
                continue;
            }
            string line = "";
            foreach (string word in item.Row.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string next = line.Length == 0 ? word : line + " " + word;
                if (line.Length != 0 && MeasureMenuText(next) > available)
                {
                    yield return (item.Row with { Title = line }, item.Depth);
                    line = word;
                }
                else line = next;
            }
            yield return (item.Row with { Title = line }, item.Depth);
        }
    }
}
