using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor.Panels;

internal static class CameraInspector
{
    private static readonly CameraClearFlags[] AppClearModes =
        [CameraClearFlags.Skybox, CameraClearFlags.SolidColor, CameraClearFlags.DepthOnly, CameraClearFlags.Nothing];
    private static readonly Color DefaultClearColor = new(0.1f, 0.1f, 0.15f);

    internal static void Draw(Camera camera, IComponentInspectorFields fields) =>
        Draw(camera, fields, () => ProjectSettings.DefaultLayerNames);

    internal static void DrawApp(AppCamera camera, IComponentInspectorFields fields) =>
        DrawApp(camera, fields, () => ProjectSettings.DefaultLayerNames);

    internal static void Draw(Camera camera, IComponentInspectorFields fields, Func<IReadOnlyList<string>> layers)
    {
        fields.Toggle("Enabled", () => camera.enabled, value => camera.enabled = value);
        DrawMainCamera(fields, () => camera.IsMainCamera, value => camera.IsMainCamera = value, camera.MakeMain);

        var projection = fields.Foldout("Projection", expanded: true);
        Pick(projection, "Projection", () => camera.Projection, value =>
        {
            camera.Projection = value;
            fields.RefreshValues();
        });
        var perspective = projection.Subsection(() => !camera.IsOrthographic);
        Pick(perspective, "FOV Axis", () => camera.FieldOfViewAxis, value =>
        {
            camera.FieldOfViewAxis = value;
            perspective.RefreshValues();
        });
        Float(perspective, "Field of View (°)", () => camera.GetLensFieldOfView(camera.FieldOfViewAxis), value =>
        {
            camera.SetLensFieldOfView(value, camera.FieldOfViewAxis);
            if (camera.UsePhysicalProperties)
                perspective.RefreshValues();
        }, minimum: 0.01f, maximum: 179.99f);
        perspective.Toggle("Physical Camera", () => camera.UsePhysicalProperties, value =>
        {
            camera.UsePhysicalProperties = value;
            fields.RefreshValues();
        });
        var physical = perspective.Subsection(() => camera.UsePhysicalProperties);
        DrawPhysical(camera, physical.Foldout("Physical Properties", expanded: true), perspective.RefreshValues);
        Float(projection.Subsection(() => camera.IsOrthographic), "Orthographic Size", () => camera.OrthographicSize,
            value => camera.OrthographicSize = value, minimum: float.Epsilon);
        DrawClipPlanes(projection, () => camera.NearClip, () => camera.FarClip,
            value => camera.NearClip = value, value => camera.FarClip = value);
        Float(projection, "Default Aspect", () => camera.Aspect, value =>
        {
            camera.Aspect = value;
            perspective.RefreshValues();
        }, minimum: float.Epsilon);
        var environment = fields.Foldout("Environment", expanded: true);
        DrawClear(environment, Enum.GetValues<CameraClearFlags>(), () => camera.ClearFlags, value => camera.ClearFlags = value,
            () => camera.ClearColor, value => camera.ClearColor = value);

        var output = fields.Foldout("Output", expanded: true);
        DrawOutput(output, () => camera.ViewportRect, value => camera.ViewportRect = value,
            () => camera.Depth, value => camera.Depth = value,
            () => camera.TargetDisplay, value => camera.TargetDisplay = value);
        DrawTarget(camera, output, perspective.RefreshValues);
        output.Toggle("Allow HDR Output", () => camera.AllowHdrOutput, value => camera.AllowHdrOutput = value);
        output.Toggle("Allow XR Rendering", () => camera.AllowXrRendering, value => camera.AllowXrRendering = value);
        Pick(output, "Target Eye", () => camera.TargetEye, value => camera.TargetEye = value);
        output.Message("Select a display in Game View to preview its cameras. HDR display output and XR controls are saved for compatible output backends.");

        var rendering = fields.Foldout("Rendering", expanded: true);
        rendering.Mask("Culling Mask", layers, () => camera.CullingMask, value => camera.CullingMask = value);
        Pick(rendering, "Render Type", () => camera.RenderType, value => camera.RenderType = value);
        rendering.Toggle("Clear Depth", () => camera.ClearDepth, value => camera.ClearDepth = value);
        Pick(rendering, "Rendering Path", () => camera.RenderingPath, value => camera.RenderingPath = value);
        Integer(rendering, "Renderer", () => camera.RendererIndex, value => camera.RendererIndex = value, -1, int.MaxValue);
        rendering.Toggle("Occlusion Culling", () => camera.UseOcclusionCulling, value => camera.UseOcclusionCulling = value);
        rendering.Toggle("Render Shadows", () => camera.RenderShadows, value => camera.RenderShadows = value);
        rendering.Toggle("HDR", () => camera.AllowHdr, value => camera.AllowHdr = value);
        rendering.Toggle("MSAA", () => camera.AllowMsaa, value => camera.AllowMsaa = value);
        rendering.Toggle("Dynamic Resolution", () => camera.AllowDynamicResolution,
            value => camera.AllowDynamicResolution = value);
        Pick(rendering, "Opaque Texture", () => camera.OpaqueTexture, value => camera.OpaqueTexture = value);
        Pick(rendering, "Depth Texture", () => camera.DepthTexture, value => camera.DepthTexture = value);
        rendering.Message("Rendering Path, Renderer, occlusion, shadows, dynamic resolution and camera texture requests are saved for pipeline support.");

        DrawStack(camera, fields.Foldout("Camera Stack"));
        DrawPostProcessing(camera, fields.Foldout("Post-processing"));
        var volumes = fields.Foldout("Volumes");
        Pick(volumes, "Volume Update Mode", () => camera.VolumeUpdateMode, value => camera.VolumeUpdateMode = value);
        volumes.Mask("Volume Mask", layers, () => camera.VolumeMask, value => camera.VolumeMask = value);
        DrawVolumeTrigger(camera, volumes);
        volumes.Message("Volume settings are saved for a volume-enabled pipeline.");

    }

