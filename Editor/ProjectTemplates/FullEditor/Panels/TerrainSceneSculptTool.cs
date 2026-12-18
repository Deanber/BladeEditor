using System.Diagnostics;
using System.IO;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal enum TerrainToolAction { Sculpt, Paint, Erase }

internal sealed class TerrainSceneSculptTool(ProjectWorkspace workspace) : ISceneSculptTool
{
    private readonly ProjectWorkspace _workspace = workspace;
    public string Name => "Terrain Sculpt";
    public string Icon => "M2,20 L8,10 L12,15 L16,5 L22,20 Z M14,10 L16,12 L18,10";
    public IReadOnlyList<SceneSculptMode> Modes { get; } = Enum.GetValues<SceneSculptMode>();
    private SceneSculptBrush _brush = new(SceneSculptMode.Raise, 8, 0.75, 0.85);
    internal event Action? BrushChanged;
    public SceneSculptBrush Brush
    {
        get => _brush;
        set
        {
            if (_brush == value) return;
            _brush = value;
            BrushChanged?.Invoke();
        }
    }

    internal int LastDirtyTileCount { get; private set; }
    internal double LastDabMilliseconds { get; private set; }
    internal TerrainToolAction Action { get; set; }
    internal TerrainBrushFalloff Profile { get; set; }
    internal bool PickTargetHeight { get; set; } = true;
    internal float TargetHeight { get; set; }
    internal float TerraceStep { get; set; } = 1;
    internal int PaintLayer { get; set; }
    internal double PaintOpacity { get; set; } = 0.35;

    public bool CanUse(GameObject selection) => !_workspace.IsPlaying && _workspace.Project != null &&
        selection.GetComponent<TerrainRenderer>() is { isActiveAndEnabled: true, Asset: not null };

    public bool TryPick(in SceneSculptContext context, out SceneSculptHit hit)
    {
        hit = default;
        var camera = context.Editor.SceneCamera;
        if (context.Selection.GetComponent<TerrainRenderer>() is not { } terrain || terrain.transform is not { } transform)
            return false;
        double forward = Vector3d.Dot(camera.transform!.Forward, context.Ray.Direction);
        if (forward <= 0 || !terrain.TryPick(context.Ray, camera.Position, (camera.FarClip - camera.NearClip) / forward,
                out var world, out var normal)) return false;
        double distance = Vector3d.Dot(world - context.Ray.Origin, context.Ray.Direction);
        if (ScenePicking.IsTerrainOccluded(context.Editor.Scene, context.Ray, context.Editor.VisibleLayers, context.Selection, distance))
            return false;
        var local = transform.InverseTransformPoint(world);
        hit = new SceneSculptHit(world, normal, new Vector3d(local.X, 0, local.Z));
        return true;
    }

    public ISceneSculptStroke? BeginStroke(in SceneSculptContext context, in SceneSculptHit hit, SceneSculptBrush brush)
    {
        if (context.Editor.Scene.World is not { } world ||
            context.Selection.GetComponent<TerrainRenderer>() is not { Asset: { } asset, SourcePath: { } path, transform: { } transform })
            return null;
        if (TerrainAssetFile.HasSourceChanged(asset))
            throw new IOException("The terrain source changed on disk. Use GameObject > Terrain > Reload Source before editing.");
        if (Action != TerrainToolAction.Sculpt)
        {
            if (asset.Paint.Layers[PaintLayer] == null)
                throw new InvalidOperationException("Assign a color virtual texture to the selected Terrain layer.");
            bool erase = Action == TerrainToolAction.Erase || context.Control;
            return new PaintStroke(this, context.Editor, world, asset, asset.BeginPaintStroke(PaintLayer, erase), path,
                brush.Radius, PaintOpacity, brush.Falloff);
        }
        var mode = context.Shift ? TerrainBrushMode.Smooth : (TerrainBrushMode)brush.Mode;
        if (context.Control && mode is TerrainBrushMode.Raise or TerrainBrushMode.Lower)
            mode = mode == TerrainBrushMode.Raise ? TerrainBrushMode.Lower : TerrainBrushMode.Raise;
        float target = PickTargetHeight ? (float)transform.InverseTransformPoint(hit.Position).Y : TargetHeight;
        var settings = new TerrainBrush(mode, (float)brush.Radius, (float)brush.Strength, (float)brush.Falloff, target, Profile, TerraceStep);
        return new Stroke(this, context.Editor, world, asset, asset.BeginStroke(), path, settings);
    }

