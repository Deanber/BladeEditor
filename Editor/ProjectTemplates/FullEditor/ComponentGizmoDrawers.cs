using System.Numerics;
using BladeEngine;
using BladeEngine.Physics;

namespace BladeEditor;

/// <summary>Selected component wireframes, emitted as native Scene gizmo commands.</summary>
internal static class ComponentGizmoDrawers
{
    private const uint CameraColor = 0xffead6b8;
    private const uint LightColor = 0xff63d4ff;
    private const uint InnerConeColor = 0xffb8edff;
    private const uint ColliderColor = 0xff00ff00;

    internal static IDisposable[] Register(IEditorLayerService layers) =>
    [
        layers.RegisterComponent(typeof(Camera), "Camera"),
        layers.RegisterComponent(typeof(Light), "Light"),
        layers.RegisterComponent<Camera>("Camera", DrawCamera, GizmoType.Selected),
        layers.RegisterComponent<Light>("Light", DrawLight, GizmoType.Selected),
        layers.RegisterComponent<Collider>("Collider", DrawCollider, GizmoType.Selected),
        layers.RegisterComponent<WheelCollider>("Wheel Collider", DrawWheel, GizmoType.Selected)
    ];

    internal static void DrawCollider(Collider collider, EditorGizmoContext context)
    {
        if (!context.IsSelected || !collider.isActiveAndEnabled || collider.transform is not { } transform)
            return;
        Prepare(context, ColliderColor);
        context.DepthTest = false;
        DrawColliderShape(collider, context, transform);
    }

    private static void DrawColliderShape(Collider collider, EditorGizmoContext context, Transform transform)
    {
        if (collider is CompoundCollider)
        {
            DrawCompound(collider.gameObject, transform, context);
            return;
        }

        if (collider is TerrainCollider terrain)
        {
            DrawTerrainCollider(terrain, context, transform.Scale);
            return;
        }
        if (collider is MeshCollider mesh)
        {
            DrawMeshCollider(mesh, context, transform.Scale);
            return;
        }
        if (!collider.TryGetScaledHalfExtents(out var half)) return;
        switch (collider)
        {
            case BoxCollider:
                context.DrawWireCube(Vector3.Zero, new Vector3(half.X, half.Y, half.Z) * 2);
                break;
            case SphereCollider:
                context.DrawWireSphere(Vector3.Zero, half.X, 48);
                break;
            case CapsuleCollider:
                DrawAxialShape(context, half.X, half.X, half.Y - half.X, rounded: true);
                break;
            case CylinderCollider:
                DrawAxialShape(context, half.X, half.X, half.Y, rounded: false);
                break;
            case TaperedCollider tapered:
                var scale = transform.Scale;
                float radialScale = (float)Math.Max(Math.Abs(scale.X), Math.Abs(scale.Z));
                float top = (scale.Y >= 0 ? tapered.TopRadius : tapered.BottomRadius) * radialScale;
                float bottom = (scale.Y >= 0 ? tapered.BottomRadius : tapered.TopRadius) * radialScale;
                DrawAxialShape(context, top, bottom, tapered.Height * 0.5f * (float)Math.Abs(scale.Y),
                    rounded: tapered is TaperedCapsuleCollider);
                break;
            case PlaneCollider:
                Outline(context, Vector3.UnitX * half.X, Vector3.UnitZ * half.X);
                break;
            case BoxCollider2D:
                Outline(context, Vector3.UnitX * half.X, Vector3.UnitY * half.Y);
                break;
            case CircleCollider2D:
                context.DrawCircle(Vector3.Zero, Vector3.UnitZ, half.X, 48);
                break;
            case CapsuleCollider2D:
                DrawCapsule2D(context, half.X, half.Y - half.X);
                break;
        }
    }

