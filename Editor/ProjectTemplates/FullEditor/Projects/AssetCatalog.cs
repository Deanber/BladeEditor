using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Security.Cryptography;
using System.Text;
using BladeEditor.Extensibility;
using BladeEditor.TwoD;
using BladeProject.Assets;
using BladeEngine;

namespace BladeEditor.Projects;

internal enum AssetKind { Folder, Scene, Image, Model, Audio, Script, Other, Prefab, Material, Shader, Mesh, Page, AssemblyDefinition }

internal sealed record ProjectAsset(Guid Id, Guid ParentId, string Name, string FullPath, string RelativePath, AssetKind Kind, long Size)
{
    internal bool IsFolder => Kind == AssetKind.Folder;
    internal bool IsBuiltIn { get; init; }
}

internal sealed partial class AssetCatalog(string assetsDirectory, bool builtIn = false)
{
    private readonly AssetDatabase _database = new(assetsDirectory);
    private Dictionary<Guid, ProjectAsset> _items = [];
    private Dictionary<Guid, List<ProjectAsset>> _children = [];
    private readonly Dictionary<Guid, AssetImportResult> _importResults = [];
    private AssetImporterRegistry? _importers;
    private string[] _packageRoots = [Path.GetFullPath(assetsDirectory)];
    internal void SetImporters(AssetImporterRegistry? importers)
    {
        _importers = importers;
        _importResults.Clear();
    }
    internal const string SceneExtension = ".bladescene";
    internal const string PrefabExtension = ".bladeprefab";
    internal string AssetsDirectory { get; } = Path.GetFullPath(assetsDirectory);
    internal string RootName => builtIn ? "Packages" : "Assets";
    internal IEnumerable<ProjectAsset> Items => _items.Values;
    internal IReadOnlyList<string> Warnings => builtIn ? Array.Empty<string>() : _database.Warnings;
    internal ProjectAsset? Find(Guid id) => _items.GetValueOrDefault(id);
    internal IReadOnlyList<ProjectAsset> Children(Guid parent) => _children.GetValueOrDefault(parent) ?? (IReadOnlyList<ProjectAsset>)[];
    internal string FolderPath(Guid id) => id == Guid.Empty ? AssetsDirectory : Find(id) is { IsFolder: true } folder
        ? folder.FullPath : throw new DirectoryNotFoundException("The resource folder is no longer available.");

    internal void SetPackageRoots(params string[] roots) => SetPackageRoots(roots, CancellationToken.None);

    internal void SetPackageRoots(string[] roots, CancellationToken cancellation)
    {
        if (!builtIn) throw new InvalidOperationException("Only package catalogs have multiple roots.");
        var previous = _packageRoots;
        _packageRoots = roots.Select(Path.GetFullPath).Distinct(ProjectFiles.PathComparer).ToArray();
        try { Refresh(cancellation); }
        catch { _packageRoots = previous; throw; }
    }

