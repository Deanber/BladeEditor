namespace BladeEditor.Extensibility;

/// <summary>Insets in device-independent pixels from the edges of the Editor client area.</summary>
public readonly record struct EditorWebOverlayInsets(int Left, int Top, int Right, int Bottom);

/// <summary>An interactive native Chromium surface above the Editor. Use from the Editor UI thread.</summary>
public interface IEditorWebOverlay : IDisposable
{
    EditorWebOverlayInsets Insets { get; set; }
    bool Visible { get; set; }
    Task NavigateAsync(Uri address);
    Task LoadHtmlAsync(string html);
    Task SetZoomAsync(double factor);
    Task SetStyleSheetAsync(string css);
    Task<object?> EvaluateJavaScriptAsync(string script);
}
