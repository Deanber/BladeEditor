using BladeEngine;

namespace BladeEditor.Panels;

internal static class TransformInspector
{
    internal static void Draw(Transform transform, ISerializedInspectorFields fields)
    {
        fields.Vector("Local Position", () => transform.LocalPosition, value => transform.LocalPosition = value);
        var observedRotation = transform.LocalRotation;
        var angles = RotationToDegrees(observedRotation);
        fields.Vector("Local Rotation (°)", ReadAngles, value =>
        {
            transform.LocalRotation = DegreesToRotation(value);
            observedRotation = transform.LocalRotation;
            angles = value;
        });
        fields.Vector("Local Scale", () => transform.LocalScale, value => transform.LocalScale = value);

        Vector3d ReadAngles()
        {
            if (transform.LocalRotation != observedRotation)
            {
                observedRotation = transform.LocalRotation;
                angles = RotationToDegrees(observedRotation);
            }
            return angles;
        }
    }

    private static Quaterniond DegreesToRotation(Vector3d value)
    {
        const double radiansPerDegree = Math.PI / 180.0;
        var x = Quaterniond.FromAxisAngle(Vector3d.Right, (value.X % 360) * radiansPerDegree);
        var y = Quaterniond.FromAxisAngle(Vector3d.Up, (value.Y % 360) * radiansPerDegree);
        var z = Quaterniond.FromAxisAngle(Vector3d.Forward, (value.Z % 360) * radiansPerDegree);
        return z * y * x;
    }

    private static Vector3d RotationToDegrees(Quaterniond rotation)
    {
        const double degreesPerRadian = 180.0 / Math.PI;
        var q = rotation.Normalized;
        double sinY = Math.Clamp(2 * (q.W * q.Y - q.Z * q.X), -1, 1);
        if (Math.Abs(sinY) >= 1 - 1e-12)
            return new Vector3d(2 * Math.Atan2(q.X, q.W) * degreesPerRadian, Math.CopySign(90, sinY), 0);

        double x = Math.Atan2(2 * (q.W * q.X + q.Y * q.Z), 1 - 2 * (q.X * q.X + q.Y * q.Y));
        double z = Math.Atan2(2 * (q.W * q.Z + q.X * q.Y), 1 - 2 * (q.Y * q.Y + q.Z * q.Z));
        return new Vector3d(x, Math.Asin(sinY), z) * degreesPerRadian;
    }
}
