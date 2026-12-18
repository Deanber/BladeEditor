using BladeEditor.Extensibility;

namespace BladeEditor;

internal sealed class EditorWebOverlayHost(Func<nint> getWindow) : IDisposable
{
    private readonly List<EditorWebOverlay> _overlays = [];
    private EditorWebOverlay? _preview;
    private bool _disposed, _occluded;

    internal IEditorWebOverlay Create(EditorWebOverlayInsets insets)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        nint window = getWindow();
        if (window == 0) throw new InvalidOperationException("The Editor window is not ready.");
        var overlay = new EditorWebOverlay(window, insets, Remove);
        _overlays.Add(overlay);
        try { overlay.Refresh(raise: true, occluded: _occluded); }
        catch { overlay.Dispose(); throw; }
        return overlay;
    }

    internal bool IsPreviewOpen => _preview != null;
    internal bool HasFocus => _overlays.Any(overlay => overlay.HasFocus);

    internal async Task TogglePreviewAsync(EditorWebOverlayInsets insets)
    {
        if (_preview != null)
        {
            _preview.Dispose();
            return;
        }

        var preview = (EditorWebOverlay)Create(insets);
        _preview = preview;
        try { await preview.LoadHtmlAsync(PreviewHtml); }
        catch (OperationCanceledException) when (!ReferenceEquals(_preview, preview)) { }
        catch { preview.Dispose(); throw; }
    }

    internal void Refresh(bool occluded = false, bool raise = false)
    {
        _occluded = occluded;
        foreach (var overlay in _overlays) overlay.Refresh(raise, occluded);
    }

    internal void SetPreviewInsets(EditorWebOverlayInsets insets)
    {
        if (_preview != null) _preview.Insets = insets;
    }

    private void Remove(EditorWebOverlay overlay)
    {
        _overlays.Remove(overlay);
        if (ReferenceEquals(_preview, overlay)) _preview = null;
    }

    public void Dispose()
    {
        _disposed = true;
        while (_overlays.Count != 0) _overlays[^1].Dispose();
    }

    private const string PreviewHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Blade Editor Web Preview</title>
        <style>
            :root { color-scheme: dark; background: #202226; color: #f4f4f5; font: 16px 'Segoe UI', sans-serif; }
            main { max-width: 42rem; padding: 2rem; margin-inline: auto; }
            label, textarea { display: block; }
            textarea { box-sizing: border-box; width: 100%; margin-top: .5rem; padding: .75rem; font: inherit; }
        </style>
        <main>
            <h1>Web Preview</h1>
            <label for="input">Type here to try browser input</label>
            <textarea id="input" rows="5"></textarea>
            <p>Use Window → Web Preview to close this overlay.</p>
        </main>
        </html>
        """;
}
