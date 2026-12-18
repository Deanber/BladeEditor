using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using BladeEngine.Packaging;
using Mono.Cecil;
using static BladeEngine.Packaging.PlayerArchive;

namespace BladeEditor.Projects;

internal sealed class PlayerPackage : IDisposable
{
    private const string Launcher = "BladePlayer.Launcher";
    private readonly byte[] _header = new byte[HeaderSize];
    private readonly byte[]? _unlock;
    private readonly HashSet<string> _assemblies = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _scripts = new(StringComparer.OrdinalIgnoreCase);
    private readonly PlayerHost _host;
    private readonly bool _customStreams;
    private readonly PlayerBranding _branding;

    internal PlayerPackage(EditorProject project, bool sceneViewer) : this(project.RootDirectory, project.Name, project.Settings)
    {
        bool page = project.StartupPage != Guid.Empty;
        _customStreams = !page && project.ManagedPlayer != null && project.Settings.StreamPlayerAssets;
        _host = page ? project.Assets.LoadPage(project.StartupPage).HasScripts ? PlayerHost.Managed : PlayerHost.NativePage
            : sceneViewer || _customStreams ? PlayerHost.Managed : PlayerHost.Project;
        if (project.Settings.ScriptingBackend == PlayerScriptingBackend.JIT)
        {
            if (!page && project.ManagedPlayer != null)
                _assemblies.Add(Path.ChangeExtension(project.ManagedPlayer, ".dll"));
            else if (page && _host == PlayerHost.Managed)
            {
                var graph = ScriptAssemblies.Load(project.RootDirectory);
                _assemblies.Add("BladeProject.Scripts.dll");
                _assemblies.UnionWith(graph.RuntimeLibraries);
                _scripts.UnionWith(graph.RuntimeManifest);
                _scripts.UnionWith(["BladeProject.Scripts.dll", "BladeProject.Scripts.plugins.json", "BladeProject.Scripts.deps.json"]);
            }
        }
    }

    private PlayerPackage(string root, string projectName, ProjectSettings settings)
    {
        _branding = new PlayerBranding(root, projectName, settings);
        Magic.CopyTo(_header);
        if (settings.PlayerKeyId is { } id)
            Convert.FromHexString(id).CopyTo(_header, Magic.Length);
        RandomNumberGenerator.Fill(_header.AsSpan(HeaderSize - KeySize));
        // Fail before invoking CMake or publishing any files if an explicitly configured key is missing.
        _unlock = PlayerKeys.Unlock(root, _header);
        _customStreams = settings.StreamPlayerAssets;
        _host = _customStreams ? PlayerHost.Managed : PlayerHost.Project;
    }

    public void Dispose()
    {
        if (_unlock != null) CryptographicOperations.ZeroMemory(_unlock);
    }

