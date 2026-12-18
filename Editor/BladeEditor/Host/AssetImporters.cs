using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BladeEditor.Extensibility;

/// <summary>Whether an asset file is recognized by an engine/package importer or treated as miscellaneous.</summary>
public enum ImportedAssetCategory
{
    Miscellaneous = 0,
    EngineAsset = 1
}

/// <summary>Engine asset classification assigned by a registered importer.</summary>
public enum ImportedAssetKind
{
    Other = 0,
    Folder,
    Scene,
    Image,
    Model,
    Audio,
    Script,
    Prefab,
    Material,
    Shader,
    Mesh
}

/// <summary>A sub-asset produced during import (for example Texture2D or Sprite slices).</summary>
public sealed record ImportedSubAsset(string StableKey, string Name, string Type, object? Payload = null);

/// <summary>Context passed to asset preprocessors, importers, and postprocessors.</summary>
public sealed class AssetImportContext
{
    private readonly List<ImportedSubAsset> _subAssets = [];
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    public AssetImportContext(Guid assetId, string assetPath, string relativePath, string? importerSettingsJson = null)
    {
        AssetId = assetId;
        AssetPath = Path.GetFullPath(assetPath);
        RelativePath = relativePath;
        Extension = Path.GetExtension(assetPath).ToLowerInvariant();
        ImporterSettingsJson = importerSettingsJson;
    }

    public Guid AssetId { get; }
    public string AssetPath { get; }
    public string RelativePath { get; }
    public string Extension { get; }
    public string? ImporterSettingsJson { get; set; }
    public string? UpdatedSettingsJson { get; set; }
    public ImportedAssetCategory Category { get; set; } = ImportedAssetCategory.Miscellaneous;
    public ImportedAssetKind Kind { get; set; } = ImportedAssetKind.Other;
    public IReadOnlyList<ImportedSubAsset> SubAssets => _subAssets;

    public void AddSubAsset(string stableKey, string name, string type, object? payload = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stableKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        if (!_keys.Add(stableKey))
            throw new InvalidOperationException($"Duplicate sub-asset key '{stableKey}'.");
        _subAssets.Add(new ImportedSubAsset(stableKey, name, type, payload));
    }
}

/// <summary>Result of importing an asset through the Editor import pipeline.</summary>
public sealed record AssetImportResult(
    Guid AssetId,
    string ImporterId,
    ImportedAssetCategory Category,
    ImportedAssetKind Kind,
    IReadOnlyList<ImportedSubAsset> SubAssets,
    string? UpdatedSettingsJson);

/// <summary>Handles classification and import of one or more file extensions (similar to Unity ScriptedImporter).</summary>
public interface IAssetImporter
{
    string ImporterId { get; }
    IReadOnlyList<string> Extensions { get; }
    ImportedAssetKind Kind { get; }
    void Import(AssetImportContext context);
}

/// <summary>Pre/post-processes assets during import (similar to Unity AssetPostprocessor).</summary>
public interface IAssetPostprocessor
{
    int Order => 0;
    void OnPreprocessAsset(AssetImportContext context) { }
    void OnPostprocessAsset(AssetImportContext context) { }
}

/// <summary>Declarative Inspector UI builder exposed by the Editor host to importer/package extensions.</summary>
public interface IInspectorFields
{
    void Header(string title);
    void Message(string message, bool multiline = false);
    void ReadOnlyText(string label, string value);
    void ReadOnlyText(string label, Func<string> read);
    void Toggle(string label, Func<bool> read, Action<bool> write);
    void Number(string label, Func<double> read, Func<double, bool> write, string? hint = null);
    void FloatNumber(string label, Func<float> read, Func<double, bool> write, string? hint = null) =>
        Number(label, () => read(), write, hint);
    void Slider(string label, double min, double max, Func<double> read, Action<double> write, bool wholeNumbers = false);
    void Text(string label, Func<string> read, Func<string, bool> write, string hint, bool multiline = false);
    void Choice<T>(string label, IReadOnlyList<T> options, Func<T> read, Action<T> write);
    void Vector2(string label, Func<(float X, float Y)> read, Action<(float X, float Y)> write);
    void Button(string label, string caption, Action onClick);
    void ImagePreview(string assetPath, int maxHeight = 160);
    IInspectorFields Group(string label, bool expanded = false);
    IInspectorFields Section();
    void Clear();
    void RefreshValues();
}

/// <summary>Context passed to an asset importer's custom Inspector UI.</summary>
public sealed class AssetInspectorContext
{
    public AssetInspectorContext(
        Guid assetId,
        string assetPath,
        string relativePath,
        IInspectorFields fields,
        Func<string?> readSettingsJson,
        Action<string?> writeSettingsJsonAndReimport,
        Func<AssetImportResult?> getImportResult,
        Func<IReadOnlyList<(string Key, ulong LocalId, string Type)>> getSubAssets)
    {
        AssetId = assetId;
        AssetPath = assetPath;
        RelativePath = relativePath;
        Fields = fields;
        ReadSettingsJson = readSettingsJson;
        WriteSettingsJsonAndReimport = writeSettingsJsonAndReimport;
        GetImportResult = getImportResult;
        GetSubAssets = getSubAssets;
    }

