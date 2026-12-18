using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BladeEditor.Extensibility;

/// <summary>Static mesh geometry supplied by an import plugin, independent of the runtime scene model.</summary>
public sealed record ImportedMesh(string StableKey, string Name, float[] Vertices, uint[] Indices)
{
    /// <summary>Optional local-space XYZ normals, one per vertex.</summary>
    public float[]? Normals { get; init; }
    /// <summary>Optional local-space XYZW tangents, one per vertex, with W equal to +1 or -1.</summary>
    public float[]? Tangents { get; init; }
    public ulong NodeId { get; init; }
    public ImportedModelSkin? Skin { get; init; }
}

public sealed record ImportedModelNode(ulong Id, ulong ParentId, string Name, double[] LocalTransform);
public sealed record ImportedModelBone(ulong NodeId, double[] BindFromMesh);
public sealed record ImportedModelSkin(ImportedModelBone[] Bones, uint[] Indices, float[] Weights);
public sealed record ImportedModelClip(ulong Id, string Name, double Duration, ulong[] NodeIds, int FrameCount, double[] Transforms);
public sealed record ImportedModelHierarchy(IReadOnlyList<ImportedModelNode> Nodes, IReadOnlyList<ImportedMesh> Meshes,
    IReadOnlyList<ImportedModelClip> Clips);

/// <summary>Discovers native mesh importers in project and Editor plugin directories.</summary>
public static class ModelImporters
{
    private sealed record Manifest(string Id, string[] Extensions, string Library, string EntryPrefix, uint ApiVersion);
    private sealed record Plugin(string ManifestPath, Manifest Settings);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool Supports(string path, string? projectDirectory = null) => FindPlugin(path, projectDirectory) != null;

    public static IReadOnlyList<ImportedMesh> Import(string path, string? projectDirectory = null) =>
        ImportModelData(path, projectDirectory, hierarchy: false).Meshes;

    public static ImportedModelHierarchy ImportHierarchy(string path, string? projectDirectory = null) =>
        ImportModelData(path, projectDirectory, hierarchy: true);

    private static ImportedModelHierarchy ImportModelData(string path, string? projectDirectory, bool hierarchy)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("The model asset no longer exists.", path);
        var plugin = FindPlugin(path, projectDirectory)
            ?? throw new NotSupportedException($"No mesh importer plugin handles '{Path.GetExtension(path)}'.");
        string library = Path.Combine(Path.GetDirectoryName(plugin.ManifestPath)!, plugin.Settings.Library);
        if (!File.Exists(library)) throw new FileNotFoundException($"Model importer '{plugin.Settings.Id}' is not installed.", library);