    internal void Refresh(CancellationToken cancellation = default)
    {
        var items = new Dictionary<Guid, ProjectAsset>();
        var children = new Dictionary<Guid, List<ProjectAsset>> { [Guid.Empty] = [] };
        if (builtIn)
        {
            foreach (string root in _packageRoots.Where(Directory.Exists)) ValidateAssetPath(root);
            foreach (var package in SourcePackages.Entries(_packageRoots))
                ScanPackageEntry(package.FullPath, package.Name, Guid.Empty);
        }
        else
        {
            // Validate authoritative metadata before publishing any UI index.
            _database.Refresh(cleanupOrphanedMetadata: true, cancellation);
            var records = _database.Assets.ToDictionary(record => record.RelativePath,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var record in records.Values)
            {
                cancellation.ThrowIfCancellationRequested();
                string path = Path.Combine(AssetsDirectory, record.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                int separator = record.RelativePath.LastIndexOf('/');
                Guid parentId = separator < 0 ? Guid.Empty : records[record.RelativePath[..separator]].Guid;
                Add(record.Guid, parentId, path, record.RelativePath, record.IsFolder);
            }
        }
        foreach (var entries in children.Values)
            entries.Sort((left, right) => left.IsFolder == right.IsFolder
                ? ProjectFiles.PathComparer.Compare(left.Name, right.Name) : left.IsFolder ? -1 : 1);
        _items = items;
        _children = children;
        if (!builtIn && _importers != null)
        {
            foreach (var asset in items.Values)
            {
                cancellation.ThrowIfCancellationRequested();
                if (asset.IsFolder || _importResults.ContainsKey(asset.Id) ||
                    _importers.FindImporter(asset.FullPath) is not { } importer) continue;
                // Register texture IDs now, but decode pixels only when a consumer
                // requests the payload. Custom processors still see full imports.
                if (importer is Texture2DImporter && !_importers.HasPostprocessors)
                {
                    var settings = _database.IndexedImporterSettings(asset.Id);
                    if (Texture2DImporter.TryGetTextureIdentity(asset.FullPath, settings, out var texture, out var defaults))
                    {
                        if (defaults != null || !_database.HasIndexedSubAsset(asset.Id, texture.Key, texture.Type))
                            _database.ApplyImport(asset.Id, asset.FullPath, settings, defaults, [texture], cancellation);
                        continue;
                    }
                }
                ImportAsset(asset.Id);
            }
        }
        return;

        void Add(Guid id, Guid parentId, string path, string relative, bool folder)
        {
            var entry = new ProjectAsset(id, parentId, Path.GetFileName(path), path,
                RootName + "/" + relative, folder ? AssetKind.Folder : GetKind(path),
                folder ? 0 : new FileInfo(path).Length) { IsBuiltIn = builtIn };
            items.Add(id, entry);
            if (!children.TryGetValue(parentId, out var siblings))
                children.Add(parentId, siblings = []);
            siblings.Add(entry);
            if (folder)
                children.TryAdd(id, []);
        }

        void ScanPackageEntry(string path, string relative, Guid parentId)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!SourcePackages.IsVisible(relative) || ProjectFiles.IsMetadata(path) || ProjectFiles.IsTemporary(path) ||
                ProjectAssetRules.IsGeneratedDirectory(Path.GetFileName(path)) || ProjectFiles.IsLink(path)) return;
            bool directory = Directory.Exists(path);
            string legacyPath = RootName + "/" + relative;
            Guid id = new(SHA256.HashData(Encoding.UTF8.GetBytes(legacyPath.ToUpperInvariant())).AsSpan(0, 16));
            Add(id, parentId, path, relative, directory);
            if (directory)
            {
                foreach (string child in Directory.EnumerateFileSystemEntries(path).Order(ProjectFiles.PathComparer))
                    ScanPackageEntry(child, relative + "/" + Path.GetFileName(child), id);
            }
        }
    }
    internal Guid CreateFolder(Guid parent, string name)
    {
        RequireWritable();
        string folder = RequireFolder(parent);
        ProjectFiles.ValidateName(name);
        string staged = ProjectFiles.TemporaryPath(folder);
        Directory.CreateDirectory(staged);
        string path;
        try
        {
            path = ProjectFiles.CreateUnique(folder, name, "", Exists, candidate => Directory.Move(staged, candidate));
        }
        finally
        {
            if (Directory.Exists(staged))
                Directory.Delete(staged);
        }
        return RegisterNew(path, directory: true);
    }

    internal Guid Import(Guid parent, string source)
    {
        RequireWritable();
        string folder = RequireFolder(parent);
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        string name = Path.GetFileName(source);
        ProjectFiles.ValidateName(name);
        bool directory = Directory.Exists(source);
        if ((!directory && !File.Exists(source)) || ProjectFiles.IsLink(source))
            throw new IOException("Choose an existing file or folder.");
        if (ProjectFiles.Contains(AssetsDirectory, source))
            throw new IOException("This asset is already in the project. Move it from the Project panel.");
        if (directory && ProjectFiles.Contains(source, folder))
            throw new IOException("A folder cannot be imported into its own contents.");

        if (directory)
        {
            string staged = ProjectFiles.TemporaryPath(folder);
            string path;
            try
            {
                CopyFolder(source, staged);
                path = ProjectFiles.CreateUnique(folder, name, "", Exists, candidate => Directory.Move(staged, candidate));
            }
            finally
            {
                if (Directory.Exists(staged))
                    Directory.Delete(staged, recursive: true);
            }
            return RegisterNew(path, directory: true);
        }
        string destination = ProjectFiles.CreateUnique(folder, Path.GetFileNameWithoutExtension(name), Path.GetExtension(name),
            Exists, candidate => ProjectFiles.Write(candidate, output =>
            {
                using var input = ProjectFiles.OpenRead(source);
                input.CopyTo(output);
            }));
        return RegisterNew(destination, directory: false);
    }

    internal Guid CreateBehaviour(Guid parent, string name, ProjectAsset template)
    {
        RequireWritable();
        ProjectFiles.ValidateName(name);
        if (!(char.IsLetter(name[0]) || name[0] == '_') || name.Any(c => !char.IsLetterOrDigit(c) && c != '_'))
            throw new ArgumentException("Use a C# identifier such as MyBehaviour.");

        string folder = RequireFolder(parent);
        using var input = new StreamReader(ProjectFiles.OpenRead(template.FullPath));
        string sourceTemplate = input.ReadToEnd();
        string path;
        // Templates without a namespace need distinct class names across Assets.
        using (AcquireAssetWriteLock())
        {
            var names = Directory.EnumerateFiles(AssetsDirectory, "*.cs", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = false
            }).Select(file => Path.GetFileNameWithoutExtension(file)).ToHashSet(ProjectFiles.PathComparer);
            path = ProjectFiles.CreateUnique(folder, name, ".cs",
                candidate => Exists(candidate) || names.Contains(Path.GetFileNameWithoutExtension(candidate)),
                candidate => ProjectFiles.Write(candidate, output =>
                {
                    string className = ScriptIdentifier(Path.GetFileNameWithoutExtension(candidate));
                    using var writer = new StreamWriter(output);
                    writer.Write(sourceTemplate.Replace("__CLASS_NAME__", className, StringComparison.Ordinal));
                }), identifier: true);
        }
        return RegisterNew(path, directory: false);
    }

    private static string ScriptIdentifier(string name) => name switch
    {
        "abstract" or "as" or "base" or "bool" or "break" or "byte" or "case" or "catch" or "char" or
        "checked" or "class" or "const" or "continue" or "decimal" or "default" or "delegate" or "do" or
        "double" or "else" or "enum" or "event" or "explicit" or "extern" or "false" or "finally" or
        "fixed" or "float" or "for" or "foreach" or "goto" or "if" or "implicit" or "in" or "int" or
        "interface" or "internal" or "is" or "lock" or "long" or "namespace" or "new" or "null" or
        "object" or "operator" or "out" or "override" or "params" or "private" or "protected" or "public" or
        "readonly" or "ref" or "return" or "sbyte" or "sealed" or "short" or "sizeof" or "stackalloc" or
        "static" or "string" or "struct" or "switch" or "this" or "throw" or "true" or "try" or "typeof" or
        "uint" or "ulong" or "unchecked" or "unsafe" or "ushort" or "using" or "virtual" or "void" or
        "volatile" or "while" or "nint" or "nuint" or "__arglist" or "__makeref" or "__reftype" or "__refvalue" => "@" + name,
        _ => name
    };

    private static void CopyFolder(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string path in Directory.GetFileSystemEntries(source))
        {
            if (ProjectFiles.IsMetadata(path) || ProjectFiles.IsTemporary(path) ||
                Path.GetFileName(path).Equals(".blade", StringComparison.OrdinalIgnoreCase) || ProjectFiles.IsLink(path))
                continue;
            string target = Path.Combine(destination, Path.GetFileName(path));
            if (Directory.Exists(path))
                CopyFolder(path, target);
            else
                File.Copy(path, target);
        }
    }

    internal string? FindExistingScenePath(Guid id)
    {
        try
        {
            string path = _database.Resolve(new AssetReference(id));
            return File.Exists(path) && GetKind(path) == AssetKind.Scene ? path : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal Guid SaveScene(string path, Scene scene, bool overwrite)
    {
        RequireWritable();
        path = Path.GetFullPath(path);
        ValidateAssetPath(Path.GetDirectoryName(path)!);
        ProjectFiles.ValidateName(Path.GetFileName(path));
        if (GetKind(path) != AssetKind.Scene)
            throw new ArgumentException($"Scene files must use {SceneExtension}.");
        string oldName = scene.Name;
        try
        {
            if (!overwrite)
            {
                path = ProjectFiles.CreateUnique(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path),
                    Path.GetExtension(path), Exists, candidate => WriteScene(candidate, overwrite: false));
                return RegisterNew(path, directory: false);
            }

            if (File.Exists(path) || Directory.Exists(path))
                ValidateAssetPath(path);
            else
                RequireFree(path);
            bool alreadyExists = File.Exists(path);
            Guid id = alreadyExists ? ReadOrCreateId(path) : Guid.Empty;
            WriteScene(path, overwrite: true);
            return alreadyExists ? id : RegisterNew(path, directory: false);
        }
        catch
        {
            scene.Name = oldName;
            throw;
        }

        void WriteScene(string candidate, bool overwrite)
        {
            scene.Name = Path.GetFileNameWithoutExtension(candidate);
            ProjectFiles.Write(candidate, stream => SceneTransfer.WriteProjectScene(stream, scene, StoreSceneResource), overwrite);
        }
    }

    internal sealed record PreparedScene(Guid Id, string Name, Func<Scene> Create)
    {
        internal Scene Load()
        {
            var scene = Create();
            scene.Name = Name;
            return scene;
        }
    }

    internal ProjectAsset RequireScene(Guid id) => Require(id, indexedRead: true) is { Kind: AssetKind.Scene } scene
        ? scene : throw new InvalidOperationException("Select a scene asset.");

    internal Scene LoadScene(Guid id) => PrepareScene(RequireScene(id)).Load();

    // The worker reads only the captured file paths, never the live catalog index.
    internal PreparedScene PrepareScene(ProjectAsset asset, Action<SceneTransfer.PlaybackBinding>? capture = null)
    {
        if (asset.Kind != AssetKind.Scene)
            throw new InvalidOperationException("Select a scene asset.");
        ValidateAssetPath(asset.FullPath);
        using var stream = ProjectFiles.OpenRead(asset.FullPath);
        Stream OpenResource(string name) => ProjectFiles.OpenRead(SceneResourcePath(name));
        var create = capture != null
            ? SceneTransfer.PreparePlaybackScene(stream, OpenResource, PrefabReader(), capture)
            : SceneTransfer.PrepareProjectScene(stream, OpenResource, PrefabReader());
        if (stream.Position != stream.Length)
            throw new InvalidDataException("The scene contains unexpected data after its payload.");
        return new(asset.Id, Path.GetFileNameWithoutExtension(asset.FullPath), create);
    }

    private string SceneResourcePath(string name)
    {
        string path = Path.Combine(AssetsDirectory, "Resources", "SceneData", name);
        ValidateAssetPath(path);
        return path;
    }

    private void StoreSceneResource(string name, ReadOnlyMemory<byte> bytes)
    {
        string path = SceneResourcePath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            try
            {
                ProjectFiles.Write(path, stream => stream.Write(bytes.Span));
                return;
            }
            catch (IOException) when (File.Exists(path)) { }
        }

        using var existing = ProjectFiles.OpenRead(SceneResourcePath(name));
        if (existing.Length != bytes.Length || !SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(bytes.Span)))
            throw new InvalidDataException($"Scene resource '{name}' already exists with different content.");
    }

    internal Guid CreatePrefab(Guid parent, GameObject source)
    {
        RequireWritable();
        string folder = RequireFolder(parent);
        var invalid = Path.GetInvalidFileNameChars();
        string name = new string(source.Name.Take(100).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (name.Length == 0)
            name = "Prefab";
        try { ProjectFiles.ValidateName(name + PrefabExtension); }
        catch (ArgumentException) { name = "Prefab"; }

        string path = ProjectFiles.CreateUnique(folder, name, PrefabExtension, Exists,
            candidate => ProjectFiles.Write(candidate, stream => SceneTransfer.WritePrefab(stream, source)));
        return RegisterNew(path, directory: false);
    }

    internal void SavePrefab(Guid id, GameObject root, bool applyingInstance)
    {
        RequireWritable();
        var asset = Require(id);
        if (asset.Kind != AssetKind.Prefab) throw new InvalidOperationException("Select a prefab asset.");
        ProjectFiles.Write(asset.FullPath, stream =>
        {
            using var original = applyingInstance ? ProjectFiles.OpenRead(asset.FullPath) : null;
            SceneTransfer.WritePrefab(stream, root, original);
        }, overwrite: true);
    }

    internal Func<Guid, Stream?> PrefabReader()
    {
        // Refresh publishes a new dictionary. Retain a consistent view while a worker loads a scene.
        var snapshot = _items;
        return id =>
        {
            if (snapshot.GetValueOrDefault(id) is not { Kind: AssetKind.Prefab } asset || !File.Exists(asset.FullPath))
                return null;
            ValidateAssetPath(asset.FullPath);
            return ProjectFiles.OpenRead(asset.FullPath);
        };
    }

    internal Stream OpenPrefab(Guid id)
    {
        var asset = Require(id);
        if (asset.Kind != AssetKind.Prefab)
            throw new InvalidOperationException("Select a prefab asset.");
        return ProjectFiles.OpenRead(asset.FullPath);
    }

    internal void Rename(Guid id, string name)
    {
        RequireWritable();
        var item = Require(id);
        ProjectFiles.ValidateName(name);
        if (!item.IsFolder && !ProjectFiles.PathComparer.Equals(Path.GetExtension(item.Name), Path.GetExtension(name)))
            throw new ArgumentException("Keep the asset's existing file extension when renaming it.");
        MoveTo(item, Path.Combine(Path.GetDirectoryName(item.FullPath)!, name));
    }

    internal void Move(Guid id, Guid newParent)
    {
        RequireWritable();
        var item = Require(id);
        string folder = RequireFolder(newParent);
        if (item.IsFolder && ProjectFiles.Contains(item.FullPath, folder))
            throw new IOException("A folder cannot be moved into itself.");
        MoveTo(item, Path.Combine(folder, item.Name));
    }

    internal void Trash(Guid id)
    {
        RequireWritable();
        var item = Require(id);
        ValidateAssemblyMove(item, null);
        string project = Path.GetDirectoryName(AssetsDirectory)!;
        string trash = Path.Combine(project, "Library", "Trash");
        string entry = Path.Combine(trash, Guid.NewGuid().ToString("N"));

        // Trash is outside Assets. Share the database's permanent writer lock,
        // archive the original sidecar bytes, and keep ordinary Move confined to Assets.
        using (var fileLock = AcquireAssetWriteLock())
        {
            ValidateAssetPath(item.FullPath);
            if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
                throw new FileNotFoundException("The asset moved before it could be placed in trash.", item.FullPath);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var sidecars = Directory.EnumerateFiles(Path.GetDirectoryName(item.FullPath)!)
                .Where(path => ProjectFiles.IsMetadata(path) && comparer.Equals(path[..^5], item.FullPath)).ToArray();
            if (sidecars.Length != 1)
                throw new InvalidDataException("The asset's authoritative metadata is no longer available.");
            string metadata = sidecars[0];
            CheckNoLinks(metadata);
            if (BladeProject.Assets.AssetMetadata.Read(metadata).Guid != id)
                throw new InvalidDataException("The asset metadata identity changed before trashing.");

            EnsureDirectory(Path.Combine(project, "Library"));
            EnsureDirectory(trash);
            EnsureDirectory(entry);
            string destination = Path.Combine(entry, item.Name);
            RequireFree(destination);
            MoveEntry(item.FullPath, destination, item.IsFolder);
            try { File.Move(metadata, destination + ".meta", overwrite: false); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                try { MoveEntry(destination, item.FullPath, item.IsFolder); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("The trash metadata move failed and the asset could not be restored.",
                        new AggregateException(failure, rollback));
                }
                throw;
            }
        }
        Refresh();

        static void EnsureDirectory(string path)
        {
            CheckNoLinks(path);
            Directory.CreateDirectory(path);
            CheckNoLinks(path);
        }
    }

    private FileStream AcquireAssetWriteLock()
    {
        string cache = Path.Combine(AssetsDirectory, ".blade");
        CheckNoLinks(cache);
        Directory.CreateDirectory(cache);
        CheckNoLinks(cache);
        string path = Path.Combine(cache, "assetdb.lock");
        var timer = Stopwatch.StartNew();
        while (true)
        {
            CheckNoLinks(path);
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(10)) { Thread.Sleep(25); }
        }
    }

    private ProjectAsset Require(Guid id, bool indexedRead = false)
    {
        if (!builtIn)
        {
            // A cooperating editor may have moved this GUID since the last UI refresh.
            // Keep full validation before mutations, including duplicate GUID detection.
            string current = indexedRead ? _database.ReadIndexedAsset(id).Path : _database.Resolve(new AssetReference(id));
            if (Find(id) is not { } cached || !string.Equals(cached.FullPath, current, StringComparison.Ordinal))
                Refresh();
        }
        var item = Find(id) ?? throw new FileNotFoundException("The resource is no longer available.");
        ValidateAssetPath(item.FullPath);
        return item;
    }
    private void RequireWritable()
    {
        if (builtIn)
            throw new InvalidOperationException("Built-in packages are read-only.");
    }

    private string RequireFolder(Guid id)
    {
        string folder = id == Guid.Empty ? AssetsDirectory : Require(id) is { IsFolder: true } item ? item.FullPath : throw new DirectoryNotFoundException("The resource folder is no longer available.");
        ValidateAssetPath(folder);
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException("The resource folder no longer exists.");
        return folder;
    }

    private void ValidateAssetPath(string path)
    {
        if (!(builtIn ? _packageRoots.Any(root => ProjectFiles.Contains(root, path)) : ProjectFiles.Contains(AssetsDirectory, path)))
            throw new ArgumentException($"Resources must be inside {RootName}.");
        CheckNoLinks(path);
    }

    private static void CheckNoLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (ProjectFiles.IsLink(current))
                    throw new IOException("Linked paths are outside the resource catalog.");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }
    internal AssetImportResult? GetImportResult(Guid id)
    {
        if (_importResults.TryGetValue(id, out var cached)) return cached;
        return ImportAsset(id);
    }

    internal AssetImportResult? ImportAsset(Guid id)
    {
        if (_importers == null || Find(id) is not { IsFolder: false } asset) return null;
        string? settingsJson = null;
        if (!asset.IsBuiltIn)
        {
            var current = _database.ReadIndexedAsset(id);
            if (!ProjectFiles.PathComparer.Equals(current.Path, asset.FullPath))
                throw new IOException($"Asset moved before import: {asset.FullPath}");
            settingsJson = current.Metadata.GetImporterSettingsJson();
        }
        var result = _importers.RunImport(id, asset.FullPath, asset.RelativePath, settingsJson);
        if (!asset.IsBuiltIn)
        {
            _database.ApplyImport(id, asset.FullPath, settingsJson, result.UpdatedSettingsJson,
                result.SubAssets.Select(sub => (sub.StableKey, sub.Type)).ToArray());
        }
        _importResults[id] = result;
        return result;
    }

    internal string? GetImporterSettingsJson(Guid id) =>
        Find(id) is { IsBuiltIn: false } ? _database.ReadIndexedAsset(id).Metadata.GetImporterSettingsJson() : null;

    internal void SetImporterSettingsJson(Guid id, string? json)
    {
        RequireWritable();
        _database.SetImporterSettingsJson(id, json);
        _importResults.Remove(id);
    }

    internal IReadOnlyList<(string Key, ulong LocalId, string Type)> GetSubAssets(Guid id) =>
        Find(id) is { IsBuiltIn: false } ? _database.ReadIndexedAsset(id).Metadata.GetSubAssets() : [];

    private AssetKind GetKind(string path)
    {
        if (ScriptAssemblies.IsDefinition(Path.GetRelativePath(AssetsDirectory, path))) return AssetKind.AssemblyDefinition;
        if (Path.GetExtension(path).Equals(BladeEngine.App.AppPage.Extension, StringComparison.OrdinalIgnoreCase))
            return AssetKind.Page;
        if (_importers?.FindImporter(path) is { } importer)
            return importer.Kind switch
            {
                ImportedAssetKind.Folder => AssetKind.Folder,
                ImportedAssetKind.Scene => AssetKind.Scene,
                ImportedAssetKind.Image => AssetKind.Image,
                ImportedAssetKind.Model => AssetKind.Model,
                ImportedAssetKind.Audio => AssetKind.Audio,
                ImportedAssetKind.Script => AssetKind.Script,
                ImportedAssetKind.Prefab => AssetKind.Prefab,
                ImportedAssetKind.Material => AssetKind.Material,
                ImportedAssetKind.Shader => AssetKind.Shader,
                ImportedAssetKind.Mesh => AssetKind.Mesh,
                _ => AssetKind.Other
            };
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            MaterialExtension => AssetKind.Material,
            ".shader" or ".shaderlab" => AssetKind.Shader,
            MeshExtension => AssetKind.Mesh,
            SceneExtension => AssetKind.Scene,
            PrefabExtension => AssetKind.Prefab,
            ".fbx" or ".obj" or ".gltf" or ".glb" or ".blend" => AssetKind.Model,
            ".wav" or ".ogg" or ".mp3" or ".flac" => AssetKind.Audio,
            ".cs" or ".lua" or ".js" or ".ts" or ".py" or ".hlsl" or ".hlsli" or ".glsl" => AssetKind.Script,
            _ when AssetImages.SupportsMaterialImage(path) => AssetKind.Image,
            _ => AssetKind.Other
        };
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || File.Exists(path + ".meta") || Directory.Exists(path + ".meta");

    private static void RequireFree(string path)
    {
        if (Exists(path))
            throw new IOException($"An asset named '{Path.GetFileName(path)}' already exists.");
    }

    private Guid RegisterNew(string path, bool directory)
    {
        try
        {
            Guid id = ReadOrCreateId(path);
            if (!directory && _importers != null)
            {
                Refresh();
                GetImportResult(id);
            }
            return id;
        }
        catch
        {
            // Retain any payload whose identity was already published.
            if (!Exists(path + ".meta"))
            {
                if (directory)
                {
                    if (!Directory.EnumerateFileSystemEntries(path).Any())
                        Directory.Delete(path);
                }
                else
                    File.Delete(path);
            }
            throw;
        }
    }

    private Guid ReadOrCreateId(string path) =>
        _database.GetReference(Path.GetRelativePath(AssetsDirectory, path)).Guid;

    private void MoveTo(ProjectAsset item, string destination)
    {
        ValidateAssetPath(Path.GetDirectoryName(destination)!);
        ValidateAssemblyMove(item, destination);
        _database.Move(new AssetReference(item.Id), Path.GetRelativePath(AssetsDirectory, destination));
        Refresh();
    }

    private static void MoveEntry(string source, string destination, bool directory)
    {
        if (directory)
            Directory.Move(source, destination);
        else
            File.Move(source, destination, overwrite: false);
    }
}