    internal void Seal(string executable, string destination, IProgress<string> log, CancellationToken cancellation,
        Func<string, bool>? include = null)
    {
        string source = Path.GetDirectoryName(executable)!;
        string entry = Path.GetFileName(executable);
        var files = new List<string>();
        Collect(source);
        if (!files.Contains(entry)) throw new IOException("Missing Player entry point.");
        // Paths, lengths and the entry point are encrypted too. Do not preserve the source tree order.
        for (int i = files.Count - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (files[i], files[j]) = (files[j], files[i]);
        }

        log.Report($"Encrypting {files.Count} files ({(_unlock == null ? "automatic" : "automatic + external unlock")})…");
        log.Report(_host == PlayerHost.Project
            ? "Custom Player uses file paths. Its decrypted files are visible in a temporary directory while running."
            : "Player reads packaged assets from Player.bladebundle without extracting them.");
        byte[] seed = RandomNumberGenerator.GetBytes(KeySize);
        Span<byte> assetKey = stackalloc byte[KeySize];
        try
        {
            DeriveAssetKey(seed, _header, assetKey);
            using var assets = new AesGcm(assetKey, TagSize);
            using var cipher = ContentCipher(seed, _header);
            using (var output = new FileStream(Path.Combine(destination, FileName), FileMode.CreateNew, FileAccess.Write))
                WriteFiles(output, cipher, assets, source, entry, files, log, cancellation);
            InstallLauncher(entry, destination, seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(assetKey);
            CryptographicOperations.ZeroMemory(seed);
        }

        void Collect(string folder)
        {
            if (ProjectFiles.IsLink(folder)) throw new IOException("Linked Player directories cannot be packaged.");
            foreach (string path in Directory.EnumerateFileSystemEntries(folder))
            {
                cancellation.ThrowIfCancellationRequested();
                if (ProjectFiles.IsLink(path)) throw new IOException($"Linked Player file: {path}");
                if (Directory.Exists(path)) { Collect(path); continue; }
                string relative = Path.GetRelativePath(source, path).Replace('\\', '/');
                if (relative.StartsWith("ProjectSettings/Branding/", StringComparison.OrdinalIgnoreCase)) continue;
                string ext = Path.GetExtension(relative).ToLowerInvariant();
                if (ext is ".bladebuildkey" or ".bladeunlock" or ".dpapi")
                    throw new InvalidDataException("A private Player key was found in the deployment. Remove it before building.");
                if (include != null && !include(relative)) continue;
                string sourceExtension = ext == ".meta" ? Path.GetExtension(relative[..^5]).ToLowerInvariant() : ext;
                if (sourceExtension is ".pdb" or ".ilk" or ".map" or ".cs" or ".asmdef" or ".csproj" or ".sln" or ".slnx" or
                    ".c" or ".cc" or ".cpp" or ".cxx" or ".h" or ".hh" or ".hpp" or ".hxx" or ".inl" or ".vcxproj" or
                    ".props" or ".targets" or ".user" or ".lib" or ".exp" or ".iobj" or ".ipdb" ||
                    relative.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) && ProjectAssetRules.IsEditorOnly(relative))
                    continue;
                Target(destination, relative);
                // Third-party and SDK license notices must remain readable without starting the Player.
                if (relative.StartsWith("licenses/", StringComparison.OrdinalIgnoreCase) &&
                    (ext is ".txt" or ".md" or "" || Path.GetFileName(path).Equals("UPSTREAM.json", StringComparison.OrdinalIgnoreCase)))
                {
                    string target = Path.Combine(destination, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(path, target);
                }
                else files.Add(relative);
            }
        }
    }

    // Only OS/runtime dependencies and explicitly deployed native modules require real paths.
    private bool KeepInBundle(string path)
    {
        if (_host == PlayerHost.Project) return false;
        if (_customStreams)
            return path.Split('/', 2)[0].ToLowerInvariant() is "assets" or "resources" or "streamingassets" or
                "pages" or "materialtextures" or "fonts" or "playerbuild.json" ||
                path.EndsWith(".bladeproject", StringComparison.OrdinalIgnoreCase);
        if (_scripts.Contains(path)) return true;
        if (path.Contains('/')) return !path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase);
        return !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);
    }

    // A custom publish/install script can seal its own deployment without opening the editor,
    // indexing the project or running the project's build a second time.
    internal static void SealPublished(string manifest, string executable, string destination, IProgress<string> log,
        bool streamAssets)
    {
        manifest = Path.GetFullPath(manifest);
        executable = Path.GetFullPath(executable);
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string root = Path.GetDirectoryName(manifest)!;
        string source = Path.GetDirectoryName(executable)!;
        if (!manifest.EndsWith(".bladeproject", StringComparison.OrdinalIgnoreCase) || !File.Exists(manifest) ||
            !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
            throw new InvalidDataException("Expected an existing .bladeproject and a published .exe.");
        if (ProjectFiles.Contains(source, manifest) || ProjectFiles.Contains(Path.Combine(root, "Assets"), source) ||
            ProjectFiles.Contains(source, destination) || ProjectFiles.Contains(Path.Combine(root, "Assets"), destination) ||
            Directory.Exists(destination) || File.Exists(destination) || File.Exists(Path.Combine(source, FileName)))
            throw new IOException("Use a dedicated publish directory and a new destination outside the publish and Assets directories.");
        string settingsPath = Path.Combine(root, "ProjectSettings", "Editor.json");
        var settings = File.Exists(settingsPath) ? ProjectFiles.ReadJson<ProjectSettings>(settingsPath)?.Validate()
            ?? throw new InvalidDataException("Invalid Player settings.") : new ProjectSettings();
        var name = ProjectFiles.ReadJson<System.Text.Json.Nodes.JsonObject>(manifest)?["name"]?.GetValue<string>()
            ?? Path.GetFileNameWithoutExtension(manifest);
        using var protection = new PlayerPackage(root, name, settings with { StreamPlayerAssets = streamAssets || settings.StreamPlayerAssets });
        string assembly = Path.ChangeExtension(executable, ".dll");
        if (File.Exists(assembly) && File.Exists(Path.ChangeExtension(executable, ".runtimeconfig.json")))
            protection._assemblies.Add(Path.GetFileName(assembly));
        string stage = ProjectFiles.TemporaryPath(Path.GetDirectoryName(destination)!);
        Directory.CreateDirectory(stage);
        try
        {
            protection.Seal(executable, stage, log, CancellationToken.None);
            Directory.Move(stage, destination);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    private void WriteFiles(Stream output, AesGcm cipher, AesGcm assets, string source, string entry,
        List<string> files, IProgress<string> log, CancellationToken cancellation)
    {
        output.Write(_header);
        byte[] buffer = new byte[ChunkSize], encrypted = new byte[ChunkSize];
        ulong sequence = 0;
        try
        {
            buffer[0] = (byte)_host;
            WriteRecord(buffer.AsSpan(0, 1 + Utf8.GetBytes(entry, buffer.AsSpan(1))));
            WriteRecord(JsonSerializer.SerializeToUtf8Bytes(_branding.Metadata));
            for (int offset = 0; offset < _branding.Logo.Length; offset += ChunkSize)
                WriteRecord(_branding.Logo.AsSpan(offset, Math.Min(ChunkSize, _branding.Logo.Length - offset)));
            foreach (string path in files)
            {
                string file = Path.Combine(source, path);
                using var input = _assemblies.Contains(path)
                    ? PlayerObfuscation.Open(file, log) : File.OpenRead(file);
                long remaining = input.Length;
                BinaryPrimitives.WriteInt64LittleEndian(buffer, remaining);
                bool asset = KeepInBundle(path);
                buffer[8] = (byte)(asset ? 1 : 0);
                int size = 9 + Utf8.GetBytes(path, buffer.AsSpan(9));
                if (size > 32768) throw new PathTooLongException(path);
                WriteRecord(buffer.AsSpan(0, size));
                while (remaining > 0)
                {
                    int count = (int)Math.Min(ChunkSize, remaining);
                    input.ReadExactly(buffer.AsSpan(0, count));
                    WriteRecord(buffer.AsSpan(0, count), asset);
                    remaining -= count;
                }
            }
            WriteRecord([]);
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }

        void WriteRecord(ReadOnlySpan<byte> plain, bool asset = false)
        {
            cancellation.ThrowIfCancellationRequested();
            Span<byte> prefix = stackalloc byte[4 + TagSize], nonce = stackalloc byte[12];
            PlayerContent.SetNonce(nonce, checked(sequence++));
            BinaryPrimitives.WriteInt32LittleEndian(prefix, plain.Length);
            (asset ? assets : cipher).Encrypt(nonce, plain, encrypted.AsSpan(0, plain.Length), prefix[4..], _header);
            output.Write(prefix);
            output.Write(encrypted, 0, plain.Length);
        }
    }

    private void InstallLauncher(string entry, string destination, byte[] seed)
    {
        string template = Path.Combine(AppContext.BaseDirectory, Launcher);
        string launcher = Path.Combine(destination, entry);
        File.Copy(template + ".exe", launcher);
        PlayerResources.Write(launcher, _branding.Metadata, _branding.Icon);
        foreach (string extension in new[] { ".deps.json", ".runtimeconfig.json" })
            File.Copy(template + extension, Path.Combine(destination, Launcher + extension));

        byte[] binding = new byte[HeaderSize + KeySize + (_unlock == null ? 0 : 12 + TagSize)];
        _header.CopyTo(binding, 0);
        try
        {
            if (_unlock == null) seed.CopyTo(binding, HeaderSize);
            else
            {
                using var wrap = new AesGcm(_unlock, TagSize);
                var nonce = binding.AsSpan(HeaderSize, 12);
                RandomNumberGenerator.Fill(nonce);
                wrap.Encrypt(nonce, seed, binding.AsSpan(HeaderSize + 12, KeySize), binding.AsSpan(^TagSize), _header);
            }
            using var module = ModuleDefinition.ReadModule(template + ".dll");
            module.Resources.Add(new EmbeddedResource(PlayerArchive.Resource, ManifestResourceAttributes.Private, binding));
            module.Write(Path.Combine(destination, Launcher + ".dll"));
        }
        finally { CryptographicOperations.ZeroMemory(binding); }
    }
}