    internal static void DrawApp(AppCamera camera, IComponentInspectorFields fields, Func<IReadOnlyList<string>> layers)
    {
        fields.Toggle("Enabled", () => camera.enabled, value => camera.enabled = value);
        DrawMainCamera(fields, () => camera.IsMainCamera, value => camera.IsMainCamera = value, camera.MakeMain);
        var projection = fields.Foldout("Orthographic View", expanded: true);
        Float(projection, "View Height", () => camera.ViewHeight, value => camera.ViewHeight = value, minimum: float.Epsilon);
        Float(projection, "Zoom", () => camera.Zoom, value => camera.Zoom = value, minimum: float.Epsilon);
        Float(projection, "Default Aspect", () => camera.Aspect, value => camera.Aspect = value, minimum: float.Epsilon);
        DrawClipPlanes(projection, () => camera.NearClip, () => camera.FarClip,
            value => camera.NearClip = value, value => camera.FarClip = value);

        var output = fields.Foldout("Output", expanded: true);
        DrawClear(output, AppClearModes, () => camera.ClearFlags, value => camera.ClearFlags = value,
            () => camera.ClearColor, value => camera.ClearColor = value);
        output.Mask("Culling Mask", layers, () => camera.CullingMask, value => camera.CullingMask = value);
        DrawOutput(output, () => camera.ViewportRect, value => camera.ViewportRect = value,
            () => camera.Depth, value => camera.Depth = value,
            () => camera.TargetDisplay, value => camera.TargetDisplay = value);
    }

