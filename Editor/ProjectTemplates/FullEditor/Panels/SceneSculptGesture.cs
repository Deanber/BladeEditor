using BladeEngine;

namespace BladeEditor;

internal enum SceneSculptMode { Raise, Lower, Smooth, Flatten, Sharpen, Terrace }

internal readonly record struct SceneSculptBrush(SceneSculptMode Mode, double Radius, double Strength, double Falloff, double Spacing = 0.25);

internal readonly record struct SceneSculptHit(Vector3d Position, Vector3d Normal, Vector3d SamplePosition);

internal readonly record struct SceneSculptContext(EditorScene Editor, GameObject Selection, CameraRay Ray, bool Shift, bool Control);

/// <summary>One press, zero or more moves, and one commit or rollback.</summary>
internal interface ISceneSculptStroke
{
    void Dab(in SceneSculptHit hit);
    void Commit();
    void Cancel();
}

internal interface ISceneSculptTool
{
    string Name { get; }
    string Icon { get; }
    IReadOnlyList<SceneSculptMode> Modes => [SceneSculptMode.Raise, SceneSculptMode.Lower, SceneSculptMode.Smooth, SceneSculptMode.Flatten];
    SceneSculptBrush Brush { get; set; }
    bool CanUse(GameObject selection);
    bool TryPick(in SceneSculptContext context, out SceneSculptHit hit);
    ISceneSculptStroke? BeginStroke(in SceneSculptContext context, in SceneSculptHit hit, SceneSculptBrush brush);
    void DrawPreview(SceneGizmoLines lines, GameObject selection, in SceneSculptHit hit, SceneSculptBrush brush);
}

/// <summary>Places dabs at consistent distances in the tool's sampling coordinates.</summary>
internal sealed class SceneSculptGesture(GameObject selection, ISceneSculptStroke stroke, double radius, double spacing = 0.25)
{
    private readonly double _spacing = Math.Max(1e-6, radius * Math.Clamp(spacing, 0.02, 1));
    private SceneSculptHit? _last;
    private double _remaining;

    internal GameObject Selection { get; } = selection;

    internal void Update(SceneSculptHit? hit)
    {
        if (hit is not { } end)
        {
            _last = null;
            return;
        }

        if (_last is not { } start)
        {
            stroke.Dab(end);
            _remaining = _spacing;
        }
        else
        {
            double distance = (end.SamplePosition - start.SamplePosition).Magnitude;
            if (double.IsFinite(distance) && distance > 0)
            {
                // Bound pathological jumps between input samples, e.g. across an occluding ridge.
                if (distance > 4096 * _spacing)
                {
                    stroke.Dab(end);
                    _remaining = _spacing;
                }
                else
                {
                    double next = _remaining;
                    for (; next <= distance; next += _spacing)
                    {
                        double t = next / distance;
                        stroke.Dab(new SceneSculptHit(
                            Vector3d.Lerp(start.Position, end.Position, t),
                            Vector3d.Lerp(start.Normal, end.Normal, t).Normalized,
                            Vector3d.Lerp(start.SamplePosition, end.SamplePosition, t)));
                    }
                    _remaining = next - distance;
                }
            }
        }
        _last = end;
    }

    internal void Commit() => stroke.Commit();
    internal void Cancel() => stroke.Cancel();
}
