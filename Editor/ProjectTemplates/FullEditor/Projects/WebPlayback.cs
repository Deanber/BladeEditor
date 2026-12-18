using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BladeEngine;
using BladeEngine.App;
using Binding = BladeEngine.SceneTransfer.PlaybackBinding;

namespace BladeEditor.Projects;

internal sealed class WebPlayback(WebScriptCompiler compiler, Action<string> deploy, IProgress<string> log, bool encrypt,
    PlayerBranding branding, bool startup)
{
    internal readonly List<Binding> Bindings = [];
    private readonly List<string> _scripts = [];
    internal string Tags => string.Concat(_scripts.Select(name => $"<script src=\"{name}\"></script>"));
    internal bool Dynamic => Bindings.Count != 0;
    internal MeshPrimitive[] Primitives { get; private set; } = [];
    private bool _decoderEmitted;

    internal string Head(string defaultTitle)
    {
        var info = branding.Metadata;
        var title = info.UseProductTitle ? info.ProductName : defaultTitle;
        var icon = branding.Icon == null ? "" :
            $"""<link rel="icon" type="image/x-icon" href="data:image/x-icon;base64,{Convert.ToBase64String(branding.Icon)}">""";
        return $"""
            <title>{WebUtility.HtmlEncode(title)}</title>
            <meta name="application-name" content="{WebUtility.HtmlEncode(info.ProductName)}">
            <meta name="author" content="{WebUtility.HtmlEncode(info.CompanyName)}">
            <meta name="version" content="{WebUtility.HtmlEncode(info.Version)}">
            {icon}
            """;
    }

    internal string StartupLogo()
    {
        if (!startup || branding.Logo.Length == 0) return "";
        using var payload = new MemoryStream();
        WritePayload(payload, "blade-logo", branding.Logo);
        return $$"""
            <style>#blade-splash::backdrop { background:black }</style>
            <dialog id="blade-splash" style="padding:0;border:0;outline:0;background:black;max-width:100vw;max-height:100dvh">
              <img alt="" style="display:block;max-width:100vw;max-height:100dvh;object-fit:contain">
            </dialog>
            {{Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length)}}
            <script>
            (async () => {
              const dialog = document.getElementById("blade-splash"), payload = document.getElementById("blade-logo");
              dialog.showModal();
              const finish = () => { dialog.close(); dialog.remove(); };
              dialog.onclick = finish;
              dialog.onclose = () => dialog.remove();
              try {
                const data = payload.dataset.key ? await bladeReadPayload(payload) : JSON.parse(payload.textContent);
                const image = dialog.querySelector("img");
                await new Promise((resolve, reject) => {
                  image.onload = resolve;
                  image.onerror = reject;
                  image.src = "data:image/png;base64," + data;
                });
                if (!dialog.open) return;
                const duration = {{branding.Metadata.LogoMilliseconds}};
                image.animate([{opacity:0}, {opacity:1,offset:160/duration},
                  {opacity:1,offset:1-160/duration}, {opacity:0}], duration);
                setTimeout(finish, duration);
              } catch (error) { finish(); console.error(error); }
              finally { payload.remove(); }
            })();
            </script>
            """;
    }

    internal void Capture(Binding binding)
    {
        if (binding.Type.StartsWith("physics.jolt.", StringComparison.Ordinal))
        {
            var kind = binding.Type["physics.jolt.".Length..];
            if (kind == "terrainPhysicsAnchor") return; // The web player uses the exported terrain, without streaming.
            if (kind is not ("rigidBody" or "boxCollider" or "sphereCollider" or "capsuleCollider" or
                "cylinderCollider" or "terrainCollider" or "meshCollider" or "hingeJoint"))
                throw new InvalidDataException($"Web Player does not support {binding.Type} on entity {binding.Entity}.");
            if (kind.EndsWith("Collider", StringComparison.Ordinal) && Bindings.Any(b => b.Entity == binding.Entity &&
                b.Type.StartsWith("physics.jolt.") && b.Type.EndsWith("Collider", StringComparison.Ordinal)))
                throw new InvalidDataException($"Web Player needs a single collider on entity {binding.Entity}.");
            Bindings.Add(binding);
        }
        else if (binding.Type.StartsWith("script:") ||
            binding.Type is "bob" or "spin" or "model.node" or "model.animation")
            Bindings.Add(binding);
    }

    private void Script(string file)
    {
        deploy(file);
        _scripts.Add(file);
    }

    internal static void WriteJolt(string staged)
    {
        var assembly = typeof(WebPlayback).Assembly;
        using var source = assembly.GetManifestResourceStream("Jolt.jolt-physics.wasm-compat.js.gz")!;
        using var unzip = new GZipStream(source, CompressionMode.Decompress);
        using var reader = new StreamReader(unzip);
        // Use a classic script so local file:// builds work without a module server.
        string js = reader.ReadToEnd().Replace("import.meta.url", "document.baseURI")
            .Replace("export default Jolt;", "globalThis.BladeJolt = Jolt;");
        if (!js.Contains("globalThis.BladeJolt")) throw new InvalidDataException("Invalid Jolt module.");
        File.WriteAllText(Path.Combine(staged, "jolt.js"), js);
        using var license = assembly.GetManifestResourceStream("Jolt.LICENSE.txt")!;
        using var output = File.Create(Path.Combine(staged, "Jolt-LICENSE.txt"));
        license.CopyTo(output);
    }

    private object Prepare(object[] nodes, int camera, object[] animations, bool page)
    {
        var scripts = Bindings.Where(b => b.Type.StartsWith("script:")).Select(b => b.Type[7..]).ToArray();
        var code = scripts.Length == 0 ? null : compiler.Build(scripts);
        Primitives = code?.Primitives ?? [];
        bool physics = code?.Physics == true || Bindings.Any(b => b.Type.StartsWith("physics.jolt."));
        if (page && physics) throw new InvalidDataException("Page scripts cannot use 3D physics.");
        Script("playback.js");
        if (code != null) Script("scripts.js");
        if (animations.Length != 0) Script("animation.js");
        if (physics)
        {
            Script("jolt.js");
            Script("physics.js");
        }
        var bindings = Bindings.Where(b => !b.Type.StartsWith("model.")).Select(b => new
        {
            node = b.Entity, type = b.Type.StartsWith("physics.jolt.") ? b.Type["physics.jolt.".Length..] : b.Type,
            fields = b.Fields, links = b.Links
        });
        log.Report($"Web runtime • {scripts.Length} script(s), physics {(physics ? "on" : "off")}, {animations.Length} model animation(s).");
        return new { nodes, camera, bindings, code, physics, animations, page };
    }

    internal string Page(AppPage page)
    {
        if (!page.HasScripts) return "";
        var nodes = new List<object>();
        void Node(string name, string? script, int parent)
        {
            if (!string.IsNullOrWhiteSpace(script)) Capture(new(nodes.Count, "script:" + script, []));
            nodes.Add(new { name, parent, active = true });
        }
        Node(page.Title, page.Script, -1);
        foreach (var item in page.Elements) Node(item.Action ?? item.Text, item.Script, 0);
        var data = Prepare(nodes.ToArray(), -1, [], true);
        using var payload = new MemoryStream();
        WritePayload(payload, "blade-page", data);
        return Tags + Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length) +
            "<script>globalThis.bladePageReady = BladePlayback.startPage()</script>";
    }

    // Keep the data inline for file:// builds. Automatic protection only prevents
    // casual inspection. The browser necessarily receives a key for this entry.
    internal void WritePayload(Stream output, string id, object data)
    {
        if (!encrypt)
        {
            output.Write(Encoding.UTF8.GetBytes($"<script type=\"application/json\" id=\"{id}\">"));
            JsonSerializer.Serialize(output, data);
            output.Write("</script>"u8);
            return;
        }
        if (!_decoderEmitted)
        {
            deploy("payload.js");
            output.Write("<script src=\"payload.js\"></script>"u8);
            _decoderEmitted = true;
        }
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(gzip, data);
        int size = checked((int)compressed.Length);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] buffer = new byte[checked(12 + size + 16)];
        try
        {
            RandomNumberGenerator.Fill(buffer.AsSpan(0, 12));
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(buffer.AsSpan(0, 12), compressed.GetBuffer().AsSpan(0, size),
                buffer.AsSpan(12, size), buffer.AsSpan(^16), Encoding.UTF8.GetBytes(id));
            output.Write(Encoding.UTF8.GetBytes($"<script type=\"application/octet-stream\" data-key=\"{Convert.ToBase64String(key)}\" id=\"{id}\">"));
            using (var base64 = new CryptoStream(output, new ToBase64Transform(), CryptoStreamMode.Write, leaveOpen: true))
                base64.Write(buffer);
            output.Write("</script>"u8);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal object? SceneData(Scene scene, Dictionary<GameObject, int> ids)
    {
        if (!Dynamic) return null;
        int Id(GameObject? owner) => owner != null && ids.TryGetValue(owner, out var id) ? id : -1;
        var nodes = scene.Objects.Select(owner =>
        {
            var pose = owner.Transform!;
            return (object)new
            {
                name = owner.Name, parent = Id(owner.Parent), active = owner.ActiveSelf,
                p = Vector(pose.LocalPosition), q = Rotation(pose.LocalRotation), s = Vector(pose.LocalScale)
            };
        }).ToArray();
        var animations = Bindings.Where(b => b.Type == "model.animation").Select(b => Animation(b, scene, ids)).OfType<object>().ToArray();
        return Prepare(nodes, Id(scene.MainCamera?.gameObject), animations, false);
    }

    private object? Animation(Binding binding, Scene scene, Dictionary<GameObject, int> ids)
    {
        var fields = binding.Fields;
        if (!fields.TryGetValue("modelData", out var json) || string.IsNullOrEmpty(json.GetString())) return null;
        var model = JsonSerializer.Deserialize<ModelAnimationData>(json.GetString()!)!;
        ulong selected = fields.TryGetValue("ClipLocalId", out var clipId) ? clipId.GetUInt64() : 0;
        var clip = model.Clips.FirstOrDefault(c => c.LocalId == selected);
        if (clip == null) return null;
        var roots = Bindings.Where(b => b.Type == "model.animation").Select(b => b.Entity).ToHashSet();
        var nodeBindings = Bindings.Where(b => b.Type == "model.node").ToDictionary(b => b.Entity);
        var joints = new Dictionary<ulong, int>();
        var filters = new Dictionary<ulong, int>();
        var todo = new Stack<GameObject>(scene.Objects[binding.Entity].Children);
        while (todo.TryPop(out var owner))
        {
            int i = ids[owner];
            if (roots.Contains(i)) continue;
            if (nodeBindings.TryGetValue(i, out var node)) joints.TryAdd(node.Fields["LocalId"].GetUInt64(), i);
            if (owner.GetComponent<MeshFilter>()?.SharedMesh is { } mesh && mesh.AssetId == model.AssetId)
                filters.TryAdd(mesh.AssetLocalId, i);
            foreach (var child in owner.Children) todo.Push(child);
        }
        var tracks = clip.Tracks.Where(t => joints.ContainsKey(t.NodeId) && t.Frames.Length > 0).Select(t => new
        {
            node = joints[t.NodeId],
            frames = t.Frames.Select(f => new[] { f.X, f.Y, f.Z, f.Qx, f.Qy, f.Qz, f.Qw, f.Sx, f.Sy, f.Sz })
        });
        var skins = model.Skins.Where(s => filters.ContainsKey(s.LocalId) && s.Bones.All(b => joints.ContainsKey(b.NodeId)))
            .Select(s => new
            {
                node = filters[s.LocalId], bones = s.Bones.Select(b => new { node = joints[b.NodeId], bind = b.BindFromMesh }),
                joints = s.JointIndices, weights = s.Weights
            });
        return new { node = binding.Entity, duration = clip.Duration, loop = !fields.TryGetValue("Loop", out var loop) || loop.GetBoolean(), tracks, skins };
    }

    private static double[] Vector(Vector3d v) => [v.X, v.Y, v.Z];
    private static double[] Rotation(Quaterniond q) => [q.X, q.Y, q.Z, q.W];
}