    private static void DrawCompound(GameObject root, Transform transform, EditorGizmoContext context)
    {
        var rotation = transform.Rotation.Normalized;
        var inverse = new Quaterniond(-rotation.X, -rotation.Y, -rotation.Z, rotation.W);
        var parentMatrix = context.Matrix;
        try { foreach (var child in root.Children) DrawChild(child); }
        finally { context.Matrix = parentMatrix; }

        void DrawChild(GameObject owner)
        {
            if (!owner.ActiveInHierarchy || owner.GetComponent<RigidBody>() is { isActiveAndEnabled: true } ||
                owner.GetComponent<CompoundCollider>() is { isActiveAndEnabled: true }) return;
            var collider = owner.GetComponent<Collider>();
            if (collider is { isActiveAndEnabled: true, transform: { } child }
                and (BoxCollider or SphereCollider or CapsuleCollider or CylinderCollider or TaperedCollider))
            {
                var offset = inverse.RotateVector(child.Position - transform.Position);
                var position = new Vector3((float)offset.X, (float)offset.Y, (float)offset.Z);
                var local = (inverse * child.Rotation).Normalized;
                if (Finite(position))
                {
                    context.Matrix = Matrix4x4.CreateFromQuaternion(new Quaternion((float)local.X, (float)local.Y,
                        (float)local.Z, (float)local.W)) * Matrix4x4.CreateTranslation(position) * parentMatrix;
                    DrawColliderShape(collider, context, child);
                }
            }
            foreach (var descendant in owner.Children) DrawChild(descendant);
        }
    }

    internal static void DrawWheel(WheelCollider wheel, EditorGizmoContext context)
    {
        if (!context.IsSelected || !wheel.isActiveAndEnabled || wheel.transform == null) return;
        Prepare(context, ColliderColor);
        context.DepthTest = false;
        var center = -Vector3.UnitY * wheel.MaxTravel;
        var halfWidth = Vector3.UnitX * (wheel.Width * 0.5f);
        context.DrawLine(Vector3.Zero, center);
        context.DrawCircle(center - halfWidth, Vector3.UnitX, wheel.Radius, 32);
        context.DrawCircle(center + halfWidth, Vector3.UnitX, wheel.Radius, 32);
        context.DrawLine(center - halfWidth - Vector3.UnitY * wheel.Radius, center + halfWidth - Vector3.UnitY * wheel.Radius);
        context.DrawLine(center - halfWidth + Vector3.UnitY * wheel.Radius, center + halfWidth + Vector3.UnitY * wheel.Radius);
    }

    private static void Outline(EditorGizmoContext context, Vector3 x, Vector3 y)
    {
        context.DrawLine(-x - y, x - y);
        context.DrawLine(x - y, x + y);
        context.DrawLine(x + y, -x + y);
        context.DrawLine(-x + y, -x - y);
    }