    private static void DrawPhysical(Camera camera, IComponentInspectorFields fields, Action refreshProjection)
    {
        Pick(fields, "Sensor Type", () => camera.Physical.SensorType, value => UpdateLens(() => camera.Physical.SensorType = value));
        Float(fields, "Sensor Width (mm)", () => camera.Physical.SensorWidth,
            value => UpdateLens(() => camera.Physical.SensorWidth = value), minimum: 0.001f);
        Float(fields, "Sensor Height (mm)", () => camera.Physical.SensorHeight,
            value => UpdateLens(() => camera.Physical.SensorHeight = value), minimum: 0.001f);
        Float(fields, "Focal Length (mm)", () => camera.Physical.FocalLength,
            value => UpdateLens(() => camera.Physical.FocalLength = value), minimum: 0.001f);
        Float(fields, "Lens Shift X", () => camera.Physical.LensShiftX, value => camera.Physical.LensShiftX = value);
        Float(fields, "Lens Shift Y", () => camera.Physical.LensShiftY, value => camera.Physical.LensShiftY = value);
        Pick(fields, "Gate Fit", () => camera.Physical.GateFit, value => UpdateLens(() => camera.Physical.GateFit = value));
        Integer(fields, "ISO", () => camera.Physical.Iso, value => camera.Physical.Iso = value, 1, int.MaxValue);
        Pick(fields, "Shutter Display Unit", () => camera.Physical.ShutterSpeedUnit, value =>
        {
            camera.Physical.ShutterSpeedUnit = value;
            fields.RefreshValues();
        });
        fields.Number("Shutter Speed", () => InSeconds() ? camera.Physical.ShutterSpeed : 1d / camera.Physical.ShutterSpeed,
            value => WriteFloat(InSeconds() ? value : 1d / value, float.Epsilon, float.MaxValue,
                seconds => camera.Physical.ShutterSpeed = seconds), "Enter a positive shutter speed.");
        Float(fields, "Aperture (f-stop)", () => camera.Physical.Aperture, value => camera.Physical.Aperture = value, 0.7f, 32);
        Float(fields, "Focus Distance", () => camera.Physical.FocusDistance, value => camera.Physical.FocusDistance = value,
            minimum: float.Epsilon);
        Integer(fields, "Blade Count", () => camera.Physical.BladeCount, value => camera.Physical.BladeCount = value, 3, 11);
        Float(fields, "Curvature Min", () => camera.Physical.CurvatureMin, value => camera.Physical.CurvatureMin = value, 0.7f, 32);
        Float(fields, "Curvature Max", () => camera.Physical.CurvatureMax, value => camera.Physical.CurvatureMax = value, 0.7f, 32);
        Float(fields, "Barrel Clipping", () => camera.Physical.BarrelClipping, value => camera.Physical.BarrelClipping = value, 0, 1);
        Float(fields, "Anamorphism", () => camera.Physical.Anamorphism, value => camera.Physical.Anamorphism = value, -1, 1);
        fields.Message("ISO, shutter speed and aperture drive exposure with Post-processing enabled. Focus distance and aperture shape are saved for depth-of-field support.");

        bool InSeconds() => camera.Physical.ShutterSpeedUnit == CameraShutterSpeedUnit.Seconds;

        void UpdateLens(Action write)
        {
            write();
            fields.RefreshValues();
            refreshProjection();
        }
    }

    private static void DrawPostProcessing(Camera camera, IComponentInspectorFields fields)
    {
        fields.Toggle("Post-processing", () => camera.PostProcessing, value => camera.PostProcessing = value);
        Pick(fields, "Anti-aliasing", () => camera.Antialiasing, value => camera.Antialiasing = value);
        Pick(fields, "SMAA Quality", () => camera.SmaaQuality, value => camera.SmaaQuality = value);
        Pick(fields, "TAA Quality", () => camera.TaaQuality, value => camera.TaaQuality = value);
        Float(fields, "TAA Sharpening", () => camera.TaaContrastAdaptiveSharpening,
            value => camera.TaaContrastAdaptiveSharpening = value, 0, 1);
        Float(fields, "TAA Base Blend Factor", () => camera.TaaBaseBlendFactor, value => camera.TaaBaseBlendFactor = value, 0.60f, 0.98f);
        Float(fields, "TAA Jitter Scale", () => camera.TaaJitterScale, value => camera.TaaJitterScale = value, 0, 1);
        Float(fields, "TAA Mip Bias", () => camera.TaaMipBias, value => camera.TaaMipBias = value, -1, 0);
        Float(fields, "TAA Variance Clamp Scale", () => camera.TaaVarianceClampScale,
            value => camera.TaaVarianceClampScale = value, 0.60f, 1.20f);
        fields.Toggle("Stop NaNs", () => camera.StopNaNs, value => camera.StopNaNs = value);
        fields.Toggle("Dithering", () => camera.Dithering, value => camera.Dithering = value);
        fields.Message("The current pipeline supports FXAA, Stop NaNs and dithering. SMAA, TAA and volume post-processing require additional passes.");
    }