    internal void SetPaintLayer(EditorScene editor, TerrainRenderer terrain, int slot, TerrainPaintLayer? value)
    {
        if (editor.Scene.World is not { } world || terrain.Asset is not { } asset || terrain.SourcePath is not { } path)
            throw new InvalidOperationException("Select a Terrain with an existing asset.");
        var previous = asset.Paint.Layers[slot];
        if (previous == value) return;
        if (TerrainAssetFile.HasSourceChanged(asset))
            throw new IOException("The terrain source changed on disk. Reload it before changing the palette.");
        if (value != null) terrain.ValidatePaintLayer(value);
        asset.Paint.SetLayer(slot, value);
        RecordEdit(editor, world, asset, path, redo =>
        {
            if (asset.Paint.Layers[slot] != (redo ? previous : value)) return false;
            asset.Paint.SetLayer(slot, redo ? value : previous);
            return true;
        });
    }

    public void DrawPreview(SceneGizmoLines lines, GameObject selection, in SceneSculptHit hit, SceneSculptBrush brush)
    {
        if (selection.GetComponent<TerrainRenderer>() is not { Asset: { } asset, transform: { } transform }) return;
        const int segments = 64;
        uint color = Action == TerrainToolAction.Sculpt ? 0xff70e6d4 : 0xffffcf70;
        double spacing = asset.Settings.SampleSpacing;
        double lengthX = (asset.SamplesX - 1d) * spacing;
        double lengthZ = (asset.SamplesZ - 1d) * spacing;
        var center = hit.SamplePosition;
        Vector3d? previous = Point(0);
        for (int i = 1; i <= segments; i++)
        {
            var next = Point(i);
            if (previous is { } a && next is { } b) lines.AddLine(a, b, color, 1.5, depthTest: false);
            previous = next;
        }

        Vector3d? Point(int i)
        {
            double angle = Math.Tau * i / segments;
            double x = center.X + Math.Cos(angle) * brush.Radius;
            double z = center.Z + Math.Sin(angle) * brush.Radius;
            if (x < 0 || z < 0 || x > lengthX || z > lengthZ) return null;
            return transform.TransformPoint(new Vector3d(x, asset.SampleHeight(x / spacing, z / spacing), z));
        }
    }

    private sealed class Stroke(TerrainSceneSculptTool tool, EditorScene editor, World world,
        TerrainAsset asset, TerrainStroke stroke, string path, TerrainBrush brush) : ISceneSculptStroke
    {
        public void Dab(in SceneSculptHit hit)
        {
            long started = Stopwatch.GetTimestamp();
            stroke.DabDetailed(hit.SamplePosition.X, hit.SamplePosition.Z, brush);
            tool.LastDirtyTileCount = asset.LastDirtyTiles.Count;
            tool.LastDabMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        public void Commit()
        {
            if (stroke.Commit() is not { } edit) return;
            tool.RecordEdit(editor, world, asset, path, redo => redo ? asset.Redo(edit) : asset.Undo(edit));
        }

        public void Cancel() => stroke.Dispose();

    }

    private sealed class PaintStroke(TerrainSceneSculptTool tool, EditorScene editor, World world, TerrainAsset asset,
        TerrainPaintStroke stroke, string path, double radius, double opacity, double falloff) : ISceneSculptStroke
    {
        public void Dab(in SceneSculptHit hit) => stroke.Dab(hit.SamplePosition.X, hit.SamplePosition.Z, radius, opacity, falloff);
        public void Commit()
        {
            if (stroke.Commit() is { } edit)
                tool.RecordEdit(editor, world, asset, path, redo => asset.Paint.Apply(edit, !redo));
        }
        public void Cancel() => stroke.Dispose();
    }

    private void RecordEdit(EditorScene editor, World world, TerrainAsset asset, string path, Func<bool, bool> apply)
    {
        try { TerrainAssetFile.Save(path, asset); }
        catch
        {
            apply(false);
            throw;
        }
        _workspace.RecordSceneAssetEdit(redo =>
        {
            if (!TerrainRenderer.IsCurrentSource(world, asset) || TerrainAssetFile.HasSourceChanged(asset))
                throw new IOException("Terrain history cannot update a source that was changed on disk.");
            if (!apply(redo))
                throw new InvalidOperationException("The terrain history does not match its current asset values.");
            try { TerrainAssetFile.Save(path, asset); }
            catch
            {
                apply(!redo);
                throw;
            }
            editor.InvalidateRender();
        });
    }
}
