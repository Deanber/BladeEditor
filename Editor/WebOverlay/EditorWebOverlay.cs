using BladeEditor.Extensibility;

namespace BladeEditor;

// Compatibility adapter for existing editor extensions. The runtime plugin has no editor dependencies.
internal sealed class EditorWebOverlay : IEditorWebOverlay
{
#if BLADE_WEBVIEW_WINDOWS
    private readonly BladeEngine.WebView.WebView _view;
    private readonly Action<EditorWebOverlay> _remove;
    private bool _disposed;
    internal EditorWebOverlay(nint owner, EditorWebOverlayInsets insets, Action<EditorWebOverlay> remove)
    {
        _remove=remove;
        _view=new(owner,new(insets.Left,insets.Top,insets.Right,insets.Bottom));
    }
    public EditorWebOverlayInsets Insets
    {
        get { var v=_view.Insets;return new(v.Left,v.Top,v.Right,v.Bottom); }
        set => _view.Insets=new(value.Left,value.Top,value.Right,value.Bottom);
    }
    public bool Visible {get=>_view.Visible;set=>_view.Visible=value;}
    internal bool HasFocus=>_view.HasFocus;
    internal void Refresh(bool raise=false,bool? occluded=null)=>_view.Refresh(raise,occluded);
    public Task NavigateAsync(Uri address)=>_view.NavigateAsync(address);
    public Task LoadHtmlAsync(string html)=>_view.LoadHtmlAsync(html);
    public Task SetZoomAsync(double factor)=>_view.SetZoomAsync(factor);
    public Task SetStyleSheetAsync(string css)=>_view.SetStyleSheetAsync(css);
    public Task<object?> EvaluateJavaScriptAsync(string script)=>_view.EvaluateJavaScriptAsync(script);
    public void Dispose()
    {
        if(_disposed)return;
        _view.Dispose();
        _disposed=true;
        _remove(this);
    }
#else
    private static NotSupportedException Disabled()=>new("The dev.blade.webview package is not enabled.");
    internal EditorWebOverlay(nint owner, EditorWebOverlayInsets insets, Action<EditorWebOverlay> remove)=>throw Disabled();
    public EditorWebOverlayInsets Insets { get; set; }
    public bool Visible { get; set; }
    internal bool HasFocus=>false;
    internal void Refresh(bool raise=false,bool? occluded=null) { }
    public Task NavigateAsync(Uri address)=>throw Disabled();
    public Task LoadHtmlAsync(string html)=>throw Disabled();
    public Task SetZoomAsync(double factor)=>throw Disabled();
    public Task SetStyleSheetAsync(string css)=>throw Disabled();
    public Task<object?> EvaluateJavaScriptAsync(string script)=>throw Disabled();
    public void Dispose() { }
#endif
}
