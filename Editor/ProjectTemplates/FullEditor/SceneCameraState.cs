using BladeEngine;

namespace BladeEditor;

internal readonly record struct SceneCameraPose(Vector3d Position, Quaterniond Rotation);

internal enum SceneViewDirection { Front, Back, Left, Right, Top, Bottom }

/// <summary>Editor-only observer settings; never serialized into a runtime Camera component.</summary>
internal readonly record struct SceneCameraSettings(float FieldOfViewDegrees, float NearClipDistance,
    float FarClipDistance, bool AutoExtendSelectedCamera, float MoveSpeedMultiplier, float LookSensitivityMultiplier)
{
    // A zero limit keeps every component icon visible.
    public float IconDistance { get; init; }
    internal static SceneCameraSettings Default => new(50, .05f, 1000, true, 1, 1);
}

/// <summary>Independent viewport camera state in world units and radians.</summary>
internal sealed class SceneCameraState
{
    internal const float FieldOfView = 50f;
    internal const float NearClip = 0.05f;
    internal const float FarClip = 1000f;

    private const double MinimumDistance = 0.2;
    private const double MaximumDistance = 750;
    private const double PitchLimit = 89 * Math.PI / 180;
    private const double DefaultRadiansPerPixel = 0.006;
    private const double StrafeSpeedScale = 0.65;
    private const double StrafeResponseSeconds = 0.04;
    private double TanHalfFieldOfView => Math.Tan(Settings.FieldOfViewDegrees * Math.PI / 360);
    private static readonly Vector3d InitialEye = new(3.5, 2.7, -5);

    private double _yaw;
    private double _pitch;
    private double _strafe;
    private ObserverState? _saved3DView;
    private readonly record struct ObserverState(Vector3d Pivot, double Distance, double Yaw, double Pitch, bool Orthographic);

    internal Vector3d Pivot { get; private set; }
    internal double Distance { get; private set; }
    internal bool IsOrthographic { get; private set; }
    internal bool Is2D { get; private set; }
    internal double Yaw => _yaw;
    internal double Pitch => _pitch;
    internal SceneCameraSettings Settings { get; private set; } = SceneCameraSettings.Default;
    internal double RadiansPerPixel => DefaultRadiansPerPixel * Settings.LookSensitivityMultiplier;
    internal float OrthographicHalfHeight => (float)(Distance * TanHalfFieldOfView);

    internal SceneCameraPose Pose
    {
        get
        {
            var rotation = Quaterniond.FromAxisAngle(Vector3d.Up, _yaw) * Quaterniond.FromAxisAngle(Vector3d.Right, _pitch);
            return new(Pivot - rotation.Forward * Distance, rotation);
        }
    }

    internal event Action? Changed;

    internal SceneCameraState() => Reset();

    internal Action CaptureView()
    {
        var view = new ObserverState(Pivot, Distance, _yaw, _pitch, IsOrthographic);
        var saved = _saved3DView;
        bool was2D = Is2D;
        return () =>
        {
            (Pivot, Distance, _yaw, _pitch, IsOrthographic) = view;
            (_saved3DView, Is2D) = (saved, was2D);
            ResetFlyInput();
            Changed?.Invoke();
        };
    }

    internal bool TryApplySettings(SceneCameraSettings candidate, out string? error)
    {
        error = null;
        if (!float.IsFinite(candidate.FieldOfViewDegrees) || candidate.FieldOfViewDegrees is < 1 or > 179)
            error = "FOV 必须是 1 到 179 度之间的有限数值。";
        else if (!float.IsFinite(candidate.NearClipDistance) || candidate.NearClipDistance <= 0)
            error = "Near 必须是大于 0 的有限数值。";
        else if (!float.IsFinite(candidate.FarClipDistance) || candidate.FarClipDistance <= candidate.NearClipDistance ||
            !float.IsFinite(candidate.NearClipDistance + candidate.FarClipDistance))
            error = "Far 必须是大于 Near 的有限数值。";
        else if (!float.IsFinite(1f / (candidate.FarClipDistance - candidate.NearClipDistance)) ||
            !float.IsFinite(candidate.FarClipDistance / (candidate.FarClipDistance - candidate.NearClipDistance) * candidate.NearClipDistance))
            error = "Near 与 Far 的范围无法生成有效投影，请调整裁剪距离。";
        else if (!float.IsFinite(candidate.MoveSpeedMultiplier) || candidate.MoveSpeedMultiplier is < .01f or > 100)
            error = "移动速度倍率必须在 0.01 到 100 之间。";
        else if (!float.IsFinite(candidate.LookSensitivityMultiplier) || candidate.LookSensitivityMultiplier is < .01f or > 100)
            error = "观察灵敏度倍率必须在 0.01 到 100 之间。";
        else if (!float.IsFinite(candidate.IconDistance) || candidate.IconDistance < 0)
            error = "图标显示距离必须是非负的有限数值。";
        if (error != null) return false;
        if (Settings == candidate) return true;
        Settings = candidate;
        ResetFlyInput();
        Changed?.Invoke();
        return true;
    }