    private static void DrawTarget(Camera camera, IComponentInspectorFields fields, Action refreshProjection)
    {
        fields.Toggle("Target Texture", () => camera.TargetTexture != null, enabled =>
        {
            camera.TargetTexture = enabled ? new CameraRenderTarget(CreateTargetName(camera), 1280, 720) : null;
            fields.RefreshValues();
            refreshProjection();
        });
        var target = fields.Subsection(() => camera.TargetTexture != null);
        target.Text("Target Name", () => camera.TargetTexture?.Name ?? "", name =>
        {
            if (camera.TargetTexture is not { } current || string.IsNullOrWhiteSpace(name))
                return false;
            camera.TargetTexture = current with { Name = name.Trim() };
            return true;
        }, "Enter the render target name.");
        Integer(target, "Target Width", () => camera.TargetTexture?.Width ?? 1280, value =>
        {
            if (camera.TargetTexture is { } current)
            {
                camera.TargetTexture = current with { Width = value };
                refreshProjection();
            }
        }, 1, 8192);
        Integer(target, "Target Height", () => camera.TargetTexture?.Height ?? 720, value =>
        {
            if (camera.TargetTexture is { } current)
            {
                camera.TargetTexture = current with { Height = value };
                refreshProjection();
            }
        }, 1, 8192);
    }

    private static string CreateTargetName(Camera camera)
    {
        string baseName = $"{camera.gameObject?.Name ?? "Camera"} Output";
        if (camera.gameObject?.Scene is not { } scene)
            return baseName;
        var names = scene.Objects.SelectMany(owner => owner.GetComponents<Camera>())
            .Select(other => other.TargetTexture?.Name).ToHashSet(StringComparer.Ordinal);
        string name = baseName;
        for (int index = 2; names.Contains(name); index++)
            name = $"{baseName} {index}";
        return name;
    }

    private static void DrawStack(Camera camera, IComponentInspectorFields fields)
    {
        var entries = fields.Subsection();
        var choices = (camera.gameObject?.Scene?.Objects ?? [])
            .SelectMany(owner => owner.GetComponents<Camera>())
            .Where(candidate => candidate != camera && candidate.RenderType == CameraRenderType.Overlay)
            .Select(candidate => new CameraOption(candidate))
            .ToArray();
        CameraOption? selection = choices.FirstOrDefault();
        if (selection != null)
        {
            fields.Choice("Overlay Camera", choices, () => selection, value => selection = value);
            fields.Button("Camera Stack", "Add Overlay", () =>
            {
                if (selection is { Camera: var overlay } && !camera.CameraStack.Contains(overlay))
                    camera.CameraStack.Add(overlay);
                Refresh();
            });
        }
        else
        {
            fields.Message("Set another Camera to Overlay to add it here.");
        }
        Refresh();

        void Refresh()
        {
            entries.Clear();
            for (int index = 0; index < camera.CameraStack.Count; index++)
            {
                int slot = index;
                var overlay = camera.CameraStack[slot];
                var row = entries.Foldout($"{slot + 1}. {overlay.gameObject?.Name ?? overlay.Name}");
                if (slot > 0)
                    row.Button("Order", "Move Up", () =>
                    {
                        (camera.CameraStack[slot - 1], camera.CameraStack[slot]) =
                            (camera.CameraStack[slot], camera.CameraStack[slot - 1]);
                        Refresh();
                    });
                row.Button("Overlay", "Remove", () =>
                {
                    camera.CameraStack.RemoveAt(slot);
                    Refresh();
                });
            }
        }
    }

    private static void DrawVolumeTrigger(Camera camera, IComponentInspectorFields fields)
    {
        TriggerOption[] choices = [new(null), .. (camera.gameObject?.Scene?.Objects ?? [])
            .Where(owner => owner.Transform != null).Select(owner => new TriggerOption(owner.Transform))];
        fields.Choice("Volume Trigger", choices,
            () => choices.FirstOrDefault(option => option.Transform == camera.VolumeTrigger) ?? choices[0],
            option => camera.VolumeTrigger = option.Transform);
    }

    private static void DrawMainCamera(IComponentInspectorFields fields, Func<bool> read, Action<bool> write, Action makeMain)
    {
        fields.Toggle("Main Camera", read, write);
        fields.Button("Main Camera", "Set as Main", () =>
        {
            makeMain();
            fields.RefreshValues();
        });
    }

