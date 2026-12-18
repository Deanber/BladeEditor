using System.ComponentModel;
using System.Globalization;
using BladeEditor.EditorUI;
using BladeEditor.Extensibility;
using BladeEditor.Panels;
using BladeEditor.Projects;
using BladeEngine;
using BladeEngine.UI;

namespace BladeEditor;

internal sealed partial class Program
{
    private (AssetCatalog Catalog, Guid Id, string Path, IAssetImporterInspector Inspector, InspectorFields Fields)? _importerView;
    private ulong _thumbnailId;

    private float DrawFieldRows(InspectorFields fields, float x, float y, float width, int offset, string? scrollPanel = null)
    {
        bool settings = scrollPanel is "settings" or "preferences";
        var rows = (settings
            ? WrapSettingsNotes(fields.Visible(), width - 16) : fields.Visible()).ToArray();
        DockRect rail = default;
        int maxOffset = Math.Max(0, rows.Length - 1);
        if (scrollPanel != null && _panelClip is { H: >= 32 } inspector)
        {
            float remaining = inspector.Bottom - y;
            int firstOnLastPage = rows.Length;
            while (firstOnLastPage > 0 && remaining >= Height(rows[firstOnLastPage - 1]))
                remaining -= Height(rows[--firstOnLastPage]);
            maxOffset = Math.Min(maxOffset, firstOnLastPage);
            if (scrollPanel == "inspector") _surface.InspectorMaxScroll = maxOffset;
            _panelScroll[scrollPanel] = Math.Clamp(offset, 0, maxOffset);
            if (maxOffset > 0 && width > 64)
            {
                rail = new(x + width - 7, y + 2, 7, inspector.Bottom - y - 4);
                width -= 10;
            }
        }
        int first = Math.Clamp(offset, 0, maxOffset);
        if (_panelClip is { } panel) _window.SetClip(panel.X, panel.Y, panel.W, panel.H);
        try
        {
            foreach (var item in rows.Skip(first))
            {
                var row = item.Row;
                float indent = Math.Min(item.Depth * 8, width * .2f);
                float rowHeight = Height(item);
                if (_panelClip is { } clip && y >= clip.Bottom) break;
                if (_panelClip == null || y + rowHeight > _panelClip.Value.Y)
                    DrawInspectorRow(row, new(x + indent, y, width - indent, rowHeight), settings ? 186 : 122);
                y += rowHeight;
            }
        }
        finally { if (_panelClip != null) _window.ClearClip(); }
        if (!rail.IsEmpty)
        {
            float thumb = Math.Clamp(rail.H * (rows.Length - maxOffset) / rows.Length, 14, rail.H);
            Fill(rail.X + 2, rail.Y, 3, rail.H, InspectorBorder);
            Fill(rail.X, rail.Y + (rail.H - thumb) * first / maxOffset, rail.W, thumb, Secondary);
            _surface.InspectorSliders.Add(new(rail, fraction =>
            {
                _panelScroll[scrollPanel!] = (int)MathF.Round(maxOffset * fraction);
                _dirty = true;
            }, Vertical: true));
        }
        return y;

        float Height((InspectorFields.Row Row, int Depth) item) => item.Row.Preview is { } image
            ? Math.Min(item.Row.PreviewHeight, Math.Max(0, width - Math.Min(item.Depth * 8, width * .2f) - 10) * image.Height / image.Width) + 8
            : item.Row.Kind is InspectorKind.Header or InspectorKind.Component ? 30 : 24;
    }

    private void DrawImporter(ProjectAsset asset, AssetCatalog catalog, float x, float y, float width)
    {
        var importers = _document.Workspace.AssetImporters;
        if (importers?.FindImporter(asset.FullPath) is not { } importer ||
            importers.FindInspector(importer.ImporterId) is not { } inspector) return;
        if (_importerView is not { } view || view.Catalog != catalog || view.Id != asset.Id ||
            view.Path != asset.FullPath || !ReferenceEquals(view.Inspector, inspector))
        {
            var fields = new InspectorFields(this);
            try
            {
                inspector.Draw(new AssetInspectorContext(asset.Id, asset.FullPath, asset.RelativePath, fields,
                    () => catalog.GetImporterSettingsJson(asset.Id),
                    settings =>
                    {
                        catalog.SetImporterSettingsJson(asset.Id, settings);
                        _document.Workspace.ClearMaterialImageCache();
                        _document.Workspace.RefreshAssets();
                    }, () => catalog.GetImportResult(asset.Id), () => catalog.GetSubAssets(asset.Id)));
            }
            catch (Exception error)
            {
                fields.Clear();
                fields.Message(error.Message);
            }
            _importerView = view = (catalog, asset.Id, asset.FullPath, inspector, fields);
        }
        DrawFieldRows(view.Fields, x, y, width, 0);
    }

