using System.Runtime.InteropServices;
using System.Text;
using BladeEngine;

namespace BladeEditor.Projects;

// Capture the resolved renderables, not the authoring graph, project files or executable components.
internal static class WebPlayerScene
{
    internal static void Write(Scene scene, string file, string navigation, IProgress<string> log, CancellationToken token,
        WebPlayback playback)
    {
        var ids = scene.Objects.Select((owner, i) => (owner, i)).ToDictionary(x => x.owner, x => x.i);
        var runtime = playback.SceneData(scene, ids);
        var camera = scene.MainCamera;
        var origin = camera?.Position ?? Vector3d.Zero;
        var components = scene.Objects.Where(o => o.ActiveInHierarchy)
            .SelectMany(o => o.Components).Where(c => c.enabled).ToArray();
        foreach (var terrain in components.OfType<TerrainRenderer>())
            if (terrain.SourceError is { } error)
                throw new InvalidDataException($"Cannot load terrain '{terrain.SourceFile}': {error}");

        var sun = components.OfType<Light>().FirstOrDefault(l => l.Type == LightType.Directional);
        var sky = camera == null || camera.ClearFlags == CameraClearFlags.Skybox
            ? components.OfType<RenderEnvironment>().FirstOrDefault() : null;
        var meshes = new List<object>();
        var textures = new List<object>();
        var draws = new List<object>();
        var geometryIds = new Dictionary<Mesh, int>(ReferenceEqualityComparer.Instance);
        var textureIds = new Dictionary<MaterialTextureData, int>();
        var fallback = new Material();
        int Geometry(Mesh mesh)
        {
            if (geometryIds.TryGetValue(mesh, out int existing)) return existing;
            int index = meshes.Count;
            geometryIds.Add(mesh, index);
            meshes.Add(new
            {
                vertices = MemoryMarshal.AsBytes(mesh.Vertices.Span).ToArray(),
                indices = MemoryMarshal.AsBytes(mesh.Indices.Span).ToArray(),
                normals = MemoryMarshal.AsBytes(mesh.Normals.Span).ToArray()
            });
            return index;
        }
        foreach (var draw in scene.CollectRenderables().OfType<MeshRenderer>())
        {
            token.ThrowIfCancellationRequested();
            if (camera != null && !camera.RendersLayer(draw.gameObject.Layer)) continue;
            if (draw.Mesh is not { VertexCount: > 0 } mesh) continue;
            var material = draw.Material ?? fallback;
            if (material.Topology == PrimitiveTopology.PatchList)
            {
                log.Report($"Skipping tessellated mesh '{mesh.Name}'.");
                continue;
            }
            int geometry = Geometry(mesh);
            int texture = -1;
            var reference = material.GetTexture(MaterialTextureSlot.BaseColor);
            if (material.GetTextureData(MaterialTextureSlot.BaseColor) is { } pixels)
            {
                if (!textureIds.TryGetValue(pixels, out texture))
                {
                    texture = textures.Count;
                    textureIds.Add(pixels, texture);
                    textures.Add(new { width = pixels.Width, height = pixels.Height, pixels = pixels.Rgba8.ToArray() });
                }
            }
            else if (reference.AssetId != Guid.Empty)
                log.Report($"Using base color without texture for '{material.Name}'.");

            // Preserve precision in large worlds by subtracting the double-precision origin first.
            var matrix = draw.GetWorldMatrix();
            var position = draw.transform!.Position - origin;
            matrix.M03 = (float)position.X;
            matrix.M13 = (float)position.Y;
            matrix.M23 = (float)position.Z;
            draws.Add(new
            {
                node = ids[draw.gameObject], geometry, matrix = matrix.ToArray(), topology = material.Topology, cull = material.CullMode,
                depthTest = material.DepthTest, depthWrite = material.DepthWrite, blend = material.BlendEnabled,
                color = material.Color, unlit = material.ShadingModel == MaterialShadingModel.Unlit,
                emission = material.Emission, metallic = material.Metallic, roughness = material.Roughness,
                cutoff = material.AlphaClip ? material.AlphaCutoff : -1,
                texture, srgb = reference.ColorSpace == TextureColorSpace.SRgb, uv = material.UVTilingOffset
            });
        }

        if (draws.Count == 0) log.Report($"'{scene.Name}' has no visible mesh. Only the background will be shown.");
        if (camera == null) log.Report($"No active camera in '{scene.Name}'. Framing the visible geometry.");
        var lens = camera?.GetProjectionParameters(camera.Aspect > 0 ? camera.Aspect : 1);
        var primitives = playback.Primitives.ToDictionary(p => (int)p, p => Geometry(Mesh.CreatePrimitive(p)));
        var data = new
        {
            meshes, textures, draws, runtime, primitives, origin = Vector(origin),
            camera = camera == null ? null : new
            {
                forward = Vector(camera.transform!.Forward), up = Vector(camera.transform.Up),
                near = camera.NearClip, far = camera.FarClip, ortho = camera.IsOrthographic,
                halfHeight = lens!.Value.HalfHeight, shift = new[] { lens.Value.CenterX, lens.Value.CenterY }
            },
            clear = camera?.ClearColor ?? [0.075f, 0.095f, 0.14f, 1f],
            sky = sky == null ? null : new
            {
                zenith = sky.ZenithColor, horizon = sky.HorizonColor, ground = sky.GroundColor,
                intensity = sky.SkyIntensity
            },
            light = sun == null ? null : new
            {
                direction = Vector(-sun.transform!.Forward), color = sun.Color, intensity = sun.Intensity
            },
            ambient = sky?.AmbientIntensity ?? 0.24f
        };

        log.Report($"{scene.Name}: {draws.Count} draws, {meshes.Count} meshes, {textures.Count} textures.");
        using var stream = File.Create(file);
        stream.Write(Encoding.UTF8.GetBytes($$"""
            <!doctype html>
            <html><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            {{playback.Head(scene.Name)}}
            <style>
              body { margin:0; background:#10131a; color:white; font:14px system-ui,sans-serif; }
              canvas { display:block; width:100vw; height:100vh; height:100dvh; touch-action:none; cursor:grab; }
              canvas:active { cursor:grabbing; }
              #controls { position:fixed; bottom:max(14px,env(safe-area-inset-bottom)); left:50%; transform:translateX(-50%);
                display:flex; background:#141b26e8; border:1px solid #ffffff30; border-radius:12px; padding:4px; gap:3px; }
              button { border:0; padding:9px 14px; font:inherit; color:inherit; background:none; border-radius:8px; cursor:pointer; }
              button:hover, button:focus-visible { background:#ffffff25; }
              #status { position:fixed; top:50%; left:50%; transform:translate(-50%,-50%); text-align:center; }
            </style></head><body>
            {{playback.StartupLogo()}}
            <canvas aria-label="3D scene" tabindex="0"></canvas>
            <div id="controls">
              <button id="reset" title="Reset camera (R)">Reset</button>
              <button id="frame" title="Frame visible meshes (F)">Frame</button>
              <button id="fullscreen">Fullscreen</button>
            </div>
            <div role="status" id="status">Loading 3D scene…</div>
            """));
        playback.WritePayload(stream, "blade-scene", data);
        stream.Write(Encoding.UTF8.GetBytes($"""
            {playback.Tags}
            <script src="player.js"></script>
            {navigation}
            </body></html>
            """));

        static double[] Vector(Vector3d v) => [v.X, v.Y, v.Z];
    }
}