    private static void DrawClipPlanes(IComponentInspectorFields fields, Func<float> near, Func<float> far,
        Action<float> writeNear, Action<float> writeFar)
    {
        fields.FloatNumber("Near Clip", near, value =>
            WriteFloat(value, float.Epsilon, MathF.BitDecrement(far()), writeNear), "Enter a positive near plane below Far Clip.");
        fields.FloatNumber("Far Clip", far, value =>
            WriteFloat(value, MathF.BitIncrement(near()), float.MaxValue, writeFar), "Enter a far plane above Near Clip.");
    }

    private static void DrawClear(IComponentInspectorFields fields, IReadOnlyList<CameraClearFlags> modes,
        Func<CameraClearFlags> mode, Action<CameraClearFlags> writeMode, Func<float[]> color, Action<float[]> writeColor)
    {
        fields.Choice("Clear Flags", modes, mode, writeMode);
        fields.ColorField("Background", ReadColor, value => writeColor((float[])ColorSerialization.RgbaArray.FromColor(value)));

        Color ReadColor() => color() is { Length: >= 4 } channels
            ? new Color(FiniteOrDefault(channels[0], DefaultClearColor.R), FiniteOrDefault(channels[1], DefaultClearColor.G),
                FiniteOrDefault(channels[2], DefaultClearColor.B), FiniteOrDefault(channels[3], DefaultClearColor.A))
            : DefaultClearColor;

        static float FiniteOrDefault(float value, float fallback) => float.IsFinite(value) ? value : fallback;
    }

    private static void DrawOutput(IComponentInspectorFields fields, Func<CameraViewportRect> read, Action<CameraViewportRect> write,
        Func<float> depth, Action<float> writeDepth, Func<int> display, Action<int> writeDisplay)
    {
        var viewport = fields.Foldout("Viewport Rect", expanded: true);
        ViewportChannel("X", value => value.X, (value, next) => value with { X = next }, position: true);
        ViewportChannel("Y", value => value.Y, (value, next) => value with { Y = next }, position: true);
        ViewportChannel("Width", value => value.Width, (value, next) => value with { Width = next }, position: false);
        ViewportChannel("Height", value => value.Height, (value, next) => value with { Height = next }, position: false);
        Float(fields, "Depth", depth, writeDepth);
        string[] displays = Enumerable.Range(1, 8).Select(value => $"Display {value}").ToArray();
        fields.Choice("Target Display", displays, () => displays[Math.Clamp(display(), 0, displays.Length - 1)],
            value => writeDisplay(Array.IndexOf(displays, value)));

        void ViewportChannel(string label, Func<CameraViewportRect, float> get,
            Func<CameraViewportRect, float, CameraViewportRect> set, bool position)
        {
            viewport.FloatNumber(label, () => get(read()), input =>
            {
                float value = (float)input;
                if (value < (position ? 0 : float.Epsilon) || value > 1)
                    return false;
                var next = set(read(), value);
                if (next.X + next.Width > 1 || next.Y + next.Height > 1)
                    return false;
                write(next);
                return true;
            }, "Enter a normalized value that keeps the viewport inside the output.");
        }
    }

    private static void Pick<T>(IComponentInspectorFields fields, string label, Func<T> read, Action<T> write) where T : struct, Enum =>
        fields.Choice(label, Enum.GetValues<T>(), read, write);

    private static void Float(IComponentInspectorFields fields, string label, Func<float> read, Action<float> write,
        float minimum = -float.MaxValue, float maximum = float.MaxValue) =>
        fields.FloatNumber(label, read, value => WriteFloat(value, minimum, maximum, write),
            $"Enter a number from {minimum:G} to {maximum:G}.");

    private static bool WriteFloat(double input, float minimum, float maximum, Action<float> write)
    {
        var value = (float)input;
        if (!float.IsFinite(value) || value < minimum || value > maximum)
            return false;
        write(value);
        return true;
    }

    private static void Integer(IComponentInspectorFields fields, string label, Func<int> read, Action<int> write, int minimum, int maximum) =>
        fields.Number(label, () => read(), value =>
        {
            if (value != Math.Truncate(value) || value < minimum || value > maximum)
                return false;
            write((int)value);
            return true;
        }, $"Enter a whole number from {minimum} to {maximum}.");

    private sealed record CameraOption(Camera Camera)
    {
        public override string ToString() => Camera.gameObject?.Name ?? Camera.Name;
    }

    private sealed record TriggerOption(Transform? Transform)
    {
        public override string ToString() => Transform?.gameObject?.Name ?? "Camera Transform";
    }
}