    internal void ResetCameraSettings() => TryApplySettings(SceneCameraSettings.Default, out _);

    internal void Reset()
    {
        Is2D = false;
        _saved3DView = null;
        ResetFlyInput();
        IsOrthographic = false;
        Pivot = Vector3d.Zero;
        Distance = InitialEye.Magnitude;
        var forward = (-InitialEye).Normalized;
        _yaw = Math.Atan2(forward.X, forward.Z);
        _pitch = -Math.Asin(forward.Y);
        Changed?.Invoke();
    }

    internal void SetOrthographic(bool orthographic)
    {
        if (Is2D && !orthographic) Set2D(false);
        if (IsOrthographic == orthographic)
            return;

        IsOrthographic = orthographic;
        Changed?.Invoke();
    }

    internal void SnapToView(SceneViewDirection direction)
    {
        Is2D = false;
        _saved3DView = null;
        (_yaw, _pitch) = direction switch
        {
            SceneViewDirection.Front => (0d, 0d),
            SceneViewDirection.Back => (Math.PI, 0d),
            SceneViewDirection.Left => (Math.PI / 2, 0d),
            SceneViewDirection.Right => (-Math.PI / 2, 0d),
            SceneViewDirection.Top => (0d, Math.PI / 2),
            SceneViewDirection.Bottom => (0d, -Math.PI / 2),
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };
        ResetFlyInput();
        IsOrthographic = true;
        Changed?.Invoke();
    }

    internal void Orbit(double x, double y) => Rotate(x, y, aroundPivot: true);
    internal void Look(double x, double y) => Rotate(x, y, aroundPivot: false);

    private void Rotate(double x, double y, bool aroundPivot)
    {
        if (Is2D) return;
        if (!double.IsFinite(x) || !double.IsFinite(y) || x == 0 && y == 0)
            return;

        var eye = Pose.Position;
        _yaw = Math.IEEERemainder(_yaw + x * RadiansPerPixel, 2 * Math.PI);
        _pitch = Math.Clamp(_pitch + y * RadiansPerPixel, -PitchLimit, PitchLimit);
        if (!aroundPivot)
            Pivot = eye + Pose.Rotation.Forward * Distance;
        Changed?.Invoke();
    }