    public Guid AssetId { get; }
    public string AssetPath { get; }
    public string RelativePath { get; }
    public IInspectorFields Fields { get; }
    public Func<string?> ReadSettingsJson { get; }
    public Action<string?> WriteSettingsJsonAndReimport { get; }
    public Func<AssetImportResult?> GetImportResult { get; }
    public Func<IReadOnlyList<(string Key, ulong LocalId, string Type)>> GetSubAssets { get; }
}

/// <summary>Custom Inspector renderer owned by an importer package (similar to Unity AssetImporterEditor).</summary>
public interface IAssetImporterInspector
{
    string ImporterId { get; }
    void Draw(AssetInspectorContext context);
}

/// <summary>Editor-hosted registry of asset importers and import pre/post-processors.</summary>
public sealed class AssetImporterRegistry : IDisposable
{
    private sealed record ImporterEntry(IAssetImporter Importer, int Priority, long Sequence);
    private readonly object _gate = new();
    private readonly List<ImporterEntry> _importers = [];
    private readonly List<IAssetPostprocessor> _postprocessors = [];
    private readonly Dictionary<string, IAssetImporterInspector> _inspectors = new(StringComparer.Ordinal);
    private long _sequence;
    private bool _disposed;

    public event EventHandler? Changed;

    internal bool HasPostprocessors { get { lock (_gate) return _postprocessors.Count != 0; } }

    public IDisposable RegisterImporter(IAssetImporter importer, int priority = 0)
    {
        ArgumentNullException.ThrowIfNull(importer);
        ArgumentException.ThrowIfNullOrWhiteSpace(importer.ImporterId);
        if (importer.Extensions == null || importer.Extensions.Count == 0)
            throw new ArgumentException("An asset importer must declare at least one file extension.", nameof(importer));

        ImporterEntry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            entry = new ImporterEntry(importer, priority, ++_sequence);
            _importers.Add(entry);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return new Lease(() =>
        {
            bool removed;
            lock (_gate) removed = _importers.Remove(entry);
            if (removed) Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    public IDisposable RegisterPostprocessor(IAssetPostprocessor postprocessor)
    {
        ArgumentNullException.ThrowIfNull(postprocessor);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _postprocessors.Add(postprocessor);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return new Lease(() =>
        {
            bool removed;
            lock (_gate) removed = _postprocessors.Remove(postprocessor);
            if (removed) Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    public IDisposable RegisterInspector(IAssetImporterInspector inspector)
    {
        ArgumentNullException.ThrowIfNull(inspector);
        ArgumentException.ThrowIfNullOrWhiteSpace(inspector.ImporterId);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _inspectors[inspector.ImporterId] = inspector;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return new Lease(() =>
        {
            bool removed;
            lock (_gate)
            {
                removed = _inspectors.TryGetValue(inspector.ImporterId, out var current) && ReferenceEquals(current, inspector);
                if (removed) _inspectors.Remove(inspector.ImporterId);
            }
            if (removed) Changed?.Invoke(this, EventArgs.Empty);
        });
    }

    public IAssetImporterInspector? FindInspector(string importerId)
    {
        if (string.IsNullOrWhiteSpace(importerId)) return null;
        lock (_gate) return _inspectors.GetValueOrDefault(importerId);
    }

    public IAssetImporter? FindImporter(string path)
    {
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return null;
        lock (_gate)
        {
            return _importers
                .Where(entry => entry.Importer.Extensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(entry => entry.Priority)
                .ThenByDescending(entry => entry.Sequence)
                .Select(entry => entry.Importer)
                .FirstOrDefault();
        }
    }

    public ImportedAssetKind Classify(string path, out ImportedAssetCategory category)
    {
        if (FindImporter(path) is { } importer)
        {
            category = importer.Kind == ImportedAssetKind.Other
                ? ImportedAssetCategory.Miscellaneous
                : ImportedAssetCategory.EngineAsset;
            return importer.Kind;
        }
        category = ImportedAssetCategory.Miscellaneous;
        return ImportedAssetKind.Other;
    }

    public AssetImportResult RunImport(Guid assetId, string fullPath, string relativePath, string? settingsJson = null)
    {
        IAssetImporter? importer;
        IAssetPostprocessor[] processors;
        lock (_gate)
        {
            importer = FindImporter(fullPath);
            processors = _postprocessors.OrderBy(p => p.Order).ToArray();
        }

        var context = new AssetImportContext(assetId, fullPath, relativePath, settingsJson);
        if (importer != null)
        {
            context.Kind = importer.Kind;
            context.Category = importer.Kind == ImportedAssetKind.Other
                ? ImportedAssetCategory.Miscellaneous
                : ImportedAssetCategory.EngineAsset;
        }

        foreach (var processor in processors)
            processor.OnPreprocessAsset(context);

        importer?.Import(context);

        foreach (var processor in processors)
            processor.OnPostprocessAsset(context);

        return new AssetImportResult(
            assetId,
            importer?.ImporterId ?? "builtin.misc",
            context.Category,
            context.Kind,
            context.SubAssets,
            context.UpdatedSettingsJson);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _importers.Clear();
            _postprocessors.Clear();
            _inspectors.Clear();
        }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