    private static void DrawAxialShape(EditorGizmoContext context, float top, float bottom, float height, bool rounded)
    {
        var center = Vector3.UnitY * height;
        context.DrawCircle(center, Vector3.UnitY, top);
        if (height > 0 || top != bottom) context.DrawCircle(-center, Vector3.UnitY, bottom);
        foreach (Vector3 radial in new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ })
        {
            context.DrawLine(center + radial * top, -center + radial * bottom);
            if (!rounded) continue;
            Arc(context, center, radial, Vector3.UnitY, top, MathF.PI * 0.5f);
            Arc(context, -center, radial, -Vector3.UnitY, bottom, MathF.PI * 0.5f);
        }
    }

    private static void DrawCapsule2D(EditorGizmoContext context, float radius, float halfSegment)
    {
        var center = Vector3.UnitY * halfSegment;
        Arc(context, center, Vector3.UnitX, Vector3.UnitY, radius, MathF.PI);
        Arc(context, -center, Vector3.UnitX, -Vector3.UnitY, radius, MathF.PI);
        context.DrawLine(center + Vector3.UnitX * radius, -center + Vector3.UnitX * radius);
        context.DrawLine(center - Vector3.UnitX * radius, -center - Vector3.UnitX * radius);
    }

    private static void Arc(EditorGizmoContext context, Vector3 center, Vector3 x, Vector3 y, float radius, float angle)
    {
        var previous = center + x * radius;
        for (int i = 1; i <= 16; i++)
        {
            float t = angle * i / 16;
            var next = center + (x * MathF.Cos(t) + y * MathF.Sin(t)) * radius;
            context.DrawLine(previous, next);
            previous = next;
        }
    }

    private static void DrawMeshCollider(MeshCollider collider, EditorGizmoContext context, Vector3d scale)
    {
        if (collider.Mesh is not { } mesh) return;
        var vertices = mesh.Vertices.Span;
        var indices = mesh.Indices.Span;
        int triangles = indices.Length / 3;
        // Bound editor draw cost regardless of Mesh size.
        int interval = Math.Max(1, (triangles + 255) / 256);
        for (int triangle = 0; triangle < triangles; triangle += interval)
        {
            int i = triangle * 3;
            var a = Vertex(vertices, indices[i], scale);
            var b = Vertex(vertices, indices[i + 1], scale);
            var c = Vertex(vertices, indices[i + 2], scale);
            if (!Finite(a) || !Finite(b) || !Finite(c)) continue;
            context.DrawLine(a, b);
            context.DrawLine(b, c);
            context.DrawLine(c, a);
        }

        static Vector3 Vertex(ReadOnlySpan<float> values, uint index, Vector3d scale)
        {
            int i = (int)index * Mesh.FloatsPerVertex;
            return new((float)(values[i] * scale.X), (float)(values[i + 1] * scale.Y), (float)(values[i + 2] * scale.Z));
        }
    }

    private static void DrawTerrainCollider(TerrainCollider collider, EditorGizmoContext context, Vector3d scale)
    {
        if (collider.Terrain is not { } asset || scale.X <= 0 || scale.Y <= 0 || scale.Z <= 0) return;
        int quads = asset.Settings.TileQuads;
        if (collider.gameObject.Scene?.World?.Kind == WorldKind.Runtime)
        {
            foreach (var tile in collider.ResidentTiles)
                DrawPatch(tile.X * quads, tile.Z * quads, (tile.X + 1) * quads, (tile.Z + 1) * quads, 4);
        }
        else DrawPatch(0, 0, asset.SamplesX - 1, asset.SamplesZ - 1, 32);

        void DrawPatch(int x, int z, int toX, int toZ, int segments)
        {
            Edge(x, z, toX, z, segments);
            Edge(toX, z, toX, toZ, segments);
            Edge(toX, toZ, x, toZ, segments);
            Edge(x, toZ, x, z, segments);
        }
        void Edge(int ax, int az, int bx, int bz, int segments)
        {
            var previous = Sample(ax, az);
            for (int index = 1; index <= segments; index++)
            {
                double t = (double)index / segments;
                var next = Sample(ax + (bx - ax) * t, az + (bz - az) * t);
                if (Finite(previous) && Finite(next)) context.DrawLine(previous, next);
                previous = next;
            }
        }
        Vector3 Sample(double x, double z) => new((float)(x * asset.Settings.SampleSpacing * scale.X),
            (float)(asset.SampleHeight(x, z) * scale.Y), (float)(z * asset.Settings.SampleSpacing * scale.Z));
    }

    private static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);

    internal static void DrawCamera(Camera camera, EditorGizmoContext context)
    {
        if (!context.IsSelected || !camera.isActiveAndEnabled || camera.transform == null) return;
        CameraProjectionParameters lens;
        try
        {
            double aspect;
            if (camera.TargetTexture is { } target)
            {
                if (!target.IsValid || target.Width > 8192 || target.Height > 8192) return;
                // Camera render targets use their entire output, as in SceneCameraRenderData.
                aspect = target.Width / (double)target.Height;
            }
            else
            {
                if (!camera.ViewportRect.IsValid) return;
                aspect = context.GameViewportWidth > 0 && context.GameViewportHeight > 0
                    ? context.GameViewportWidth / (double)context.GameViewportHeight : camera.Aspect;
                aspect *= camera.ViewportRect.Width / (double)camera.ViewportRect.Height;
            }
            if (!double.IsFinite(aspect) || aspect <= 0 || aspect > float.MaxValue) return;
            lens = camera.GetProjectionParameters((float)aspect);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException) { return; }

        Span<Vector3> corners = stackalloc Vector3[8];
        for (int plane = 0; plane < 2; ++plane)
        {
            double z = plane == 0 ? lens.NearClip : lens.FarClip;
            double extentScale = lens.Projection == CameraProjection.Orthographic ? 1 : z;
            for (int i = 0; i < 4; ++i)
            {
                double x = (lens.CenterX + (i is 0 or 3 ? -lens.HalfWidth : lens.HalfWidth)) * extentScale;
                double y = (lens.CenterY + (i < 2 ? -lens.HalfHeight : lens.HalfHeight)) * extentScale;
                var point = new Vector3((float)x, (float)y, (float)z);
                if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)) return;
                corners[plane * 4 + i] = point;
            }
        }
        Prepare(context, CameraColor);
        for (int i = 0; i < 4; ++i)
        {
            context.DrawLine(corners[i], corners[(i + 1) % 4]);
            context.DrawLine(corners[4 + i], corners[4 + (i + 1) % 4]);
            context.DrawLine(corners[i], corners[4 + i]);
        }
    }

    internal static void DrawLight(Light light, EditorGizmoContext context)
    {
        if (!context.IsSelected || !light.isActiveAndEnabled || light.transform == null) return;
        Prepare(context, LightColor);
        switch (light.Type)
        {
            case LightType.Directional:
                context.DrawCircle(Vector3.Zero, Vector3.UnitZ, 0.35f);
                Arrow(context, new(0, 0, 0.35f), new(0, 0, 2.35f), 0.25f);
                for (int i = 0; i < 4; ++i)
                {
                    double angle = i * Math.PI * 0.5;
                    var start = new Vector3((float)Math.Cos(angle) * 0.6f, (float)Math.Sin(angle) * 0.6f, 0);
                    Arrow(context, start, start + Vector3.UnitZ * 1.75f, 0.16f);
                }
                break;
            case LightType.Point:
                context.DrawWireSphere(Vector3.Zero, light.Range, 48);
                break;
            case LightType.Spot:
                if (light.InnerSpotAngle > light.OuterSpotAngle) return;
                Cone(context, light.Range, light.OuterSpotAngle);
                if (light.InnerSpotAngle > 0 && light.InnerSpotAngle != light.OuterSpotAngle)
                {
                    context.PackedColor = InnerConeColor;
                    Cone(context, light.Range, light.InnerSpotAngle);
                }
                break;
        }
    }

    private static void Prepare(EditorGizmoContext context, uint color)
    {
        // Lens dimensions and light ranges are world units and do not inherit nonuniform object scale.
        context.UseTransformScale = false;
        context.PackedColor = color;
        context.WidthPixels = 1.4f;
        context.DepthTest = true;
    }

    private static void Arrow(EditorGizmoContext context, Vector3 start, Vector3 end, float head)
    {
        context.DrawLine(start, end);
        var basePoint = end - Vector3.UnitZ * head;
        context.DrawLine(end, basePoint + Vector3.UnitX * head * 0.55f);
        context.DrawLine(end, basePoint - Vector3.UnitX * head * 0.55f);
        context.DrawLine(end, basePoint + Vector3.UnitY * head * 0.55f);
        context.DrawLine(end, basePoint - Vector3.UnitY * head * 0.55f);
    }

    private static void Cone(EditorGizmoContext context, float range, float fullAngle)
    {
        double halfAngle = fullAngle * Math.PI / 360;
        float z = (float)(range * Math.Cos(halfAngle)), radius = (float)(range * Math.Sin(halfAngle));
        if (radius == 0) { context.DrawLine(Vector3.Zero, new(0, 0, range)); return; }
        context.DrawCircle(new(0, 0, z), Vector3.UnitZ, radius, 48);
        for (int axis = 0; axis < 4; ++axis)
        {
            double azimuth = axis * Math.PI * 0.5;
            float x = (float)Math.Cos(azimuth), y = (float)Math.Sin(azimuth);
            context.DrawLine(Vector3.Zero, new(x * radius, y * radius, z));
            // Range is radial in the lighting shader, so show its spherical cap rather than
            // extending a flat cone beyond the light's attenuation sphere.
            var previous = new Vector3(0, 0, range);
            for (int segment = 1; segment <= 12; ++segment)
            {
                double angle = halfAngle * segment / 12;
                var next = new Vector3(x * (float)(range * Math.Sin(angle)), y * (float)(range * Math.Sin(angle)),
                    (float)(range * Math.Cos(angle)));
                context.DrawLine(previous, next); previous = next;
            }
        }
    }
}