    private enum InspectorKind { Header, Identity, Note, Value, Toggle, Input, Choice, Tuple, Color, Slider, Group, Component, Section, Button, Preview }

    private sealed class InspectorFields(Program owner, Action? changed = null,
        Dictionary<string, bool>? foldouts = null, string groupPath = "") : IComponentInspectorFields, ISerializedInspectorFields
    {
        internal sealed record Option(string Name, Action Apply, Func<bool>? Checked = null);
        internal sealed record Channel(string Name, Func<string> Read, Func<string, bool> Write);
        internal sealed record Range(double Min, double Max, Func<double> Read, Action<double> Write);
        internal sealed record Row(InspectorKind Kind, string Title, Func<string>? Read = null,
            Action? Action = null, Func<bool>? Selected = null, Func<string, bool>? Write = null, string? Hint = null,
            Func<IReadOnlyList<Option>>? Options = null, Channel[]? Channels = null, Func<Color>? ReadColor = null, Range? Slider = null,
            InspectorFields? Children = null, Action<DockRect>? Menu = null, VirtualTextureImageSource? Preview = null,
            int PreviewHeight = 0, ulong ImageId = 0, Func<ProjectAsset, Action?>? AssetDrop = null,
            IEditorHost? Host = null, bool Multiline = false);

        private readonly List<Row> _rows = [];
        private readonly List<Action> _refresh = [];
        private bool _expanded = true;
        private Func<bool>? _visible;
        public ISerializedInspectorFields Serialized => this;

        internal IEnumerable<(Row Row, int Depth)> Visible(int depth = 0)
        {
            foreach (var row in _rows.ToArray())
            {
                if (row.Kind != InspectorKind.Section) yield return (row, depth);
                if (row.Children is { _expanded: true } child && child._visible?.Invoke() != false)
                    foreach (var item in child.Visible(row.Kind == InspectorKind.Section ? depth : depth + 1))
                        yield return item;
            }
        }
        private void Add(Row row) => _rows.Add(row with { Host = EditorContext.CurrentHost });
        private void Changed() { changed?.Invoke(); owner._dirty = true; }

        public void Header(string title) => Add(new(InspectorKind.Header, title));
        internal void ObjectIdentity(Func<string> readName, Func<string, bool> rename, Func<bool> isActive, Action<bool> setActive) =>
            Add(new(InspectorKind.Identity, "Object name", Read: readName, Selected: isActive,
                Action: () => { setActive(!isActive()); Changed(); }, Write: rename));
        public void Message(string message, bool multiline = false)
        {
            foreach (string line in multiline ? message.Split('\n') : [message]) Add(new(InspectorKind.Note, line.TrimEnd('\r')));
        }
        public void ReadOnlyText(string label, string value) => ReadOnlyText(label, () => value);
        public void ReadOnlyText(string label, Func<string> read) => Add(new(InspectorKind.Value, label, Read: read));
        public void Toggle(string label, Func<bool> read, Action<bool> write) =>
            Add(new(InspectorKind.Toggle, label, Action: () => { write(!read()); Changed(); }, Selected: read));
        internal void CheckItem(string path, bool selected, Action toggle) =>
            Add(new(InspectorKind.Toggle, path, Read: () => path, Action: () => { toggle(); Changed(); }, Selected: () => selected));
        public void Number(string label, Func<double> read, Func<double, bool> write, string? hint = null) =>
            Text(label, () => Format(read()), value => TryNumber(value, out double number) && write(number), hint ?? label);
        public void FloatNumber(string label, Func<float> read, Func<double, bool> write, string? hint = null) =>
            Text(label, () => read().ToString("G", CultureInfo.InvariantCulture),
                value => TryNumber(value, out double number) && write(number), hint ?? label);
        public void Slider(string label, double min, double max, Func<double> read, Action<double> write, bool wholeNumbers = false)
        {
            if (!(max > min)) return;
            Add(new(InspectorKind.Slider, label, Read: () => Format(read()), Slider: new(min, max, read, value =>
            {
                write(wholeNumbers ? Math.Round(value) : value);
                Changed();
            })));
        }
        public void Text(string label, Func<string> read, Func<string, bool> write, string hint, bool multiline = false) =>
            Add(new(InspectorKind.Input, label, Read: read, Write: value =>
            {
                if (!write(value)) return false;
                Changed();
                return true;
            }, Hint: hint, Multiline: multiline));

        public void Choice<T>(string label, IReadOnlyList<T> options, Func<T> read, Action<T> write) =>
            AddChoice(label, options, read, write);
        internal void ResourceChoice(string label, AssetChoice[] options, Func<AssetChoice> read, Action<AssetChoice> write) =>
            AddChoice(label, options, read, write, asset => options.FirstOrDefault(option => option.Id == asset.Id) is { } choice
                ? () => write(choice) : null);

        internal void AddChoice<T>(string label, IReadOnlyList<T> options, Func<T> read, Action<T> write,
            Func<ProjectAsset, Action?>? drop = null)
        {
            string Describe(T value) => value?.ToString() ?? "None";
            Add(new(InspectorKind.Choice, label, Read: () => Describe(read()),
                Options: () => options.Select(value => new Option(Describe(value),
                    () => { write(value); Changed(); }, () => EqualityComparer<T>.Default.Equals(read(), value))).ToArray(),
                AssetDrop: drop == null ? null : asset => drop(asset) is { } apply ? () => { apply(); Changed(); } : null));
        }

        public void Mask(string label, Func<IReadOnlyList<string>> names, Func<uint> read, Action<uint> write)
        {
            Add(new(InspectorKind.Choice, label, Read: () => read() switch
            {
                0 => "Nothing", uint.MaxValue => "Everything",
                var mask => string.Join(", ", GetLayers().Where(layer => (mask & layer.Bit) != 0).Select(layer => layer.Name))
            }, Options: () => [new("Nothing", () => Apply(0), () => read() == 0),
                new("Everything", () => Apply(uint.MaxValue), () => read() == uint.MaxValue), .. GetLayers().Select(layer =>
                    new Option(layer.Name, () => Apply(read() ^ layer.Bit), () => (read() & layer.Bit) != 0))]));
            void Apply(uint value) { write(value); Changed(); }
            IEnumerable<(string Name, uint Bit)> GetLayers() => names().Take(32).Select((name, index) => (name, index))
                .Where(layer => !string.IsNullOrWhiteSpace(layer.name)).Select(layer => (layer.name, 1u << layer.index));
        }

        public void Vector2(string label, Func<(float X, float Y)> read, Action<(float X, float Y)> write) =>
            Tuple(label, ["X", "Y"], () => [read().X, read().Y], values => write(((float)values[0], (float)values[1])), singlePrecision: true);
        void ISerializedInspectorFields.Vector2(string label, Func<UiVector2> read, Action<UiVector2> write) =>
            Vector2(label, () => (read().X, read().Y), value => write(new(value.X, value.Y)));
        void ISerializedInspectorFields.Number(string label, Func<double> read, Func<double, bool> write) => Number(label, read, write);
        public void Vector(string label, Func<Vector3d> read, Action<Vector3d> write) =>
            Tuple(label, ["X", "Y", "Z"], () => [read().X, read().Y, read().Z],
                values => write(new(values[0], values[1], values[2])));
        public void Quaternion(string label, Func<Quaterniond> read, Action<Quaterniond> write) =>
            Tuple(label, ["X", "Y", "Z", "W"], () => [read().X, read().Y, read().Z, read().W],
                values => write(new(values[0], values[1], values[2], values[3])));
        public void ColorField(string label, Func<Color> read, Action<Color> write) =>
            Tuple(label, ["R", "G", "B", "A"], () => [read().R, read().G, read().B, read().A],
                values => write(new((float)values[0], (float)values[1], (float)values[2], (float)values[3])), singlePrecision: true, color: read);
        public void Vector4(string label, Func<float[]> read, Action<float[]> write) =>
            Tuple(label, ["X", "Y", "Z", "W"], () => read().Select(channel => (double)channel).ToArray(),
                values => write(values.Select(value => (float)value).ToArray()), singlePrecision: true);

        private void Tuple(string label, string[] names, Func<double[]> read, Action<double[]> write,
            bool singlePrecision = false, Func<Color>? color = null)
        {
            var channels = names.Select((axis, index) => new Channel(axis, () => Format(read()[index]), value =>
            {
                if (!TryNumber(value, out double number) || singlePrecision && !float.IsFinite((float)number)) return false;
                var values = read();
                values[index] = number;
                write(values);
                Changed();
                return true;
            })).ToArray();
            Add(new(color == null ? InspectorKind.Tuple : InspectorKind.Color, label, Channels: channels, ReadColor: color));
        }

        public void Button(string label, string caption, Action onClick) =>
            Add(new(InspectorKind.Button, label, Read: () => caption, Action: () => { onClick(); owner._dirty = true; }));
        public void ImagePreview(string assetPath, int maxHeight = 160)
        {
            try
            {
                var preview = AssetImages.Decode(assetPath, 256, 256 * 256 * 4, still: false);
                Add(new(InspectorKind.Preview, "", Preview: preview, PreviewHeight: maxHeight, ImageId: ++owner._thumbnailId));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            { Message("Preview unavailable"); }
        }

        internal void ImagePreview(VirtualTextureImageSource preview, ulong imageId, int height) =>
            Add(new(InspectorKind.Preview, "", Preview: preview, PreviewHeight: height, ImageId: imageId));

        public IInspectorFields Group(string label, bool expanded = false) => Foldout(label, expanded);
        public IComponentInspectorFields Foldout(string title, bool expanded = false) =>
            GroupCore(title, expanded, InspectorKind.Group, null);
        internal InspectorFields ComponentGroup(string title, bool expanded, Action<DockRect>? menu, Func<bool>? readExpanded = null,
            Action<bool>? writeExpanded = null) => GroupCore(title, expanded, InspectorKind.Component, menu, readExpanded, writeExpanded);

        private InspectorFields GroupCore(string title, bool expanded, InspectorKind kind, Action<DockRect>? menu,
            Func<bool>? readExpanded = null, Action<bool>? writeExpanded = null)
        {
            string path = foldouts == null ? "" : $"{groupPath}/{_rows.Count}:{title}";
            var children = new InspectorFields(owner, changed, foldouts, path)
            {
                _expanded = readExpanded?.Invoke() ?? foldouts?.GetValueOrDefault(path, expanded) ?? expanded
            };
            Add(new(kind, title, Action: () =>
            {
                children._expanded = !children._expanded;
                if (foldouts != null) foldouts[path] = children._expanded;
                writeExpanded?.Invoke(children._expanded);
                owner._dirty = true;
            }, Selected: () => children._expanded, Children: children, Menu: menu));
            return children;
        }
        public IInspectorFields Section() => Subsection();
        public IComponentInspectorFields Subsection(Func<bool>? visible = null)
        {
            var section = new InspectorFields(owner, changed, foldouts,
                foldouts == null ? "" : $"{groupPath}/{_rows.Count}") { _visible = visible };
            Add(new(InspectorKind.Section, "", Children: section));
            return section;
        }
        public void Clear() { _rows.Clear(); _refresh.Clear(); }
        public void OnRefresh(Action refresh) => _refresh.Add(refresh);
        public void Observe(INotifyPropertyChanged source) { }
        internal void Refresh()
        {
            foreach (var refresh in _refresh.ToArray()) refresh();
            foreach (var row in _rows) row.Children?.Refresh();
        }
        public void RefreshValues() => owner._dirty = true;
        private static bool TryNumber(string text, out double value) =>
            (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value);
        private static string Format(double value) => value.ToString("G", CultureInfo.InvariantCulture);
    }
}
