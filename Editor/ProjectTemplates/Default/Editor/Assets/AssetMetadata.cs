using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BladeProject.Assets;

// Keep the original JSON object so importer settings and unknown extensions
// survive sub-asset allocation and duplication without a lossy DTO conversion.
internal sealed class AssetMetadata
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    private sealed record SubAsset(ulong Id, string Type);
    private readonly Dictionary<string, SubAsset> _subAssets = new(StringComparer.Ordinal);
    private readonly HashSet<ulong> _localIds = [];
    private readonly JsonObject _document;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal Guid Guid { get; }
    internal byte[]? OriginalBytes { get; private set; }
    internal ulong NextLocalId { get; private set; }

    private AssetMetadata(JsonObject document, byte[]? originalBytes)
    {
        _document = document;
        OriginalBytes = originalBytes;
        if (document["version"] is not JsonValue version || !version.TryGetValue<int>(out int number) || number != 1)
            throw new InvalidDataException("Asset metadata requires version 1.");

        bool hasId = document.TryGetPropertyValue("id", out var idNode);
        bool hasAlias = document.TryGetPropertyValue("guid", out var aliasNode);
        Guid id = hasId ? ReadGuid(idNode, "id") : System.Guid.Empty;
        Guid alias = hasAlias ? ReadGuid(aliasNode, "guid") : System.Guid.Empty;
        if (!hasId && !hasAlias)
            throw new InvalidDataException("Asset metadata requires an id GUID.");
        if (hasId && hasAlias && id != alias)
            throw new InvalidDataException("Asset metadata id and guid fields disagree.");
        Guid = hasId ? id : alias;

        ulong maximum = 0;
        if (document.TryGetPropertyValue("subAssets", out var subNode))
        {
            if (subNode is not JsonArray array)
                throw new InvalidDataException("Asset metadata subAssets must be an array.");
            foreach (var node in array)
            {
                if (node is not JsonObject sub ||
                    sub["key"] is not JsonValue keyNode || !keyNode.TryGetValue<string>(out var key) || string.IsNullOrWhiteSpace(key) ||
                    sub["type"] is not JsonValue typeNode || !typeNode.TryGetValue<string>(out var type) || string.IsNullOrWhiteSpace(type) ||
                    sub["id"] is not JsonValue localNode || !localNode.TryGetValue<ulong>(out ulong localId) || localId == 0)
                    throw new InvalidDataException("Each sub-asset requires a nonempty key/type and a nonzero UInt64 id.");
                if (!_subAssets.TryAdd(key, new SubAsset(localId, type)) || !_localIds.Add(localId))
                    throw new InvalidDataException("Asset metadata contains a duplicate sub-asset key or id.");
                maximum = Math.Max(maximum, localId);
            }
        }

        if (document.TryGetPropertyValue("nextLocalId", out var nextNode))
        {
            if (nextNode is not JsonValue value || !value.TryGetValue<ulong>(out ulong next) || next == 0 || next <= maximum)
                throw new InvalidDataException("Asset metadata nextLocalId must exceed every assigned sub-asset id.");
            NextLocalId = next;
        }
        else
        {
            if (maximum == ulong.MaxValue)
                throw new InvalidDataException("Asset metadata has exhausted its UInt64 sub-asset id range.");
            NextLocalId = maximum + 1;
        }
    }

    private static Guid ReadGuid(JsonNode? node, string field)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) ||
            !System.Guid.TryParse(text, out var guid) || guid == System.Guid.Empty)
            throw new InvalidDataException($"Asset metadata {field} must be a nonempty GUID.");
        return guid;
    }

    internal static AssetMetadata Read(string path)
    {
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            long length = stream.Length;
            if (length > MaximumBytes)
                throw new InvalidDataException($"Asset metadata exceeds the 16 MiB limit: {path}");
            DateTime modified = File.GetLastWriteTimeUtc(path);
            bytes = new byte[checked((int)length)];
            try { stream.ReadExactly(bytes); }
            catch (EndOfStreamException error)
            {
                throw new InvalidDataException($"Asset metadata changed while being read: {path}", error);
            }
            if (stream.ReadByte() != -1 || stream.Length != length || File.GetLastWriteTimeUtc(path) != modified)
                throw new InvalidDataException($"Asset metadata changed while being read: {path}");
        }
        try
        {
            if (JsonNode.Parse(bytes) is not JsonObject document)
                throw new InvalidDataException("Asset metadata must be a JSON object.");
            return new AssetMetadata(document, bytes);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException($"Invalid asset metadata JSON: {path}", error);
        }
    }

    internal static AssetMetadata Create(Guid guid) => new(new JsonObject
    {
        ["version"] = 1,
        ["id"] = guid.ToString("D")
    }, null);

    internal AssetMetadata DuplicateWithGuid(Guid guid)
    {
        var document = (JsonObject)_document.DeepClone();
        document["id"] = guid.ToString("D");
        if (document.ContainsKey("guid"))
            document["guid"] = guid.ToString("D");
        return new AssetMetadata(document, null);
    }

    internal bool Contains(ulong localId) => localId == 0 || _localIds.Contains(localId);

    internal bool HasSubAsset(string key, string type) =>
        _subAssets.TryGetValue(key, out var asset) && asset.Type == type;

    internal IReadOnlyList<(string Key, ulong Id, string Type)> GetSubAssets() =>
        _subAssets.Select(entry => (entry.Key, entry.Value.Id, entry.Value.Type)).ToArray();

    private static readonly JsonSerializerOptions HierarchyJson = new(JsonSerializerDefaults.Web);

    internal IReadOnlyList<AssetHierarchyNode> GetModelHierarchy()
    {
        try
        {
            return _document["modelHierarchy"]?.Deserialize<AssetHierarchyNode[]>(HierarchyJson) ?? [];
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid model hierarchy metadata.", error);
        }
    }

    internal bool SetModelHierarchy(AssetHierarchyNode[] nodes)
    {
        var hierarchy = JsonSerializer.SerializeToNode(nodes, HierarchyJson);
        if (JsonNode.DeepEquals(_document["modelHierarchy"], hierarchy)) return false;
        _document["modelHierarchy"] = hierarchy;
        return true;
    }

    internal string? GetImporterSettingsJson() =>
        _document.TryGetPropertyValue("importerSettings", out var node) && node != null
            ? node.ToJsonString(JsonOptions)
            : null;

    internal void SetImporterSettingsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            _document.Remove("importerSettings");
        else
            _document["importerSettings"] = JsonNode.Parse(json) ?? throw new InvalidDataException("Importer settings must be valid JSON.");
    }

    internal ulong GetOrCreate(string stableKey, string type, out bool created)
    {
        if (_subAssets.TryGetValue(stableKey, out var existing))
        {
            if (!string.Equals(existing.Type, type, StringComparison.Ordinal))
                throw new InvalidOperationException($"Sub-asset '{stableKey}' already has type '{existing.Type}'.");
            created = false;
            return existing.Id;
        }

        if (NextLocalId == ulong.MaxValue)
            throw new InvalidOperationException("The asset has exhausted its UInt64 sub-asset id range.");
        ulong id = NextLocalId++;
        if (_document["subAssets"] is not JsonArray array)
        {
            array = new JsonArray();
            _document["subAssets"] = array;
        }
        array.Add(new JsonObject { ["key"] = stableKey, ["id"] = id, ["type"] = type });
        _document["nextLocalId"] = NextLocalId;
        _document["id"] = Guid.ToString("D");
        _subAssets.Add(stableKey, new SubAsset(id, type));
        _localIds.Add(id);
        created = true;
        return id;
    }

    internal byte[] Serialize()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(_document.ToJsonString(JsonOptions));
        if (bytes.Length > MaximumBytes)
            throw new InvalidDataException("Asset metadata exceeds the 16 MiB limit.");
        return bytes;
    }

    internal void MarkWritten(byte[] bytes) => OriginalBytes = bytes;
}
