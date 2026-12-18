using BladeEngine;

namespace BladeEditor;

/// <summary>Fits the Scene clip range around a selected camera's complete authored frustum.</summary>
internal static class SceneCameraClipRange
{
    // Leave headroom below float.MaxValue for projection and native validation arithmetic.
    private static readonly double MaximumFar = Math.ScaleB(1d, 126);

    internal static float Resolve(Camera? selected, Vector3d sceneEye, int gameWidth, int gameHeight, float baselineFar = 1000)
    {
        float BaselineFar = float.IsFinite(baselineFar) && baselineFar > 0 ? baselineFar : 1000;
        if (selected is not { isActiveAndEnabled: true, transform: { } transform } || !Finite(sceneEye)) return BaselineFar;
        try
        {
            double aspect;
            if (selected.TargetTexture is { } target)
            {
                if (!target.IsValid || target.Width > 8192 || target.Height > 8192) return BaselineFar;
                // Match the actual camera drawer: a render target uses its complete extent.
                aspect = target.Width / (double)target.Height;
            }
            else
            {
                if (!selected.ViewportRect.IsValid) return BaselineFar;
                aspect = gameWidth > 0 && gameHeight > 0 ? gameWidth / (double)gameHeight : selected.Aspect;
                aspect *= selected.ViewportRect.Width / (double)selected.ViewportRect.Height;
            }
            if (!double.IsFinite(aspect) || aspect <= 0 || aspect > float.MaxValue) return BaselineFar;
            var lens = selected.GetProjectionParameters((float)aspect);
            if (!float.IsFinite(lens.HalfWidth) || !float.IsFinite(lens.HalfHeight) ||
                !float.IsFinite(lens.CenterX) || !float.IsFinite(lens.CenterY) || lens.HalfWidth <= 0 || lens.HalfHeight <= 0)
                return BaselineFar;
            double extentScale = lens.Projection == CameraProjection.Orthographic ? 1 : lens.FarClip;
            double radius = 0;
            for (int corner = 0; corner < 4; ++corner)
            {
                double x = (lens.CenterX + ((corner & 1) == 0 ? -lens.HalfWidth : lens.HalfWidth)) * extentScale;
                double y = (lens.CenterY + ((corner & 2) == 0 ? -lens.HalfHeight : lens.HalfHeight)) * extentScale;
                radius = Math.Max(radius, Norm(x, y, lens.FarClip));
            }
            var cameraPosition = transform.Position;
            if (!Finite(cameraPosition)) return BaselineFar;
            double distance = Norm(cameraPosition.X - sceneEye.X, cameraPosition.Y - sceneEye.Y, cameraPosition.Z - sceneEye.Z);
            // The factor two leaves the whole sphere comfortably inside the Scene far plane.
            double required = 2 * (distance + radius);
            if (!double.IsFinite(required) || required <= 0 || required > MaximumFar) return BaselineFar;
            double bucket = Math.ScaleB(1d, Math.ILogB(required));
            if (bucket < required) bucket *= 2;
            if (!double.IsFinite(bucket) || bucket > MaximumFar) return BaselineFar;
            return Math.Max(BaselineFar, (float)bucket);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException)
        {
            return BaselineFar;
        }
    }

    private static bool Finite(Vector3d value) => double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);

    private static double Norm(double x, double y, double z)
    {
        double scale = Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)));
        if (!double.IsFinite(scale)) return double.PositiveInfinity;
        if (scale == 0) return 0;
        x /= scale; y /= scale; z /= scale;
        return scale * Math.Sqrt(x * x + y * y + z * z);
    }
}