        nint module;
        try
        {
            module = NativeLibrary.Load(library, typeof(ModelImporters).Assembly,
                DllImportSearchPath.SafeDirectories | DllImportSearchPath.UseDllDirectoryForDependencies);
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
        {
            throw new InvalidDataException($"Could not load model importer '{plugin.Settings.Id}': {error.Message}", error);
        }
        try
        {
            T Function<T>(string suffix) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(
                NativeLibrary.GetExport(module, plugin.Settings.EntryPrefix + "_" + suffix));
            var version = Function<GetApiVersion>("GetApiVersion");
            if (plugin.Settings.ApiVersion != 1 || version() != 1)
                throw new InvalidDataException($"Unsupported model importer API: {plugin.Settings.Id}.");
            var import = Function<ImportModel>(hierarchy ? "ImportHierarchy" : "Import");
            var getCount = Function<GetMeshCount>("GetMeshCount");
            var getMesh = Function<GetMesh>("GetMesh");
            var getNodeCount = hierarchy ? Function<GetMeshCount>("GetNodeCount") : null;
            var getNode = hierarchy ? Function<GetNode>("GetNode") : null;
            var getMeshNodeId = hierarchy ? Function<GetMeshNodeId>("GetMeshNodeId") : null;
            var getSkin = hierarchy ? Function<GetSkin>("GetMeshSkin") : null;
            var getClipCount = hierarchy ? Function<GetMeshCount>("GetClipCount") : null;
            var getClip = hierarchy ? Function<GetClip>("GetClip") : null;
            var getAttributes = NativeLibrary.TryGetExport(module, plugin.Settings.EntryPrefix + "_GetMeshAttributes", out var attributesExport)
                ? Marshal.GetDelegateForFunctionPointer<GetMeshAttributes>(attributesExport) : null;
            var free = Function<FreeModel>("Free");
            var error = Function<GetLastError>("GetLastError");
            string Error() => Marshal.PtrToStringUTF8(error()) is { Length: > 0 } message
                ? message : "The importer did not provide a diagnostic.";
            nint scene = import(path);
            if (scene == 0) throw new InvalidDataException($"Could not import '{Path.GetFileName(path)}': {Error()}");
            try
            {
                var nodes = new List<ImportedModelNode>();
                if (getNodeCount != null && getNode != null)
                {
                    uint nodeCount = getNodeCount(scene);
                    if (nodeCount is 0 or > 65536) throw new InvalidDataException("Invalid model hierarchy node count.");
                    for (uint index = 0; index < nodeCount; ++index)
                    {
                        if (getNode(scene, index, out var node) == 0 || node.Id == 0 || node.LocalTransform == 0)
                            throw new InvalidDataException($"Could not read imported model node {index}: {Error()}");
                        var matrix = new double[16];
                        Marshal.Copy(node.LocalTransform, matrix, 0, matrix.Length);
                        if (!Array.TrueForAll(matrix, double.IsFinite))
                            throw new InvalidDataException("An imported model node has a non-finite transform.");
                        nodes.Add(new(node.Id, node.ParentId, Marshal.PtrToStringUTF8(node.Name) ?? "Node", matrix));
                    }
                }
                var clips = new List<ImportedModelClip>();
                if (getClipCount != null && getClip != null)
                {
                    uint clipCount = getClipCount(scene);
                    if (clipCount > 65536) throw new InvalidDataException("Invalid model clip count.");
                    const long maximumSamples = 1_000_000;
                    long remaining = maximumSamples;
                    for (uint index = 0; index < clipCount; ++index)
                    {
                        if (getClip(scene, index, out var clip) == 0 || clip.Id == 0 ||
                            clip.NodeIds == 0 || clip.Transforms == 0 || clip.FrameCount == 0 || clip.TrackCount == 0 ||
                            !double.IsFinite(clip.Duration) || clip.Duration < 0 || clip.TrackCount > remaining / clip.FrameCount)
                            throw new InvalidDataException("An imported animation clip is invalid or exceeds the sample limit.");
                        long samples = (long)clip.FrameCount * clip.TrackCount;
                        remaining -= samples;
                        ulong[] nodeIds;
                        unsafe { nodeIds = new ReadOnlySpan<ulong>((void*)clip.NodeIds, (int)clip.TrackCount).ToArray(); }
                        var transforms = new double[checked((int)samples * 16)];
                        Marshal.Copy(clip.Transforms, transforms, 0, transforms.Length);
                        if (!Array.TrueForAll(transforms, double.IsFinite))
                            throw new InvalidDataException("An imported animation contains a non-finite transform.");
                        clips.Add(new(clip.Id, Marshal.PtrToStringUTF8(clip.Name) ?? "Animation", clip.Duration,
                            nodeIds, (int)clip.FrameCount, transforms));
                    }
                }
                uint count = getCount(scene);
                if (count > 65536 || !hierarchy && count == 0)
                    throw new InvalidDataException("The model contains no supported static meshes or too many submeshes.");
                var result = new List<ImportedMesh>((int)count);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                long totalBytes = 0;
                for (uint index = 0; index < count; index++)
                {
                    if (getMesh(scene, index, out var mesh) == 0)
                        throw new InvalidDataException($"Could not read imported mesh {index}: {Error()}");
                    if (mesh.Vertices == 0 || mesh.Indices == 0 || mesh.VertexCount is 0 or > 16000000 ||
                        mesh.IndexCount is 0 or > 48000000 || mesh.IndexCount % 3 != 0)
                        throw new InvalidDataException("An imported mesh has invalid geometry counts.");
                    NativeMeshAttributes attributes = default;
                    if (getAttributes != null && getAttributes(scene, index, out attributes) == 0)
                        throw new InvalidDataException($"Could not read imported mesh attributes {index}: {Error()}");
                    int bytesPerVertex = 20 + (attributes.Normals == 0 ? 0 : 12) + (attributes.Tangents == 0 ? 0 : 16);
                    totalBytes = checked(totalBytes + (long)mesh.VertexCount * bytesPerVertex + mesh.IndexCount * 4L);
                    if (totalBytes > 1024L * 1024 * 1024) throw new InvalidDataException("Imported mesh data exceeds 1 GiB.");
                    string key = Marshal.PtrToStringUTF8(mesh.StableKey) ?? "";
                    if (string.IsNullOrWhiteSpace(key) || !keys.Add(key))
                        throw new InvalidDataException("Imported meshes require unique, stable sub-asset keys.");
                    string name = Marshal.PtrToStringUTF8(mesh.Name) ?? key;
                    var vertices = new float[checked((int)mesh.VertexCount * 5)];
                    var indices = new uint[checked((int)mesh.IndexCount)];
                    Marshal.Copy(mesh.Vertices, vertices, 0, vertices.Length);
                    unsafe
                    {
                        new ReadOnlySpan<uint>((void*)mesh.Indices, indices.Length).CopyTo(indices);
                    }
                    if (Array.Exists(vertices, value => !float.IsFinite(value)) || Array.Exists(indices, value => value >= mesh.VertexCount))
                        throw new InvalidDataException("An imported mesh contains non-finite vertices or invalid indices.");
                    var normals = CopyAttribute(attributes.Normals, checked((int)mesh.VertexCount * 3));
                    var tangents = CopyAttribute(attributes.Tangents, checked((int)mesh.VertexCount * 4));
                    for (int tangent = 3; tangents != null && tangent < tangents.Length; tangent += 4)
                        if (tangents[tangent] is not (1 or -1))
                            throw new InvalidDataException("An imported mesh contains invalid tangent handedness.");
                    ImportedModelSkin? skin = null;
                    if (getSkin != null)
                    {
                        if (getSkin(scene, index, out var nativeSkin) == 0)
                            throw new InvalidDataException("Could not read imported vertex weights.");
                        if (nativeSkin.BoneCount != 0)
                        {
                            totalBytes += mesh.VertexCount * 32L;
                            if (totalBytes > 1024L * 1024 * 1024)
                                throw new InvalidDataException("Imported mesh data exceeds 1 GiB.");
                            skin = ReadSkin(nativeSkin, (int)mesh.VertexCount);
                        }
                    }
                    result.Add(new(key, name, vertices, indices)
                    {
                        Normals = normals,
                        Tangents = tangents,
                        NodeId = getMeshNodeId?.Invoke(scene, index) ?? 0,
                        Skin = skin
                    });
                }
                return new(nodes, result, clips);
            }
            finally { free(scene); }
        }
        catch (EntryPointNotFoundException error)
        {
            throw new InvalidDataException($"Model importer '{plugin.Settings.Id}' has an incompatible native interface.", error);
        }
        finally { NativeLibrary.Free(module); }
    }

