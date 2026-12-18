using System.Globalization;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private TerrainSceneSculptTool _terrain = null!;
    private ISceneSculptTool? _activeSculptTool;
    private MeshSculptSceneTool _meshSculpt = null!;
    private SceneSculptGesture? _sculptStroke;
    private SceneSculptHit? _sculptHover;
    private readonly SceneGizmoLines _sculptLines = new();
    private string _terrainName = "Terrain";
    private bool? _terrainCreationExpanded;
    private TerrainSettings _terrainSettings = new(4, 4, 32, 1, -40, 120);
    private string TerrainFolder => Path.Combine(_document.Workspace.Project!.Assets.AssetsDirectory, "Resources", "Terrain");

    private void DrawTerrainPanel(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        if (_document.Workspace.Project == null || _document.Workspace.IsPlaying)
            fields.Message("Open a project in Edit mode to work on terrain.");
        else
        {
            bool expanded = _terrainCreationExpanded ?? _document.Selection?.GetComponent<TerrainRenderer>() == null;
            fields.Toggle("Terrain Asset", () => expanded, value => _terrainCreationExpanded = value);
            if (expanded) AddTerrainCreationFields(fields);
            if (_document.Selection is { } owner && _terrain.CanUse(owner) &&
                owner.GetComponent<TerrainRenderer>() is { Asset: { } asset } terrain)
            {
                AddTerrainBrushFields(fields, terrain, asset);
            }
        }
        DrawFieldRows(fields, x, y, width, offset);
    }

    private void AddTerrainCreationFields(InspectorFields creation)
    {
        creation.Text("Name", () => _terrainName, name =>
        {
            ProjectFiles.ValidateName(name);
            _terrainName = name;
            return true;
        }, "Terrain asset name");
        creation.Text("Grid", () => FormattableString.Invariant(
            $"{_terrainSettings.TilesX} {_terrainSettings.TilesZ} {_terrainSettings.TileQuads} {_terrainSettings.SampleSpacing} {_terrainSettings.MinHeight} {_terrainSettings.MaxHeight}"),
            value =>
            {
                var items = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (items.Length != 6) return false;
                var numbers = CultureInfo.InvariantCulture;
                _terrainSettings = new TerrainSettings(int.Parse(items[0], numbers), int.Parse(items[1], numbers),
                    int.Parse(items[2], numbers), float.Parse(items[3], numbers), float.Parse(items[4], numbers),
                    float.Parse(items[5], numbers));
                return true;
            }, "Tiles X/Z, quads per tile, spacing, min and max elevation");
        creation.Button("Create", "Create Terrain", () => CreateTerrain(null));
        creation.Button("Import", "Import RAW16…", () =>
        {
            if (WindowsDialogs.Pick(_window.Handle, "RAW16 (*.raw;*.r16)\0*.raw;*.r16\0\0") is { } path)
                CreateTerrain(path);
        });
        creation.Button("Add", "Add Existing Terrain…", () =>
        {
            string folder = TerrainFolder;
            if (WindowsDialogs.Pick(_window.Handle, "Blade Terrain (*.bladeterrain)\0*.bladeterrain\0\0", folder) is not { } path)
                return;
            if (!ProjectFiles.PathComparer.Equals(Path.GetDirectoryName(path), folder) || ProjectFiles.IsLink(path))
                throw new IOException("Select a terrain asset in Assets/Resources/Terrain.");
            ValidateTerrainFolder(folder);
            AddTerrainObject(path, TerrainAssetFile.Load(path));
        });
    }

    private void AddTerrainBrushFields(InspectorFields fields, TerrainRenderer terrain, TerrainAsset asset)
    {
        fields.Toggle("Scene Terrain Brush", () => _activeSculptTool == _terrain,
            active => ChangeSculptTool(active ? _terrain : null));
        fields.Choice("Action", Enum.GetValues<TerrainToolAction>(), () => _terrain.Action, action => _terrain.Action = action);
        fields.Choice("Sculpt Mode", _terrain.Modes, () => _terrain.Brush.Mode, mode => _terrain.Brush = _terrain.Brush with { Mode = mode });
        fields.Choice("Falloff Profile", Enum.GetValues<TerrainBrushFalloff>(), () => _terrain.Profile, value => _terrain.Profile = value);
        fields.Number("Radius", () => _terrain.Brush.Radius, value => EditBrush(value > 0, _terrain.Brush with { Radius = value }));
        fields.Slider("Strength", 0, 1, () => _terrain.Brush.Strength, value => EditBrush(true, _terrain.Brush with { Strength = value }));
        fields.Slider("Falloff", 0, 1, () => _terrain.Brush.Falloff, value => EditBrush(true, _terrain.Brush with { Falloff = value }));
        fields.Toggle("Sample Target Height", () => _terrain.PickTargetHeight, value => _terrain.PickTargetHeight = value);
        fields.Number("Target Height", () => _terrain.TargetHeight, value =>
        {
            if (!float.IsFinite((float)value)) return false;
            _terrain.TargetHeight = (float)value;
            return true;
        });
        fields.Number("Terrace Step", () => _terrain.TerraceStep, value =>
        {
            if (value <= 0 || !float.IsFinite((float)value)) return false;
            _terrain.TerraceStep = (float)value;
            return true;
        });
        fields.Slider("Paint Opacity", 0, 1, () => _terrain.PaintOpacity, value => _terrain.PaintOpacity = value);
        fields.Choice("Paint Layer", Enumerable.Range(0, asset.Paint.Layers.Count).ToArray(),
            () => _terrain.PaintLayer, layer => _terrain.PaintLayer = layer);
        fields.Text("Layer Texture", () => asset.Paint.Layers[_terrain.PaintLayer]?.Resource ?? "", resource =>
        {
            var layer = asset.Paint.Layers[_terrain.PaintLayer];
            _terrain.SetPaintLayer(_document.Editor, terrain, _terrain.PaintLayer,
                string.IsNullOrWhiteSpace(resource) ? null : new TerrainPaintLayer(resource, layer?.RepeatMeters ?? 8));
            return true;
        }, "Virtual texture resource path");
        fields.Number("Layer Repeat (m)", () => asset.Paint.Layers[_terrain.PaintLayer]?.RepeatMeters ?? 8, value =>
        {
            if (asset.Paint.Layers[_terrain.PaintLayer] is not { } layer || value <= 0 || !float.IsFinite((float)value)) return false;
            _terrain.SetPaintLayer(_document.Editor, terrain, _terrain.PaintLayer, layer with { RepeatMeters = (float)value });
            return true;
        });
        fields.ReadOnlyText("Last Dab", () => $"{_terrain.LastDabMilliseconds:F2} ms / {_terrain.LastDirtyTileCount} tiles");
        fields.Button("Reload", "Reload Source", () =>
        {
            CancelSculptStroke();
            if (TerrainAssetFile.HasSourceChanged(asset)) terrain.ReloadSource();
            terrain.InvalidatePaintTextures();
            _document.Editor.InvalidateRender();
        });
        fields.Button("Export", "Export RAW16…", () =>
        {
            if (WindowsDialogs.Pick(_window.Handle, "RAW16 (*.raw)\0*.raw\0\0", TerrainFolder, "raw", save: true) is { } path)
                TerrainAssetFile.ExportRaw16(path, asset);
        });
    }

    private bool EditBrush(bool valid, SceneSculptBrush brush)
    {
        if (!valid) return false;
        _terrain.Brush = brush;
        _gizmoDirty = _publish = true;
        return true;
    }

    private void ChangeSculptTool(ISceneSculptTool? tool)
    {
        CancelObjectGesture();
        CancelSculptStroke();
        _activeSculptTool = tool;
        if (tool != null) OpenDockPanel("scene");
        _gizmoDirty = _publish = true;
    }

    private void DrawMeshSculpt(float x, float y, float width, int offset)
    {
        var fields = new InspectorFields(this);
        if (_document.Workspace.Project != null && !_document.Workspace.IsPlaying &&
            _document.Selection is { } owner && owner.GetComponent<MeshFilter>() is { } mesh &&
            MeshSculptSceneTool.CanCreateCopy(mesh))
        {
            if (_meshSculpt.CanUse(owner))
            {
                fields.Toggle("Scene Mesh Brush", () => _activeSculptTool == _meshSculpt,
                    active => ChangeSculptTool(active ? _meshSculpt : null));
                ISceneSculptTool tool = _meshSculpt;
                fields.Choice("Mode", tool.Modes, () => tool.Brush.Mode, value => SetBrush(tool.Brush with { Mode = value }));
                fields.Number("Radius", () => tool.Brush.Radius, value =>
                    value > 0 && SetBrush(tool.Brush with { Radius = value }));
                fields.Slider("Strength", 0, 1, () => tool.Brush.Strength, value => SetBrush(tool.Brush with { Strength = value }));
                fields.Slider("Falloff", 0, 1, () => tool.Brush.Falloff, value => SetBrush(tool.Brush with { Falloff = value }));

                bool SetBrush(SceneSculptBrush brush)
                {
                    tool.Brush = brush;
                    _gizmoDirty = _publish = true;
                    return true;
                }
            }
            else
            {
                fields.Button("Copy Mesh", "Create Editable Mesh Copy", () =>
                {
                    MeshSculptSceneTool.CreateCopy(_document.Workspace, mesh);
                    _document.Editor.CommitViewportEdit(owner);
                });
            }
        }
        else fields.Message("Select a triangle mesh in Edit mode.");
        DrawFieldRows(fields, x, y, width, offset);
    }

    private void CreateTerrain(string? raw)
    {
        var asset = raw == null ? new TerrainAsset(_terrainSettings) : TerrainAssetFile.ImportRaw16(raw, _terrainSettings);
        string folder = TerrainFolder;
        ValidateTerrainFolder(folder);
        Directory.CreateDirectory(folder);
        string path = ProjectFiles.CreateUnique(folder, _terrainName, TerrainAssetFile.Extension, File.Exists,
            candidate => TerrainAssetFile.Save(candidate, asset));
        AddTerrainObject(path, asset);
        _document.Workspace.RefreshAssets();
    }

    private static void ValidateTerrainFolder(string directory)
    {
        string parent = Path.GetDirectoryName(directory)!;
        if ((Directory.Exists(parent) && ProjectFiles.IsLink(parent)) || (Directory.Exists(directory) && ProjectFiles.IsLink(directory)))
            throw new IOException("Terrain resources cannot use linked directories.");
    }

    private void AddTerrainObject(string path, TerrainAsset asset)
    {
        CancelObjectGesture();
        CancelSculptStroke();
        _document.Editor.CreateTerrain(Path.GetFileNameWithoutExtension(path), Path.GetFileName(path), asset.Settings);
        _document.Editor.FrameSceneSelection(_centerWidth / Math.Max(1, _centerHeight));
        OpenDockPanel("scene");
    }

    private bool HandleSculptInput(EditorWindow.Input input, int x, int y, bool inside)
    {
        if (_activeSculptTool is not { } tool || _document.Selection is not { } owner || !tool.CanUse(owner))
        {
            CancelSculptStroke();
            return false;
        }
        if (input.Kind is EditorWindow.InputKind.FocusLost or EditorWindow.InputKind.PointerCancel ||
            input.Kind == EditorWindow.InputKind.KeyDown && input.Key == EditorWindow.Key.Escape)
        {
            bool hadStroke = _sculptStroke != null;
            CancelSculptStroke();
            return hadStroke;
        }
        if (input.Kind == EditorWindow.InputKind.PointerLeave)
        {
            _sculptHover = null;
            _gizmoDirty = _publish = true;
            return false;
        }
        if (input.Kind != EditorWindow.InputKind.PointerMove &&
            !(input.Button == 0 && input.Kind is EditorWindow.InputKind.PointerDown or EditorWindow.InputKind.PointerUp))
            return false;

        using var scope = _document.EnterScope();
        var editor = _document.Editor;
        var ray = editor.SceneCamera.ViewportPointToRay((x + 0.5) / _viewportWidth,
            1 - (y + 0.5) / _viewportHeight, (double)_viewportWidth / _viewportHeight);
        var context = new SceneSculptContext(editor, owner, ray, WindowsDialogs.ShiftDown, WindowsDialogs.ControlDown);
        _sculptHover = inside && tool.TryPick(context, out var hit) ? hit : null;
        _gizmoDirty = _publish = true;
        try
        {
            if (input.Kind == EditorWindow.InputKind.PointerDown && _sculptHover is { } start &&
                tool.BeginStroke(context, start, tool.Brush) is { } stroke)
                _sculptStroke = new SceneSculptGesture(owner, stroke, tool.Brush.Radius, tool.Brush.Spacing);
            _sculptStroke?.Update(_sculptHover);
            if (input.Kind == EditorWindow.InputKind.PointerUp && _sculptStroke is { } finish)
            {
                finish.Commit();
                _sculptStroke = null;
            }
        }
        catch (Exception error) when (ProjectFiles.IsOperationError(error))
        {
            CancelSculptStroke();
            Log(error.Message);
        }
        return inside || _sculptStroke != null;
    }

    private void CancelSculptStroke()
    {
        _sculptHover = null;
        if (_sculptStroke is not { } stroke) return;
        _sculptStroke = null;
        stroke.Cancel();
        _gizmoDirty = _publish = true;
    }

    private IReadOnlyList<SceneToolMesh> BuildSculptPreview(double scale)
    {
        if (_game || _activeSculptTool is not { } tool || _sculptHover is not { } hover || _document.Selection is not { } owner || !tool.CanUse(owner) ||
            !SceneGizmo.View.TryCreate(_document.Editor.SceneCamera, _viewportWidth, _viewportHeight, out var view)) return [];
        _sculptLines.Begin(view, scale);
        tool.DrawPreview(_sculptLines, owner, hover, tool.Brush);
        return _sculptLines.Complete();
    }
}
