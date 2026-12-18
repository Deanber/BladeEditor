namespace BladeEditor;

// Retain the editor lifetime boundary. Only the plugin owns the CEF process.
internal static class EditorChromium
{
    internal static void Shutdown()
    {
#if BLADE_WEBVIEW_WINDOWS
        BladeEngine.WebView.WebViewRuntime.Shutdown();
#endif
    }
}
