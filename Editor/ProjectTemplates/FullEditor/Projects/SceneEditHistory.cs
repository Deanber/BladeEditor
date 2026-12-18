using System.IO;
using BladeEngine;

namespace BladeEditor.Projects;

/// <summary>Bounded scene snapshots and local asset edits in the order they were authored.</summary>
internal sealed class SceneEditHistory
{
    private sealed record Snapshot(byte[] Bytes, int Selection);
    private sealed record Entry(Snapshot Scene, Action<bool>? ApplyAssetEdit = null);
    private readonly List<Entry> _entries = [];
    private int _position;
    private byte[]? _saved;
    internal bool CanUndo => _position > 0;
    internal bool CanRedo => _position + 1 < _entries.Count;
    internal void Reset(Scene scene, GameObject? selection, bool saved)
    {
        _entries.Clear(); _entries.Add(new(Capture(scene, selection))); _position = 0;
        _saved = saved ? _entries[0].Scene.Bytes : null;
    }
    internal bool Record(Scene scene, GameObject? selection)
    {
        var entry = Capture(scene, selection);
        if (_entries.Count != 0 && entry.Bytes.AsSpan().SequenceEqual(_entries[_position].Scene.Bytes)) return false;
        Append(new(entry));
        return true;
    }
    internal void RecordAssetEdit(Action<bool> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        // The asset is stored independently. Keep the previous structural scene
        // state and retain only the local asset operation for this step.
        Append(new(_entries[_position].Scene, apply));
    }
    private void Append(Entry entry)
    {
        if (_position + 1 < _entries.Count) _entries.RemoveRange(_position + 1, _entries.Count - _position - 1);
        _entries.Add(entry); _position = _entries.Count - 1;
        if (_entries.Count > 128) { _entries.RemoveAt(0); --_position; }
    }
    internal void MarkSaved(Scene scene, GameObject? selection)
    {
        if (_entries[_position].ApplyAssetEdit == null) Record(scene, selection);
        _saved = _entries[_position].Scene.Bytes;
    }
    internal void RefreshCurrent(Scene scene, GameObject? selection)
    {
        var current = _entries[_position];
        var refreshed = Capture(scene, selection);
        if (_saved != null && _saved.AsSpan().SequenceEqual(current.Scene.Bytes)) _saved = refreshed.Bytes;
        _entries[_position] = current with { Scene = refreshed };
    }
    internal bool Apply(bool redo, string name, Action<Scene, GameObject?> replace, out bool dirty)
    {
        dirty = false;
        int next = _position + (redo ? 1 : -1);
        if (next < 0 || next >= _entries.Count) return false;
        var entry = _entries[next];
        var assetEdit = (redo ? entry : _entries[_position]).ApplyAssetEdit;
        if (assetEdit != null) assetEdit(redo);
        else Restore(entry.Scene, name, replace);
        _position = next;
        dirty = _saved == null || !entry.Scene.Bytes.AsSpan().SequenceEqual(_saved);
        return true;
    }
    private static void Restore(Snapshot entry, string name, Action<Scene, GameObject?> replace)
    {
        var scene = new Scene();
        try
        {
            using var stream = new MemoryStream(entry.Bytes, false);
            SceneTransfer.Read(stream, scene);
            scene.Name = name;
        }
        catch { using var cleanup = new World(); cleanup.AddScene(scene); throw; }
        replace(scene, (uint)entry.Selection < scene.Objects.Count ? scene.Objects[entry.Selection] : null);
    }
    private static Snapshot Capture(Scene scene, GameObject? selection)
    {
        using var stream = new MemoryStream();
        SceneTransfer.Write(stream, scene);
        return new Snapshot(stream.ToArray(), selection == null ? -1 : scene.Objects.Where(owner => !owner.IsTransientInHierarchy).ToList().IndexOf(selection));
    }
}