    internal void Pan(double x, double y, double viewportHeight)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(viewportHeight) || viewportHeight < 1 || x == 0 && y == 0)
            return;

        double unitsPerPixel = 2 * Distance * TanHalfFieldOfView / viewportHeight;
        var rotation = Pose.Rotation;
        Pivot += (-rotation.Right * x + rotation.Up * y) * unitsPerPixel;
        Changed?.Invoke();
    }

    internal void Dolly(double wheelSteps)
    {
        if (!double.IsFinite(wheelSteps) || wheelSteps == 0)
            return;

        double next = Math.Clamp(Distance * Math.Pow(0.8, wheelSteps), MinimumDistance, MaximumDistance);
        if (next != Distance)
        {
            Distance = next;
            Changed?.Invoke();
        }
    }

    internal void Fly(Vector3d axes, double elapsedSeconds, bool boosted)
    {
        if (Is2D) return;
        if (!IsFinite(axes) || !double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0)
            return;

        double seconds = Math.Min(elapsedSeconds, 0.05);
        double targetStrafe = axes.X * StrafeSpeedScale;
        // Sideways motion travels across the screen directly. Ramp the lateral input over a few frames.
        if (targetStrafe == 0 || _strafe * targetStrafe < 0)
            _strafe = 0;
        _strafe += (targetStrafe - _strafe) * (1 - Math.Exp(-seconds / StrafeResponseSeconds));
        if (axes == Vector3d.Zero)
            return;

        var rotation = Pose.Rotation;
        var direction = rotation.Right * _strafe + Vector3d.Up * axes.Y + rotation.Forward * axes.Z;
        if (axes.Y != 0 || axes.Z != 0)
            direction = direction.Normalized;
        double speed = Math.Clamp(Distance * 1.6, 0.75, 200) * Settings.MoveSpeedMultiplier * (boosted ? 4 : 1);
        Pivot += direction * (speed * seconds);
        Changed?.Invoke();
    }

    internal void ResetFlyInput() => _strafe = 0;

    // Native navigation owns continuous motion. UI tools consume its latest
    // camera before projection, picking, or making an explicit camera edit.
    internal bool ApplyNativePose(Vector3d pivot, double distance, double yaw, double pitch, bool orthographic)
    {
        if (Is2D) { yaw = 0; pitch = 0; orthographic = true; }
        if (!IsFinite(pivot) || !double.IsFinite(distance) || distance < MinimumDistance || distance > MaximumDistance ||
            !double.IsFinite(yaw) || !double.IsFinite(pitch) || Math.Abs(pitch) > Math.PI / 2 + 1e-12)
            return false;
        if (Pivot == pivot && Distance == distance && _yaw == yaw && _pitch == pitch && IsOrthographic == orthographic)
            return true;
        Pivot = pivot;
        Distance = distance;
        _yaw = yaw;
        _pitch = pitch;
        IsOrthographic = orthographic;
        ResetFlyInput();
        Changed?.Invoke();
        return true;
    }

    internal void Frame(Vector3d center, double radius, double aspect)
    {
        if (!IsFinite(center) || !double.IsFinite(radius) || radius < 0 || !double.IsFinite(aspect) || aspect <= 0)
            return;

        double extent = TanHalfFieldOfView * Math.Min(aspect, 1);
        double scale = IsOrthographic ? extent : Math.Sin(Math.Atan(extent));
        Pivot = center;
        Distance = Math.Clamp(Math.Max(radius, 0.5) * 1.2 / scale, MinimumDistance, MaximumDistance);
        Changed?.Invoke();
    }

    internal void Set2D(bool enabled)
    {
        if (Is2D == enabled) return;
        ResetFlyInput();
        if (enabled)
        {
            _saved3DView = new(Pivot, Distance, _yaw, _pitch, IsOrthographic);
            _yaw = _pitch = 0;
            IsOrthographic = true;
            Is2D = true;
        }
        else
        {
            Is2D = false;
            if (_saved3DView is { } saved)
            {
                Pivot = saved.Pivot; Distance = saved.Distance; _yaw = saved.Yaw; _pitch = saved.Pitch;
                IsOrthographic = saved.Orthographic;
            }
            _saved3DView = null;
        }
        Changed?.Invoke();
    }

    // Fit projected world bounds with one uniform camera scale. The Scene
    // viewport never changes the authored Canvas size or Game resolution.
    internal void FrameBounds(IReadOnlyList<Vector3d> corners, double aspect, double padding = 1.05)
    {
        if (corners.Count == 0 || !double.IsFinite(aspect) || aspect <= 0) return;
        var min = new Vector3d(double.PositiveInfinity);
        var max = new Vector3d(double.NegativeInfinity);
        foreach (var point in corners)
        {
            if (!IsFinite(point)) return;
            min = new(Math.Min(min.X, point.X), Math.Min(min.Y, point.Y), Math.Min(min.Z, point.Z));
            max = new(Math.Max(max.X, point.X), Math.Max(max.Y, point.Y), Math.Max(max.Z, point.Z));
        }
        var center = min * .5 + max * .5;
        var rotation = Pose.Rotation;
        double horizontal = 0, vertical = 0, depth = 0;
        foreach (var point in corners)
        {
            var offset = point - center;
            horizontal = Math.Max(horizontal, Math.Abs(Vector3d.Dot(offset, rotation.Right)));
            vertical = Math.Max(vertical, Math.Abs(Vector3d.Dot(offset, rotation.Up)));
            depth = Math.Max(depth, Math.Abs(Vector3d.Dot(offset, rotation.Forward)));
        }
        double halfHeight = Math.Max(vertical, horizontal / aspect) * Math.Max(1, padding);
        Pivot = center;
        Distance = Math.Clamp(Math.Max(.01, halfHeight) / TanHalfFieldOfView + depth + Settings.NearClipDistance,
            MinimumDistance, MaximumDistance);
        Changed?.Invoke();
    }

    internal static bool IsFinite(Vector3d value) =>
        double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);
}