    private static ImportedModelSkin ReadSkin(NativeSkin skin, int vertexCount)
    {
        if (skin.Bones == 0 || skin.Influences == 0 || skin.BoneCount > 65536)
            throw new InvalidDataException("Invalid imported bone palette.");
        const int nativeBoneSize = 136; // uint64 node ID followed by sixteen doubles.
        var bones = new ImportedModelBone[skin.BoneCount];
        for (int index = 0; index < bones.Length; index++)
        {
            nint source = skin.Bones + index * nativeBoneSize;
            ulong id = unchecked((ulong)Marshal.ReadInt64(source));
            var matrix = new double[16];
            Marshal.Copy(source + 8, matrix, 0, 16);
            if (id == 0 || !Array.TrueForAll(matrix, value => double.IsFinite(value) && Math.Abs(value) <= float.MaxValue))
                throw new InvalidDataException("Invalid imported bone transform.");
            bones[index] = new(id, matrix);
        }
        var indices = new uint[vertexCount * 4];
        var weights = new float[indices.Length];
        unsafe
        {
            var data = new ReadOnlySpan<uint>((void*)skin.Influences, vertexCount * 8);
            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                float sum = 0;
                for (int slot = 0; slot < 4; slot++)
                {
                    uint bone = data[vertex * 8 + slot];
                    float weight = BitConverter.UInt32BitsToSingle(data[vertex * 8 + 4 + slot]);
                    if (!float.IsFinite(weight) || weight < 0 || weight > 1 || bone >= bones.Length)
                        throw new InvalidDataException("Invalid imported bone influence.");
                    indices[vertex * 4 + slot] = bone;
                    weights[vertex * 4 + slot] = weight;
                    sum += weight;
                }
                if (sum != 0 && Math.Abs(sum - 1) > 0.001f)
                    throw new InvalidDataException("Imported vertex weights are not normalized.");
            }
        }
        return new(bones, indices, weights);
    }

    private static float[]? CopyAttribute(nint pointer, int count)
    {
        if (pointer == 0) return null;
        var values = new float[count];
        Marshal.Copy(pointer, values, 0, count);
        if (!Array.TrueForAll(values, float.IsFinite))
            throw new InvalidDataException("An imported mesh contains a non-finite vertex attribute.");
        return values;
    }

    private static Plugin? FindPlugin(string path, string? projectDirectory)
    {
        string extension = Path.GetExtension(path);
        if (extension.Length == 0) return null;
        var roots = new List<string>();
        if (projectDirectory != null)
        {
            roots.Add(Path.Combine(Path.GetFullPath(projectDirectory), "Assets", "Plugins"));
            roots.Add(Path.Combine(Path.GetFullPath(projectDirectory), "Assets", "Plugin"));
        }
        roots.Add(Path.Combine(AppContext.BaseDirectory, "Plugins"));
        foreach (string root in roots)
        {
            foreach (string file in EnumerateManifests(root))
            {
                Manifest settings;
                try { settings = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(file), JsonOptions)
                        ?? throw new InvalidDataException("Empty mesh importer manifest."); }
                catch (JsonException error) { throw new InvalidDataException($"Invalid mesh importer manifest: {file}", error); }
                if (settings.Extensions == null || !settings.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrWhiteSpace(settings.Id) || string.IsNullOrWhiteSpace(settings.Library) ||
                    Path.GetFileName(settings.Library) != settings.Library || settings.Library.Contains(':') ||
                    !Regex.IsMatch(settings.EntryPrefix ?? "", "^[A-Za-z_][A-Za-z0-9_]*$"))
                    throw new InvalidDataException($"Invalid mesh importer identity or library path: {file}");
                return new(file, settings);
            }
        }
        return null;
    }

    private static IEnumerable<string> EnumerateManifests(string directory)
    {
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) yield break;
        foreach (string file in Directory.EnumerateFiles(directory, "*.meshimporter.json").Order(StringComparer.Ordinal))
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) yield return file;
        foreach (string child in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(child);
            if (name.StartsWith('.') || name.Equals("StreamingAssets", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string file in EnumerateManifests(child)) yield return file;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMesh
    {
        public nint StableKey, Name, Vertices;
        public uint VertexCount;
        public nint Indices;
        public uint IndexCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMeshAttributes
    {
        public nint Normals, Tangents;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeNode
    {
        public ulong Id, ParentId;
        public nint Name, LocalTransform;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSkin
    {
        public nint Bones, Influences;
        public uint BoneCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeClip
    {
        public ulong Id;
        public nint Name, NodeIds, Transforms;
        public double Duration;
        public uint TrackCount, FrameCount;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GetApiVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ImportModel([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GetMeshCount(nint scene);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetMesh(nint scene, uint index, out NativeMesh mesh);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetMeshAttributes(nint scene, uint index, out NativeMeshAttributes attributes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetNode(nint scene, uint index, out NativeNode node);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong GetMeshNodeId(nint scene, uint index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetSkin(nint scene, uint index, out NativeSkin skin);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetClip(nint scene, uint index, out NativeClip clip);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeModel(nint scene);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetLastError();
}
