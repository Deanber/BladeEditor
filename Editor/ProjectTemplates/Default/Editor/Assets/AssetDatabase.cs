using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace BladeProject.Assets;

public sealed record AssetHierarchyNode(ulong LocalId, ulong ParentLocalId, ulong[] MeshLocalIds);

/// <summary>
/// A project-owned GUID index. Sidecar metadata is authoritative; the in-memory
/// index can always be rebuilt. Cooperative writers share a persistent file lock.
/// </summary>
public sealed class AssetDatabase
{
    private const string CacheDirectoryName = ".blade";
    private const string TemporaryPrefix = ".blade-tmp-";
    private readonly object _gate = new();
    private readonly StringComparer _pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly StringComparison _pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private Dictionary<Guid, AssetRecord> _byGuid = [];
    private Dictionary<string, AssetRecord> _byPath;
    private Dictionary<Guid, AssetMetadata> _metadata = [];
    private Dictionary<Guid, string> _metadataPaths = [];
    private ReadOnlyCollection<AssetRecord> _assets = Array.AsReadOnly(Array.Empty<AssetRecord>());
    private ReadOnlyCollection<string> _warnings = Array.AsReadOnly(Array.Empty<string>());

    public AssetDatabase(string assetsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetsDirectory);
        AssetsDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(assetsDirectory));
        _byPath = new Dictionary<string, AssetRecord>(_pathComparer);
    }

    public string AssetsDirectory { get; }
    public IReadOnlyCollection<AssetRecord> Assets { get { lock (_gate) return _assets; } }
    public IReadOnlyList<string> Warnings { get { lock (_gate) return _warnings; } }

    public void Refresh() => Refresh(cleanupOrphanedMetadata: false);

    /// <summary>Rebuilds the index and optionally removes valid sidecars whose assets are gone.</summary>
    public void Refresh(bool cleanupOrphanedMetadata) => Refresh(cleanupOrphanedMetadata, CancellationToken.None);

    internal void Refresh(bool cleanupOrphanedMetadata, CancellationToken cancellation)
    {
        lock (_gate)
        {
            using var fileLock = AcquireFileLock(cancellation);
            RefreshCore(cleanupOrphanedMetadata, cancellation);
        }
    }

    public AssetRecord? Find(Guid guid) => WithFreshIndex(() => _byGuid.GetValueOrDefault(guid));

    public AssetReference GetReference(string assetsRelativePath, ulong localId = 0)
    {
        string relative = NormalizeRelativePath(assetsRelativePath);
        return WithFreshIndex(() =>
        {
            if (!_byPath.TryGetValue(relative, out var record))
                throw new FileNotFoundException($"The asset is not available: {relative}");
            var reference = new AssetReference(record.Guid, localId);
            ResolveCore(reference);
            return reference;
        });
    }

    public string Resolve(AssetReference reference) => WithFreshIndex(() => ResolveCore(reference));

    internal string? IndexedImporterSettings(Guid guid)
    {
        lock (_gate) return _metadata[guid].GetImporterSettingsJson();
    }

    internal bool HasIndexedSubAsset(Guid guid, string key, string type)
    {
        lock (_gate) return _metadata[guid].HasSubAsset(key, type);
    }

    // A catalog already validated the entire tree at refresh. Check the requested
    // file and its sidecar again, falling back to a full scan if the GUID moved.
    internal (string Path, AssetMetadata Metadata) ReadIndexedAsset(Guid guid)
    {
        lock (_gate)
        {
            using var fileLock = AcquireFileLock();
            try { return ReadAsset(Require(guid)); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
            {
                RefreshCore();
                return ReadAsset(Require(guid));
            }
        }
    }

    // Importers run outside the file lock. Merge every key into the latest
    // sidecar in one write, retaining IDs allocated by other editors meanwhile.
    internal void ApplyImport(Guid guid, string path, string? settings, string? updatedSettings,
        IReadOnlyList<(string Key, string Type)> subAssets, CancellationToken cancellation = default)
    {
        lock (_gate)
        {
            bool changed = updatedSettings != null && updatedSettings != settings;
            using var fileLock = AcquireFileLock(cancellation);
            var current = ReadAsset(Require(guid));
            var metadata = current.Metadata;
            if (!_pathComparer.Equals(path, current.Path) || metadata.GetImporterSettingsJson() != settings)
                throw new IOException($"Asset changed during import: {path}");
            if (changed) metadata.SetImporterSettingsJson(updatedSettings);
            foreach (var (key, type) in subAssets)
            {
                metadata.GetOrCreate(key, type, out bool created);
                changed |= created;
            }
            if (!changed) return;
            WriteExistingMetadata(_metadataPaths[guid], metadata);
            _metadata[guid] = metadata;
        }
    }

    public void Move(AssetReference reference, string destinationRelativePath)
    {
        string destinationRelative = NormalizeRelativePath(destinationRelativePath);
        WithFreshIndex(() =>
        {
            var record = Require(reference.Guid);
            string source = ResolveCore(reference);
            string destination = FullPath(destinationRelative);
            if (string.Equals(source, destination, StringComparison.Ordinal))
                return 0;
            if (record.IsFolder && IsWithin(source, destination))
                throw new IOException("An asset folder cannot be moved into itself.");
            string sourceMetadata = _metadataPaths[record.Guid];
            string destinationMetadata = destination + ".meta";

            bool caseOnly = _pathComparer.Equals(record.RelativePath, destinationRelative);
            if (caseOnly)
            {
                // Only the indexed source may occupy this platform-equivalent
                // name. All publication moves below still forbid overwriting.
                if (!_byPath.TryGetValue(destinationRelative, out var owner) || owner.Guid != record.Guid)
                    throw new IOException($"The asset destination belongs to another asset: {destinationRelative}");
                MoveCaseOnly(source, destination, sourceMetadata, destinationMetadata, record.IsFolder);
            }
            else
            {
                RequireDestinationFree(destinationRelative, destination);
                MoveEntry(source, destination, record.IsFolder);
                try
                {
                    File.Move(sourceMetadata, destinationMetadata, overwrite: false);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    try { MoveEntry(destination, source, record.IsFolder); }
                    catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                    {
                        throw new IOException("The metadata move failed and the asset could not be moved back.",
                            new AggregateException(failure, rollback));
                    }
                    throw;
                }
            }

            var records = new Dictionary<Guid, AssetRecord>(_byGuid);
            var metaPaths = new Dictionary<Guid, string>(_metadataPaths);
            string oldPrefix = record.RelativePath + "/";
            string sourcePrefix = source + Path.DirectorySeparatorChar;
            foreach (var item in _byGuid.Values)
            {
                bool isRoot = item.Guid == record.Guid;
                if (!isRoot && (!record.IsFolder || !item.RelativePath.StartsWith(oldPrefix, _pathComparison)))
                    continue;
                string nextPath = isRoot ? destinationRelative
                    : destinationRelative + "/" + item.RelativePath[oldPrefix.Length..];
                records[item.Guid] = item with { RelativePath = nextPath };
                metaPaths[item.Guid] = isRoot ? destinationMetadata
                    : destination + Path.DirectorySeparatorChar + _metadataPaths[item.Guid][sourcePrefix.Length..];
            }
            Publish(records, _metadata, metaPaths, _warnings.ToList());
            return 0;
        });
    }

    /// <summary>
    /// Duplicates a regular file with a new asset GUID and unchanged sub-asset IDs.
    /// References inside the file are copied verbatim and are not remapped.
    /// </summary>
    public AssetReference Duplicate(AssetReference reference, string destinationRelativePath)
    {
        string destinationRelative = NormalizeRelativePath(destinationRelativePath);
        return WithFreshIndex(() =>
        {
            var record = Require(reference.Guid);
            string source = ResolveCore(reference);
            if (record.IsFolder)
                throw new NotSupportedException("Folder duplication is not implemented; duplicate regular files individually.");
            string destination = FullPath(destinationRelative);
            RequireDestinationFree(destinationRelative, destination);
            var sourceMetadata = ReadKnownMetadata(record);
            Guid guid = NewGuid(_byGuid);
            var duplicateMetadata = sourceMetadata.DuplicateWithGuid(guid);
            byte[] metadataBytes = duplicateMetadata.Serialize();
            string temporary = TemporaryPath(destination);
            byte[]? copiedHash = null;
            bool copied = false;
            bool metadataCreated = false;
            byte[]? metadataHash = null;
            try
            {
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }
                copiedHash = HashFile(temporary);
                CheckNoLinks(destination);
                File.Move(temporary, destination, overwrite: false);
                copied = true;
                WriteNewMetadata(destination + ".meta", metadataBytes);
                metadataCreated = true;
                metadataHash = SHA256.HashData(metadataBytes);
                duplicateMetadata.MarkWritten(metadataBytes);
                var records = new Dictionary<Guid, AssetRecord>(_byGuid)
                {
                    [guid] = new AssetRecord(guid, destinationRelative, false)
                };
                var metadata = new Dictionary<Guid, AssetMetadata>(_metadata) { [guid] = duplicateMetadata };
                var metaPaths = new Dictionary<Guid, string>(_metadataPaths) { [guid] = destination + ".meta" };
                Publish(records, metadata, metaPaths, _warnings.ToList());
                return new AssetReference(guid, reference.LocalId);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                try
                {
                    if (metadataCreated && metadataHash is not null)
                        DeleteOwnedFile(destination + ".meta", metadataHash);
                    if (copied && copiedHash is not null)
                        DeleteOwnedFile(destination, copiedHash);
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("File duplication failed and its partial output could not be removed.",
                        new AggregateException(failure, rollback));
                }
                throw;
            }
            finally
            {
                // An incomplete copy never becomes an ordinary indexed asset.
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        });
    }

    public AssetReference GetOrCreateSubAsset(Guid guid, string stableKey, string type) =>
        GetOrCreateSubAssets(guid, [(stableKey, type)])[0];

    /// <summary>Allocates stable references for one import and publishes the result in a single metadata write.</summary>
    public IReadOnlyList<AssetReference> GetOrCreateSubAssets(Guid guid, IEnumerable<(string Key, string Type)> assets,
        IReadOnlyList<(string NodeKey, string? ParentKey, string[] MeshKeys)>? hierarchy = null)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var requested = assets.ToArray();
        foreach (var (key, type) in requested)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            ArgumentException.ThrowIfNullOrWhiteSpace(type);
        }

        return WithFreshIndex(() =>
        {
            var record = Require(guid);
            ResolveCore(new AssetReference(guid));
            // Re-read under the process-wide file lock, never allocate from a
            // different database instance's stale in-memory nextLocalId.
            var metadata = ReadKnownMetadata(record);
            var references = new AssetReference[requested.Length];
            bool changed = false;
            for (int index = 0; index < requested.Length; index++)
            {
                var (key, type) = requested[index];
                ulong localId = metadata.GetOrCreate(key, type, out bool created);
                references[index] = new AssetReference(guid, localId);
                changed |= created;
            }
            if (hierarchy != null)
            {
                var ids = requested.Select((item, index) => (item.Key, references[index].LocalId))
                    .ToDictionary(item => item.Key, item => item.LocalId, StringComparer.Ordinal);
                changed |= metadata.SetModelHierarchy(hierarchy.Select(node => new AssetHierarchyNode(ids[node.NodeKey],
                    node.ParentKey == null ? 0 : ids[node.ParentKey], node.MeshKeys.Select(key => ids[key]).ToArray())).ToArray());
            }
            if (changed)
            {
                WriteExistingMetadata(_metadataPaths[guid], metadata);
                _metadata[guid] = metadata;
            }
            return references;
        });
    }

    public IReadOnlyList<(string Key, ulong LocalId, string Type)> GetSubAssets(Guid guid) =>
        WithFreshIndex(() => ReadKnownMetadata(Require(guid)).GetSubAssets());

    public IReadOnlyList<AssetHierarchyNode> GetModelHierarchy(Guid guid) =>
        WithFreshIndex(() => ReadKnownMetadata(Require(guid)).GetModelHierarchy());

    public string? GetImporterSettingsJson(Guid guid) =>
        WithFreshIndex(() => ReadKnownMetadata(Require(guid)).GetImporterSettingsJson());

    public void SetImporterSettingsJson(Guid guid, string? settingsJson) =>
        WithFreshIndex(() =>
        {
            var record = Require(guid);
            var metadata = ReadKnownMetadata(record);
            metadata.SetImporterSettingsJson(settingsJson);
            WriteExistingMetadata(_metadataPaths[guid], metadata);
            _metadata[guid] = metadata;
            return 0;
        });

    private T WithFreshIndex<T>(Func<T> action)
    {
        lock (_gate)
        {
            using var fileLock = AcquireFileLock();
            RefreshCore();
            return action();
        }
    }

    private sealed record Candidate(string FullPath, string RelativePath, bool IsFolder);

    private void RefreshCore(bool cleanupOrphanedMetadata = false, CancellationToken cancellation = default)
    {
        var candidates = new List<Candidate>();
        var sidecars = new Dictionary<string, string>(_pathComparer);
        Scan(AssetsDirectory);
        var records = new Dictionary<Guid, AssetRecord>();
        var metadata = new Dictionary<Guid, AssetMetadata>();
        var metadataPaths = new Dictionary<Guid, string>();
        var missing = new List<Candidate>();
        var warnings = new List<string>();

        // Validate every existing owned sidecar and all GUID uniqueness before
        // creating even one missing sidecar. A failed scan retains the old index.
        foreach (var candidate in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!sidecars.TryGetValue(candidate.FullPath, out var path))
            {
                missing.Add(candidate);
                continue;
            }
            Add(candidate, ReadMetadata(path), path);
        }

        foreach (var candidate in missing)
        {
            cancellation.ThrowIfCancellationRequested();
            string path = candidate.FullPath + ".meta";
            var value = AssetMetadata.Create(NewGuid(records));
            byte[] bytes = value.Serialize();
            try
            {
                WriteNewMetadata(path, bytes);
                value.MarkWritten(bytes);
            }
            catch (IOException) when (EntryExists(path))
            {
                // A concurrent creator owns the published sidecar; accept its
                // validated identity instead of overwriting it with ours.
                value = ReadMetadata(path);
            }
            Add(candidate, value, path);
        }

        var ownedPaths = new HashSet<string>(candidates.Select(candidate => candidate.FullPath), _pathComparer);
        foreach (var (owner, path) in sidecars)
        {
            cancellation.ThrowIfCancellationRequested();
            if (ownedPaths.Contains(owner))
                continue;
            string relative = Path.GetRelativePath(AssetsDirectory, path).Replace('\\', '/');
            try
            {
                if (cleanupOrphanedMetadata && TryRemoveOrphanMetadata(owner, path))
                    continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not remove orphan asset metadata '{relative}': {error.Message}");
                continue;
            }
            warnings.Add($"Orphan asset metadata: {relative}");
        }
        Publish(records, metadata, metadataPaths, warnings);
        return;

        void Add(Candidate candidate, AssetMetadata value, string path)
        {
            if (records.TryGetValue(value.Guid, out var existing))
                throw new InvalidDataException($"Duplicate asset GUID {value.Guid:D}: '{existing.RelativePath}' and '{candidate.RelativePath}'.");
            records.Add(value.Guid, new AssetRecord(value.Guid, candidate.RelativePath, candidate.IsFolder));
            metadata.Add(value.Guid, value);
            metadataPaths.Add(value.Guid, path);
        }

        void Scan(string directory)
        {
            // Directory enumeration already supplies attributes. Check the
            // parent chain once per directory and still recheck every sidecar
            // at the point where it is opened or written.
            CheckNoLinks(directory);
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(item => item.Name, _pathComparer))
            {
                cancellation.ThrowIfCancellationRequested();
                string name = entry.Name;
                if (IsReserved(name))
                    continue;
                string path = entry.FullName;
                var attributes = entry.Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Linked paths cannot be used as assets or metadata: {path}");
                bool folder = (attributes & FileAttributes.Directory) != 0;
                if (IsMetadata(name))
                {
                    if (folder)
                        throw new InvalidDataException($"A metadata sidecar must be a regular file: {path}");
                    string owner = path[..^5];
                    if (!sidecars.TryAdd(owner, path))
                        throw new InvalidDataException($"More than one metadata sidecar refers to '{owner}'.");
                    continue;
                }
                candidates.Add(new Candidate(path,
                    Path.GetRelativePath(AssetsDirectory, path).Replace('\\', '/'), folder));
                if (folder)
                    Scan(path);
            }
        }
    }

    private bool TryRemoveOrphanMetadata(string owner, string path)
    {
        string name = Path.GetFileName(owner);
        if (!IsWithin(AssetsDirectory, owner) || IsMetadata(name) || IsReserved(name))
            return false;

        CheckNoLinks(owner);
        if (EntryExists(owner) || (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            return false;

        byte[] expectedHash;
        try { expectedHash = SHA256.HashData(ReadMetadata(path).OriginalBytes!); }
        catch (InvalidDataException) { return false; }

        // Stage beside the sidecar so the rename stays on the same filesystem.
        // Recheck both the bytes and owner after the rename before deleting it.
        string staged = TemporaryPath(path);
        CheckNoLinks(staged);
        CheckNoLinks(path);
        if (EntryExists(owner))
            return false;
        File.Move(path, staged, overwrite: false);
        try
        {
            if (!HashFile(staged).AsSpan().SequenceEqual(expectedHash) || EntryExists(owner))
                return false;
            File.Delete(staged);
            return true;
        }
        finally
        {
            if (EntryExists(staged))
            {
                try
                {
                    CheckNoLinks(staged);
                    CheckNoLinks(path);
                    File.Move(staged, path, overwrite: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"The staged asset metadata was retained at '{staged}'.", error);
                }
            }
        }
    }

    private void Publish(Dictionary<Guid, AssetRecord> records, Dictionary<Guid, AssetMetadata> metadata,
        Dictionary<Guid, string> metadataPaths, List<string> warnings)
    {
        var paths = new Dictionary<string, AssetRecord>(_pathComparer);
        foreach (var record in records.Values)
            paths.Add(record.RelativePath, record);
        var assets = Array.AsReadOnly(records.Values.OrderBy(record => record.RelativePath, _pathComparer).ToArray());
        var messages = Array.AsReadOnly(warnings.ToArray());
        _byGuid = records;
        _byPath = paths;
        _metadata = metadata;
        _metadataPaths = metadataPaths;
        _assets = assets;
        _warnings = messages;
    }

    private AssetRecord Require(Guid guid) => _byGuid.GetValueOrDefault(guid)
        ?? throw new FileNotFoundException($"The asset GUID is not available: {guid:D}");

    private string ResolveCore(AssetReference reference)
    {
        var (path, metadata) = ReadAsset(Require(reference.Guid));
        if (!metadata.Contains(reference.LocalId))
            throw new KeyNotFoundException($"Asset {reference.Guid:D} has no sub-asset id {reference.LocalId}.");
        return path;
    }

    private (string Path, AssetMetadata Metadata) ReadAsset(AssetRecord record)
    {
        string path = FullPath(record.RelativePath);
        if (!EntryExists(path))
            throw new FileNotFoundException($"The asset file is no longer available: {record.RelativePath}", path);
        return (path, ReadKnownMetadata(record));
    }

    private AssetMetadata ReadKnownMetadata(AssetRecord record)
    {
        var metadata = ReadMetadata(_metadataPaths[record.Guid]);
        if (metadata.Guid != record.Guid)
            throw new InvalidDataException($"The metadata identity changed for '{record.RelativePath}'; refresh the asset index.");
        return metadata;
    }

    private static AssetMetadata ReadMetadata(string path)
    {
        CheckNoLinks(path);
        return AssetMetadata.Read(path);
    }

    private string NormalizeRelativePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalized = path.Replace('\\', '/');
        if (Path.IsPathRooted(path) || normalized.StartsWith('/') ||
            normalized.Length >= 2 && char.IsLetter(normalized[0]) && normalized[1] == ':')
            throw new ArgumentException("Asset paths must be relative to Assets.", nameof(path));
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or ".." || IsMetadata(part) || IsReserved(part) ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ArgumentException("Asset paths cannot escape Assets or select metadata/cache files.", nameof(path));
        return string.Join('/', parts);
    }

    private string FullPath(string relative)
    {
        string path = Path.GetFullPath(Path.Combine(AssetsDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsWithin(AssetsDirectory, path))
            throw new ArgumentException("The asset path escapes Assets.", nameof(relative));
        CheckNoLinks(path);
        return path;
    }

    private bool IsWithin(string directory, string path)
    {
        string prefix = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, _pathComparison);
    }

    private void RequireDestinationFree(string relative, string destination)
    {
        CheckNoLinks(destination);
        CheckNoLinks(destination + ".meta");
        if (EntryExists(destination) || EntryExists(destination + ".meta") || _byPath.ContainsKey(relative))
            throw new IOException($"The asset destination already exists: {relative}");
        string parent = Path.GetDirectoryName(destination)!;
        CheckNoLinks(parent);
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException($"The destination asset folder does not exist: {parent}");
    }

    private FileStream AcquireFileLock(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        CheckNoLinks(AssetsDirectory);
        Directory.CreateDirectory(AssetsDirectory);
        CheckNoLinks(AssetsDirectory);
        string cache = Path.Combine(AssetsDirectory, CacheDirectoryName);
        CheckNoLinks(cache);
        Directory.CreateDirectory(cache);
        CheckNoLinks(cache);
        string path = Path.Combine(cache, "assetdb.lock");
        var watch = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            CheckNoLinks(path);
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error)
            {
                if (watch.Elapsed >= TimeSpan.FromSeconds(10))
                    throw new IOException("The asset database is locked by another writer.", error);
                Thread.Sleep(10);
            }
        }
    }

    private static bool IsMetadata(string name) => name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
    private static bool IsReserved(string name) =>
        name.Equals(CacheDirectoryName, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void CheckNoLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Linked paths cannot be used as assets or metadata: {current}");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    private static Guid NewGuid(Dictionary<Guid, AssetRecord> records)
    {
        Guid id;
        do { id = Guid.NewGuid(); } while (id == Guid.Empty || records.ContainsKey(id));
        return id;
    }

    private static void MoveCaseOnly(string source, string destination, string sourceMetadata,
        string destinationMetadata, bool folder)
    {
        string temporary = TemporaryPath(source);
        string temporaryMetadata = temporary + ".meta";
        CheckNoLinks(sourceMetadata);
        CheckNoLinks(destinationMetadata);
        bool assetStaged = false;
        bool assetPublished = false;
        bool metadataStaged = false;
        try
        {
            MoveEntry(source, temporary, folder);
            assetStaged = true;
            File.Move(sourceMetadata, temporaryMetadata, overwrite: false);
            metadataStaged = true;
            MoveEntry(temporary, destination, folder);
            assetStaged = false;
            assetPublished = true;
            File.Move(temporaryMetadata, destinationMetadata, overwrite: false);
            metadataStaged = false;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            var errors = new List<Exception> { failure };
            if (metadataStaged)
            {
                try { File.Move(temporaryMetadata, sourceMetadata, overwrite: false); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    errors.Add(rollback);
                }
            }
            if (assetPublished)
            {
                // The reverse case-only rename also needs a distinct temporary
                // name on Windows; a direct rename aliases the current entry.
                try
                {
                    MoveEntry(destination, temporary, folder);
                    assetStaged = true;
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    errors.Add(rollback);
                }
            }
            if (assetStaged)
            {
                try { MoveEntry(temporary, source, folder); }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    errors.Add(rollback);
                }
            }
            if (errors.Count > 1)
                throw new IOException("The case-only asset rename failed; original data was retained where rollback was blocked.",
                    new AggregateException(errors));
            throw;
        }
    }

    private static void MoveEntry(string source, string destination, bool folder)
    {
        CheckNoLinks(source);
        CheckNoLinks(destination);
        if (folder)
            Directory.Move(source, destination);
        else
            File.Move(source, destination, overwrite: false);
    }

    private static void WriteNewMetadata(string path, byte[] bytes)
    {
        CheckNoLinks(path);
        string temporary = TemporaryPath(path);
        try
        {
            WriteTemporary(temporary, bytes);
            CheckNoLinks(path);
            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static void WriteExistingMetadata(string path, AssetMetadata metadata)
    {
        CheckNoLinks(path);
        byte[] original = metadata.OriginalBytes ?? throw new InvalidOperationException("Existing metadata was not read first.");
        byte[] bytes = metadata.Serialize();
        string temporary = TemporaryPath(path);
        try
        {
            WriteTemporary(temporary, bytes);
            CheckNoLinks(path);
            var current = ReadMetadata(path);
            if (current.OriginalBytes is not { } currentBytes || !currentBytes.AsSpan().SequenceEqual(original))
                throw new IOException("Asset metadata changed while it was being edited.");
            File.Move(temporary, path, overwrite: true);
            metadata.MarkWritten(bytes);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static string TemporaryPath(string target) => Path.Combine(Path.GetDirectoryName(target)!,
        TemporaryPrefix + Guid.NewGuid().ToString("N") + ".tmp");

    private static void WriteTemporary(string path, byte[] bytes)
    {
        CheckNoLinks(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static byte[] HashFile(string path)
    {
        CheckNoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return SHA256.HashData(stream);
    }

    private static void DeleteOwnedFile(string path, byte[] expectedHash)
    {
        CheckNoLinks(path);
        if (!EntryExists(path))
            return;
        if (!HashFile(path).AsSpan().SequenceEqual(expectedHash))
            throw new IOException($"A partial output was modified by another writer and was retained: {path}");
        File.Delete(path);
    }
}
